using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using UniversalAI.Core;
using UniversalAI.Providers;
using UniversalAI.Services.Agents;
using UniversalAI.Services.Mcp;

namespace UniversalAI.Services.Reports;

public sealed class ManualReportWorkflow(ManualReportsMcpServer server)
{
    private const string GetRuns = ManualReportsMcpServer.GetRunsTool;
    private const string Summarize = ManualReportsMcpServer.SummarizeTool;
    private const string Save = ManualReportsMcpServer.SaveTool;
    private static readonly JsonElement ProposalSchema = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new { },
        additionalProperties = false
    });

    public async Task<ManualReportTurn> RunAsync(IAIProvider provider, ChatRequest settings, ManualReportPeriod period, string userText,
        Func<ManualReportStep, Task>? onStep = null, Func<ManualReportModelExchange, Task>? onModelCall = null, CancellationToken ct = default)
    {
        period.Validate();
        await using var session = await server.OpenAsync(ct);
        ManualReportStep[] steps =
        [
            new(GetRuns, "Получение данных", ManualReportStepStatus.Pending, "Ожидает запуска.", []),
            new(Summarize, "Расчёт сводки", ManualReportStepStatus.Pending, "Ожидает получения данных.", []),
            new(Save, "Сохранение", ManualReportStepStatus.Pending, "Ожидает расчёта.", [])
        ];
        List<AgentModelCallTrace> calls = [];
        ManualReportSelection? selection = null;
        ManualReportSummary? summary = null;
        SavedManualReport? saved = null;
        JsonElement? previousPayload = null;
        List<ChatMessage> messages =
        [
            new()
            {
                Role = "system",
                Content = "Ты агент ручных отчётов UniversalAI. Продолжай цепочку одним вызовом функции в каждом ответе. " +
                    "Сначала get_runs, затем при успешной непустой выборке summarize_runs, затем при успешном расчёте save_report. " +
                    "Операции и итоговый ответ выполняет приложение. Оно передаст точный период и подставит результаты предыдущих шагов. " +
                    "Для summarize_runs и save_report передавай пустой объект {}. Не копируй и не меняй данные предыдущих шагов. " +
                    $"Подтверждённый период с {period.Start:O} включительно до {period.End:O} исключительно."
            },
            new() { Role = "user", Content = userText }
        ];
        // The model proposes the operation. The exact prior MCP payload remains
        // in the application and becomes the argument of the actual MCP call.
        List<ChatFunctionDefinition> tools = session.Probe.Tools.Where(tool => tool.Enabled).Select(tool =>
            new ChatFunctionDefinition
            {
                Name = tool.Name,
                Description = tool.Name switch
                {
                    Summarize => "Рассчитать сводку. Вызови с пустым объектом после успешного получения непустой выборки.",
                    Save => "Сохранить рассчитанную сводку. Вызови с пустым объектом после успешного расчёта.",
                    _ => tool.Description
                },
                Parameters = tool.Name == GetRuns ? tool.InputSchema : ProposalSchema
            }).ToList();
        if (!session.Probe.Connected || steps.Any(step => !tools.Any(tool => tool.Name == step.Tool)))
        {
            string reason = session.Probe.Error ?? "Сервер «Отчёты» не предоставил все три инструмента.";
            return await StopAsync(0, ManualReportStepStatus.Failed, reason, FailureAnswer(GetRuns, period, reason, null));
        }
        if (!provider.Capabilities.SupportsFunctionCalling)
        {
            string reason = $"Провайдер «{provider.Name}» не поддерживает инструменты модели.";
            return await StopAsync(0, ManualReportStepStatus.Failed, reason, FailureAnswer(GetRuns, period, reason, null));
        }

        for (int index = 0; index < steps.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var step = steps[index];
            var request = CopySettings(settings, messages, tools);
            ChatResult response;
            try { response = await provider.SendMessageAsync(request, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or IOException or JsonException or InvalidOperationException or
                    NotSupportedException or ArgumentException or TimeoutException or OperationCanceledException)
            {
                if (onModelCall != null) await onModelCall(new(index + 1, request, null, ex.Message));
                string reason = $"Запрос к модели не удался. {ex.Message}";
                return await StopAsync(index, ManualReportStepStatus.Failed, reason, FailureAnswer(step.Tool, period, reason, summary));
            }
            if (onModelCall != null) await onModelCall(new(index + 1, request, response, null));
            steps[index] = step = step with { Proposals = response.ToolCalls.ToArray() };

            if (response.ToolCalls is not [{ Type: "function" } proposal] || proposal.Function.Name != step.Tool ||
                !IsJsonObject(proposal.Function.Arguments))
            {
                string reason = $"Модель должна предложить один корректный вызов {step.Tool}.";
                AddCall(response, index, request, response.ToolCalls.Select(call =>
                    new AgentToolCallTrace(call.Function.Name, call.Function.Arguments, reason) { ToolCallId = call.Id }).ToArray());
                return await StopAsync(index, ManualReportStepStatus.Failed, reason, FailureAnswer(step.Tool, period, reason, summary));
            }

            JsonElement arguments = step.Tool switch
            {
                GetRuns => JsonSerializer.SerializeToElement(new { from = period.Start, to = period.End }, ManualReportStore.Json),
                Summarize => JsonSerializer.SerializeToElement(new { selection = previousPayload!.Value }, ManualReportStore.Json),
                Save => JsonSerializer.SerializeToElement(new { summary = previousPayload!.Value }, ManualReportStore.Json),
                _ => throw new InvalidOperationException($"Неизвестный шаг {step.Tool}.")
            };
            string argumentsJson = arguments.GetRawText();
            McpToolResult result = await session.CallAsync(step.Tool, argumentsJson, ct);
            steps[index] = step = step with { Arguments = arguments, McpResult = result.Raw };

            string detail;
            ManualReportStepStatus status;
            try
            {
                var reply = result.Raw?.Deserialize<CallToolResult>(McpJsonUtilities.DefaultOptions);
                if (result.IsError)
                {
                    string error = reply?.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? ReadError(result.Content);
                    string wrapper = $"An error occurred invoking '{step.Tool}': ";
                    throw new McpException(error.StartsWith(wrapper, StringComparison.Ordinal) ? error[wrapper.Length..] : error);
                }
                previousPayload = reply?.StructuredContent ?? throw new JsonException("MCP не вернул структурированный результат.");
                switch (step.Tool)
                {
                    case GetRuns:
                        selection = Read<ManualReportSelection>(previousPayload.Value);
                        detail = selection.Runs.Count == 0
                            ? $"За период {period} нет завершённых прогонов."
                            : $"Получено записей прогонов — {selection.Runs.Count}.";
                        break;
                    case Summarize:
                        summary = Read<ManualReportSummary>(previousPayload.Value);
                        detail = $"Уникальных прогонов — {summary.Runs.Count}, обращений к модели — {summary.Calls}, ошибок — {summary.Errors}.";
                        break;
                    case Save:
                        saved = Read<SavedManualReport>(previousPayload.Value);
                        detail = "Сводка сохранена в JSON.";
                        break;
                    default:
                        throw new InvalidOperationException($"Неизвестный шаг {step.Tool}.");
                }
                status = step.Tool == GetRuns && selection!.Runs.Count == 0
                    ? ManualReportStepStatus.Empty : ManualReportStepStatus.Succeeded;
            }
            catch (Exception ex) when (ex is McpException or JsonException)
            {
                detail = ex.Message;
                status = ManualReportStepStatus.Failed;
            }

            AddCall(response, index, request,
            [
                new(step.Tool, proposal.Function.Arguments, result.Content)
                {
                    ToolCallId = proposal.Id,
                    Execution = new(argumentsJson, "mcp", session.Probe.ServerId, session.Probe.ServerName, null,
                        status == ManualReportStepStatus.Failed),
                    McpResult = result.Raw
                }
            ]);

            if (status == ManualReportStepStatus.Failed)
                return await StopAsync(index, status, detail, FailureAnswer(step.Tool, period, detail, summary));
            if (status == ManualReportStepStatus.Empty)
                return await StopAsync(index, status, detail, detail);

            await SetStepAsync(index, step with { Status = status, Detail = detail });
            messages.Add(new()
            {
                Role = "assistant", Content = response.Content, ToolCalls = [proposal], FunctionsStateId = response.FunctionsStateId
            });
            messages.Add(new()
            {
                Role = "tool", ToolCallId = proposal.Id, FunctionName = step.Tool,
                Content = JsonSerializer.Serialize(new { tool = step.Tool, status = "success", detail })
            });
        }
        return Result($"{FormatSummary(summary!)} Сводка сохранена.");

        ManualReportTurn Result(string answer) => new(answer, period, steps, session.Probe, calls, summary, saved);

        async Task<ManualReportTurn> StopAsync(int index, ManualReportStepStatus status, string detail, string answer)
        {
            await SetStepAsync(index, steps[index] with { Status = status, Detail = detail });
            for (int remaining = index + 1; remaining < steps.Length; remaining++)
                await SetStepAsync(remaining, steps[remaining] with
                {
                    Status = ManualReportStepStatus.Skipped,
                    Detail = "Цепочка остановилась на предыдущем шаге."
                });
            return Result(answer);
        }

        async Task SetStepAsync(int index, ManualReportStep step)
        {
            steps[index] = step;
            if (onStep != null) await onStep(step);
        }

        void AddCall(ChatResult reply, int index, ChatRequest request, IReadOnlyList<AgentToolCallTrace> traces)
        {
            calls.Add(new AgentModelCallTrace(index + 1, reply.FinishReason, reply.PromptTokens, reply.CompletionTokens, reply.TotalTokens, traces)
            {
                EstimatedPromptTokens = TokenUsageCalculator.EstimateRequest(request)
            });
        }
    }

    public static string FormatSummary(ManualReportSummary summary) =>
        $"Сводка за {summary.Period} по Москве. Прогонов — {summary.Runs.Count}. " +
        $"Успешных — {summary.Completed}, с ошибкой — {summary.Failed}, отменённых — {summary.Cancelled}, прерванных — {summary.Interrupted}. " +
        $"Обращений к модели — {summary.Calls}, из них с ошибкой — {summary.Errors}.";

    private static string FailureAnswer(string tool, ManualReportPeriod period, string reason, ManualReportSummary? summary) =>
        tool switch
        {
            GetRuns => $"Не удалось получить прогоны за {period} по Москве. Причина — {reason}",
            Summarize => $"Не удалось рассчитать сводку за {period} по Москве. Причина — {reason}",
            _ => $"{FormatSummary(summary!)} Не удалось сохранить сводку. Причина — {reason}"
        };

    private static bool IsJsonObject(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }

    private static string ReadError(string content)
    {
        using var document = JsonDocument.Parse(content);
        return document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
            ? error.GetString()! : "Не удалось выполнить вызов MCP.";
    }

    private static T Read<T>(JsonElement value) => value.Deserialize<T>(ManualReportStore.Json)
        ?? throw new JsonException("MCP вернул пустые данные.");

    private static ChatRequest CopySettings(ChatRequest settings, List<ChatMessage> messages, List<ChatFunctionDefinition> tools) =>
        new()
        {
            Model = settings.Model,
            Messages = [.. messages],
            Tools = [.. tools],
            Temperature = settings.Temperature,
            TopP = settings.TopP,
            FrequencyPenalty = settings.FrequencyPenalty,
            PresencePenalty = settings.PresencePenalty,
            Seed = settings.Seed,
            ReasoningEffort = settings.ReasoningEffort,
            ReasoningBudgetTokens = settings.ReasoningBudgetTokens,
            MaxTokens = settings.MaxTokens,
            ObserveHttpBody = settings.ObserveHttpBody
        };
}
