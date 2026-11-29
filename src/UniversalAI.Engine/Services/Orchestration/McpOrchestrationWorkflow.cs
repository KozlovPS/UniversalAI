using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using UniversalAI.Core;
using UniversalAI.Providers;
using UniversalAI.Services.Agents;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Reports;

namespace UniversalAI.Services.Orchestration;

public sealed class McpOrchestrationWorkflow(IEnumerable<IMcpServer> servers, ManualReportStore? savedReports = null)
{
    private const string History = HistoryMcpServer.Id;
    private const string Summary = SummaryMcpServer.Id;
    private const string Export = ExportMcpServer.Id;
    private const string GetRuns = HistoryMcpServer.GetRunsTool;
    private const string GetStatus = HistoryMcpServer.StatusTool;
    private const string SummarizeRuns = SummaryMcpServer.SummarizeTool;
    private const string WriteFile = ExportMcpServer.WriteTool;
    private const string ReadFile = ExportMcpServer.ReadTool;

    private static readonly JsonElement EmptyObject = JsonSerializer.SerializeToElement(new { });
    private static readonly JsonElement ProposalSchema = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new { },
        additionalProperties = false
    });
    private static readonly JsonSerializerOptions ExportJson = new(ManualReportStore.Json) { WriteIndented = true };
    private readonly IMcpServer[] _servers = servers
        .Where(server => server.ServerInfo.Id is History or Summary or Export)
        .ToDictionary(server => server.ServerInfo.Id, StringComparer.Ordinal).Values
        .ToArray();

    public async Task<IReadOnlyList<McpOrchestrationConnection>> ProbeAsync(CancellationToken ct = default)
    {
        var sessions = new McpOrchestrationSessions(_servers);
        try { await sessions.OpenAsync(null, ct); }
        finally { await sessions.CloseAsync(null); }
        return sessions.Evidence;
    }

    public async Task<McpOrchestrationResult> ShowSavedAsync(ManualReportPeriod period, CancellationToken ct = default)
    {
        period.Validate();
        try
        {
            var stored = savedReports == null ? null : await savedReports.FindLatestAsync(period, ct);
            return stored == null
                ? new($"Сохранённых сводок за период {period} по Москве нет.", [], [], [], null, null, null, [])
                : new($"Последняя сохранённая сводка создана {ManualReportPeriod.InMoscow(stored.CreatedAt):dd.MM.yyyy HH:mm:ss} МСК. " +
                    ManualReportWorkflow.FormatSummary(stored.Summary), [], [], [], stored.Summary, null, stored, []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new($"Не удалось прочитать сохранённую сводку. {error.Message}", [], [], [], null, null, null, []);
        }
    }

    public async Task<McpOrchestrationResult> RunAsync(IAIProvider provider, ChatRequest settings,
        McpOrchestrationMode mode, ManualReportPeriod? period, string input, McpExportTarget? export = null,
        Func<ManualReportModelExchange, Task>? onModelCall = null, Func<McpOrchestrationStep, Task>? onStep = null,
        Func<McpOrchestrationConnection, Task>? onConnection = null, CancellationToken ct = default)
    {
        if (mode is McpOrchestrationMode.ShowSaved or McpOrchestrationMode.FullReport)
        {
            ArgumentNullException.ThrowIfNull(period);
            period.Validate();
        }
        if (mode == McpOrchestrationMode.ShowSaved) return await ShowSavedAsync(period!, ct);
        if (export != null) ValidateExport(export);

        var sessions = new McpOrchestrationSessions(_servers);
        McpOrchestrationResult result;
        try
        {
            await sessions.OpenAsync(onConnection, ct);
            result = await RunConnectedAsync(provider, settings, mode, period, input, export, sessions, onModelCall, onStep, ct);
        }
        finally { await sessions.CloseAsync(onConnection); }
        return result with { Connections = sessions.Evidence };
    }

    private static async Task<McpOrchestrationResult> RunConnectedAsync(IAIProvider provider, ChatRequest settings,
        McpOrchestrationMode mode, ManualReportPeriod? period, string input, McpExportTarget? export,
        McpOrchestrationSessions sessions, Func<ManualReportModelExchange, Task>? onModelCall,
        Func<McpOrchestrationStep, Task>? onStep, CancellationToken ct)
    {
        var catalog = CreateCatalog(sessions.Evidence);
        var routes = catalog.ToDictionary(route => route.PublishedName, StringComparer.Ordinal);
        var tools = catalog.Select(route => route.Definition).ToList();
        var steps = CreatePlan(mode);
        var state = new TurnState();
        List<AgentModelCallTrace> calls = [];
        var messages = CreateMessages(mode, period, input);

        for (int index = 0; index < steps.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var step = steps[index];
            string? missing = MissingTool(step.ServerId, step.OriginalName);
            if (step.OriginalName == WriteFile)
                missing ??= MissingTool(Export, ReadFile) ?? (export == null ? "Папка экспорта не настроена." : null);
            if (missing != null)
            {
                await SetStepAsync(index, step with { Status = ManualReportStepStatus.Skipped, Detail = missing });
                if (mode == McpOrchestrationMode.Status) continue;
                return await StopAsync(index, FailureAnswer(step, missing, state.Summary));
            }

            if (!provider.Capabilities.SupportsFunctionCalling)
            {
                string detail = $"Провайдер «{provider.Name}» не поддерживает инструменты модели.";
                await SetStepAsync(index, step with { Status = ManualReportStepStatus.Failed, Detail = detail });
                return await StopAsync(index, FailureAnswer(step, detail, state.Summary));
            }

            await SetStepAsync(index, step with { Detail = "Ожидаем предложение модели." });
            var request = CopyRequest(settings, messages, tools);
            int callNumber = calls.Count + 1;
            ChatResult response;
            try { response = await provider.SendMessageAsync(request, ct); }
            catch (Exception error) when (!ct.IsCancellationRequested && IsProviderError(error))
            {
                if (onModelCall != null) await onModelCall(new(callNumber, request, null, error.Message));
                string detail = $"Запрос к модели не удался. {error.Message}";
                await SetStepAsync(index, step with { Status = ManualReportStepStatus.Failed, Detail = detail });
                return await StopAsync(index, FailureAnswer(step, detail, state.Summary));
            }

            if (onModelCall != null) await onModelCall(new(callNumber, request, response, null));
            ct.ThrowIfCancellationRequested();
            var proposals = response.ToolCalls.ToArray();
            if (!MatchesPlan(proposals, index))
            {
                string detail = $"Модель предложила недопустимые вызовы. Ожидается {step.PublishedName}.";
                RecordCall(callNumber, request, response, proposals.Select(proposed =>
                    new AgentToolCallTrace(proposed.Function.Name, proposed.Function.Arguments, detail) { ToolCallId = proposed.Id }).ToArray());
                await SetStepAsync(index, step with { Proposals = proposals, Status = ManualReportStepStatus.Failed, Detail = detail });
                return await StopAsync(index, FailureAnswer(step, detail, state.Summary));
            }

            messages.Add(new() { Role = "assistant", Content = response.Content, ToolCalls = [.. proposals], FunctionsStateId = response.FunctionsStateId });
            List<AgentToolCallTrace> traces = [];
            int lastIndex = index + proposals.Length - 1;
            for (int stepIndex = index; stepIndex <= lastIndex; stepIndex++)
            {
                ct.ThrowIfCancellationRequested();
                string name = steps[stepIndex].PublishedName;
                var proposal = proposals.Single(item => item.Function.Name == name);
                traces.Add(await ExecuteStepAsync(stepIndex, routes[name], proposal));
            }
            index = lastIndex;
            RecordCall(callNumber, request, response, traces);
            step = steps[index];
            if (step.Status == ManualReportStepStatus.Empty)
                return await StopAsync(index, step.Detail);
            if (step.Status == ManualReportStepStatus.Failed && mode == McpOrchestrationMode.FullReport)
                return await StopAsync(index, FailureAnswer(step, step.Detail, state.Summary));
        }

        return Result(mode == McpOrchestrationMode.Status
            ? string.Join("\n", steps.Select(step => step.Detail))
            : $"{ManualReportWorkflow.FormatSummary(state.Summary!)} Файл {state.ExportFile} сохранён и прочитан обратно. Содержимое совпадает со сводкой.");

        bool MatchesPlan(ChatToolCall[] proposals, int index)
        {
            if (proposals.Any(proposal => proposal.Type != "function" || string.IsNullOrWhiteSpace(proposal.Function.Name) ||
                !routes.ContainsKey(proposal.Function.Name) || string.IsNullOrWhiteSpace(proposal.Function.Arguments) ||
                !IsJsonObject(proposal.Function.Arguments))) return false;
            if (proposals.Length == 1) return proposals[0].Function.Name == steps[index].PublishedName;
            return mode == McpOrchestrationMode.Status && proposals.Length == 2 && index + 1 < steps.Length &&
                !string.IsNullOrWhiteSpace(proposals[0].Id) && !string.IsNullOrWhiteSpace(proposals[1].Id) && proposals[0].Id != proposals[1].Id &&
                proposals.Any(proposal => proposal.Function.Name == steps[index].PublishedName) &&
                proposals.Any(proposal => proposal.Function.Name == steps[index + 1].PublishedName);
        }

        async Task<AgentToolCallTrace> ExecuteStepAsync(int index, McpOrchestrationTool route, ChatToolCall proposal)
        {
            var arguments = state.ArgumentsFor(route.OriginalName, period, export);
            string argumentsJson = arguments.GetRawText();
            var session = sessions.FindSession(route.ServerId)!;
            var mcp = await session.CallAsync(route.OriginalName, argumentsJson, ct);
            string observation;
            ManualReportStepStatus status;
            try { (status, observation) = state.Accept(route, mcp, period, export); }
            catch (Exception error) when (error is McpException or JsonException)
            {
                status = ManualReportStepStatus.Failed;
                observation = error.Message;
            }

            await SetStepAsync(index, steps[index] with
            {
                Proposals = [proposal], Arguments = arguments, McpResult = mcp.Raw, Status = status, Detail = observation
            });
            messages.Add(new()
            {
                Role = "tool", ToolCallId = proposal.Id, FunctionName = route.PublishedName,
                Content = JsonSerializer.Serialize(new { tool = route.PublishedName, status = status.ToString(), detail = observation })
            });
            return new(proposal.Function.Name, proposal.Function.Arguments, mcp.Content)
            {
                ToolCallId = proposal.Id,
                Execution = new(argumentsJson, "mcp", route.ServerId, session.Probe.ServerName, mcp.Path,
                    status == ManualReportStepStatus.Failed),
                McpResult = mcp.Raw
            };
        }

        string? MissingTool(string serverId, string toolName)
        {
            if (routes.ContainsKey(Alias(serverId, toolName))) return null;
            var probe = sessions.FindProbe(serverId);
            string name = probe?.ServerName ?? ServerName(serverId);
            return probe?.Connected == true
                ? $"Сервер «{name}» не предоставил инструмент {toolName}."
                : $"Сервер «{name}» недоступен. {probe?.Error ?? "Сервер не подключён."}";
        }

        async Task SetStepAsync(int index, McpOrchestrationStep step)
        {
            steps[index] = step;
            if (onStep != null) await onStep(step);
        }

        async Task<McpOrchestrationResult> StopAsync(int index, string answer)
        {
            for (int remaining = index + 1; remaining < steps.Length; remaining++)
                await SetStepAsync(remaining, steps[remaining] with
                {
                    Status = ManualReportStepStatus.Skipped, Detail = "Цепочка остановилась на предыдущем шаге."
                });
            return Result(answer);
        }

        void RecordCall(int number, ChatRequest request, ChatResult reply, IReadOnlyList<AgentToolCallTrace> traces) =>
            calls.Add(new(number, reply.FinishReason, reply.PromptTokens, reply.CompletionTokens, reply.TotalTokens, traces)
            {
                EstimatedPromptTokens = TokenUsageCalculator.EstimateRequest(request)
            });

        McpOrchestrationResult Result(string answer) => new(answer, steps, [], catalog, state.Summary, state.ExportFile, null, calls);
    }

    private static McpOrchestrationTool[] CreateCatalog(IEnumerable<McpOrchestrationConnection> connections) => connections
        .Where(connection => connection.Probe.Connected)
        .SelectMany(connection => connection.Probe.Tools.Where(tool => tool.Enabled)
            .Select(tool => CreateTool(connection.Probe, tool)))
        .DistinctBy(tool => tool.PublishedName, StringComparer.Ordinal)
        .ToArray();

    private static McpOrchestrationTool CreateTool(McpServerProbe probe, McpToolInfo tool)
    {
        string alias = Alias(probe.ServerId, tool.Name);
        string purpose = tool.Name switch
        {
            SummarizeRuns => "Рассчитать сводку по полученной истории. Приложение подставит фактическую выборку.",
            WriteFile => "Записать проверяемый JSON в каталог экспорта. Приложение подставит путь и фактическую сводку.",
            ReadFile => "Прочитать только что записанный JSON и проверить его. Приложение подставит путь.",
            _ => tool.Description
        };
        return new(alias, probe.ServerId, tool.Name, new ChatFunctionDefinition
        {
            Name = alias, Description = $"{probe.ServerName}. {purpose}",
            Parameters = tool.Name is SummarizeRuns or WriteFile or ReadFile ? ProposalSchema : tool.InputSchema
        });
    }

    private static McpOrchestrationStep[] CreatePlan(McpOrchestrationMode mode) => mode switch
    {
        McpOrchestrationMode.FullReport =>
        [
            Step(History, GetRuns, "Получение истории"), Step(Summary, SummarizeRuns, "Расчёт сводки"),
            Step(Export, WriteFile, "Запись файла"), Step(Export, ReadFile, "Проверка файла")
        ],
        McpOrchestrationMode.Status => [Step(History, GetStatus, "Состояние истории"), Step(Summary, GetStatus, "Состояние отчётов")],
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private static McpOrchestrationStep Step(string serverId, string name, string title) =>
        new(Alias(serverId, name), name, serverId, title, ManualReportStepStatus.Pending, "Ожидает запуска.", []);

    private static List<ChatMessage> CreateMessages(McpOrchestrationMode mode, ManualReportPeriod? period, string input)
    {
        string task = mode == McpOrchestrationMode.Status
            ? "Для запроса о состоянии сравни ответы history__get_status и summary__get_status. " +
              "Предложи оба вызова в одном ответе или по одному в указанном порядке. Если доступен только один, предложи его."
            : "Для запроса свежей сводки сначала получи данные через history__get_runs. Если выборка получена и непуста, " +
              "предложи summary__summarize_runs. Если запрос включает проверяемый экспорт и расчёт прошёл, " +
              "предложи export__write_file, затем export__read_text_file. Отсутствующие инструменты не вызывай. " +
              $"Период зафиксирован приложением: с {period?.Start:O} включительно до {period?.End:O} исключительно.";
        const string common = "Ты агент UniversalAI. Выбирай инструменты из общего списка. " +
            "Действия выполняет и проверяет приложение. Для расчёта, записи и чтения передавай пустой объект {}. " +
            "Итоговый ответ формируется только из реальных результатов. ";
        string order = mode == McpOrchestrationMode.FullReport ? "Предлагай один шаг за ответ. " : "";
        return [new() { Role = "system", Content = common + order + task }, new() { Role = "user", Content = input }];
    }

    private static string FailureAnswer(McpOrchestrationStep step, string reason, ManualReportSummary? summary) =>
        step.OriginalName switch
        {
            GetStatus => reason,
            GetRuns or SummarizeRuns => $"Свежая сводка недоступна. {reason}",
            WriteFile => $"{ManualReportWorkflow.FormatSummary(summary!)} Экспорт не выполнен. {reason}",
            ReadFile => $"{ManualReportWorkflow.FormatSummary(summary!)} Содержимое экспортного файла не подтверждено. {reason}",
            _ => reason
        };

    private static string Alias(string serverId, string tool) => $"{serverId}__{tool}";

    private static string ServerName(string serverId) => serverId switch
    {
        History => "История", Summary => "Отчёты", Export => "Экспорт файлов", _ => serverId
    };

    private static void ValidateExport(McpExportTarget export)
    {
        if (!McpExportStorage.IsValidFileName(export.FileName) || export.Path != export.FileName)
            throw new ArgumentException("Некорректное имя экспортного файла.", nameof(export));
    }

    private static bool IsProviderError(Exception error) => error is HttpRequestException or IOException or JsonException or
        InvalidOperationException or NotSupportedException or ArgumentException or TimeoutException or OperationCanceledException;

    private static bool IsJsonObject(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }

    private static ChatRequest CopyRequest(ChatRequest settings, List<ChatMessage> messages, List<ChatFunctionDefinition> tools) => new()
    {
        Model = settings.Model, Messages = [.. messages], Tools = [.. tools], Temperature = settings.Temperature,
        TopP = settings.TopP, FrequencyPenalty = settings.FrequencyPenalty, PresencePenalty = settings.PresencePenalty,
        Seed = settings.Seed, ReasoningEffort = settings.ReasoningEffort, ReasoningBudgetTokens = settings.ReasoningBudgetTokens,
        MaxTokens = settings.MaxTokens, ObserveHttpBody = settings.ObserveHttpBody
    };

    private sealed class TurnState
    {
        private JsonElement _selection;
        private string? _json;
        public ManualReportSummary? Summary { get; private set; }
        public string? ExportFile { get; private set; }

        public JsonElement ArgumentsFor(string tool, ManualReportPeriod? period, McpExportTarget? export) => tool switch
        {
            GetStatus => EmptyObject,
            GetRuns => JsonSerializer.SerializeToElement(new { from = period!.Start, to = period.End }, ManualReportStore.Json),
            SummarizeRuns => JsonSerializer.SerializeToElement(new { selection = _selection }, ManualReportStore.Json),
            WriteFile => JsonSerializer.SerializeToElement(new { path = export!.Path, content = _json! }, ManualReportStore.Json),
            ReadFile => JsonSerializer.SerializeToElement(new { path = export!.Path }, ManualReportStore.Json),
            _ => throw new ArgumentOutOfRangeException(nameof(tool))
        };

        public (ManualReportStepStatus Status, string Detail) Accept(McpOrchestrationTool tool, McpToolResult result,
            ManualReportPeriod? period, McpExportTarget? export)
        {
            var reply = result.Raw?.Deserialize<CallToolResult>(McpJsonUtilities.DefaultOptions);
            var text = reply?.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
            if (result.IsError)
            {
                string reason = text ?? ReadError(result.Content);
                string wrapper = $"An error occurred invoking '{tool.OriginalName}': ";
                throw new McpException(reason.StartsWith(wrapper, StringComparison.Ordinal) ? reason[wrapper.Length..] : reason);
            }
            if (reply == null) throw new JsonException("MCP не вернул результат вызова.");
            switch (tool.OriginalName)
            {
                case GetStatus:
                    var status = Read<ServerStatus>(Structured(reply));
                    if (status.ServerId != tool.ServerId || string.IsNullOrWhiteSpace(status.Status))
                        throw new JsonException("MCP вернул состояние другого сервера или неполный ответ.");
                    string name = ServerName(status.ServerId);
                    string statusText = status.Status == "ready" ? "готов к работе" : status.Status;
                    return (ManualReportStepStatus.Succeeded, $"Сервер «{name}»: {statusText}.");
                case GetRuns:
                    _selection = Structured(reply);
                    var selection = Read<ManualReportSelection>(_selection);
                    if (selection.Period != period || selection.Runs == null)
                        throw new JsonException("MCP вернул выборку с другим периодом или без списка прогонов.");
                    return selection.Runs.Count == 0
                        ? (ManualReportStepStatus.Empty, $"За период {period} нет завершённых прогонов.")
                        : (ManualReportStepStatus.Succeeded, $"История вернула записей прогонов — {selection.Runs.Count}.");
                case SummarizeRuns:
                    var payload = Structured(reply);
                    var summary = Read<ManualReportSummary>(payload);
                    if (summary.Period != period || summary.Runs == null)
                        throw new JsonException("MCP вернул сводку с другим периодом или без списка прогонов.");
                    Summary = summary;
                    _json = JsonSerializer.Serialize(payload, ExportJson);
                    return (ManualReportStepStatus.Succeeded, $"Сводка рассчитана. Уникальных прогонов — {summary.Runs.Count}.");
                case WriteFile:
                    return (ManualReportStepStatus.Succeeded, $"Сервер подтвердил запись файла {export!.FileName}.");
                case ReadFile:
                    if (text != _json) throw new McpException("Прочитанный файл отличается от рассчитанной сводки.");
                    ExportFile = export!.FileName;
                    return (ManualReportStepStatus.Succeeded, "Содержимое прочитанного файла в точности совпадает с рассчитанной сводкой.");
                default:
                    throw new InvalidOperationException($"Неизвестный шаг {tool.OriginalName}.");
            }
        }

        private static JsonElement Structured(CallToolResult reply) => reply.StructuredContent
            ?? throw new JsonException("MCP не вернул структурированный результат.");

        private static T Read<T>(JsonElement value) => value.Deserialize<T>(ManualReportStore.Json)
            ?? throw new JsonException("MCP вернул пустые данные.");

        private static string ReadError(string content)
        {
            using var document = JsonDocument.Parse(content);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String ? error.GetString()! : "Не удалось выполнить вызов MCP.";
        }

        private sealed record ServerStatus(string ServerId, string Status);
    }
}
