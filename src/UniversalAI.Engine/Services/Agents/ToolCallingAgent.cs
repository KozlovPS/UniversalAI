using UniversalAI.Core;
using UniversalAI.Data.Entities;
using UniversalAI.Providers;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Providers;
using UniversalAI.Services.Reports;
using System.Net;
using System.Text.Json;

namespace UniversalAI.Services.Agents;

/// <summary>Runs the model/tool/model loop for one user message.</summary>
public sealed class ToolCallingAgent : IAgent
{
    private const int MaxToolRounds = 8;

    public const string AgentId = "tools";

    private readonly ConversationService _conversations;
    private readonly IProviderResolver _providers;
    private readonly AgentToolRegistry _tools;
    private readonly ContextCompressionService _context;
    private readonly McpServerCatalog? _mcpServers;

    public ToolCallingAgent(
        ConversationService conversations,
        IProviderResolver providers,
        AgentToolRegistry tools,
        ContextCompressionService context,
        McpServerCatalog? mcpServers = null)
    {
        _conversations = conversations;
        _providers = providers;
        _tools = tools;
        _context = context;
        _mcpServers = mcpServers;
    }

    public string Id => AgentId;

    public string DisplayName => "Агент с инструментами";

    public string Description => "Сам выбирает время, калькулятор или бросок кубика.";

    public async Task<AgentTurnResult> RunAsync(
        int conversationId,
        string content,
        CancellationToken cancellationToken = default)
    {
        ConversationEntity conversation =
            await _conversations.GetConversationAsync(conversationId)
            ?? throw new InvalidOperationException("Текущий диалог не найден.");

        var serverId = ConversationModules.Resolve(conversation).McpServerId;
        var server = serverId == ManualReportsMcpServer.Id ? null : _mcpServers?.Find(serverId);
        await using var mcp = server == null ? null : await server.OpenAsync(cancellationToken);
        return await RunCoreAsync(conversation, content, mcp, localTools: null, onToolCall: null, cancellationToken);
    }

    public async Task<AgentTurnResult> RunWithToolsAsync(int conversationId, string content, McpToolSession session,
        IReadOnlyList<string> localTools, Action<AgentToolCallTrace>? onToolCall = null,
        CancellationToken cancellationToken = default)
    {
        var conversation = await _conversations.GetConversationAsync(conversationId)
            ?? throw new InvalidOperationException("Текущий диалог не найден.");
        return await RunCoreAsync(conversation, content, session, localTools, onToolCall, cancellationToken);
    }

    private async Task<AgentTurnResult> RunCoreAsync(ConversationEntity conversation, string content, McpToolSession? mcp,
        IReadOnlyList<string>? localTools, Action<AgentToolCallTrace>? onToolCall, CancellationToken cancellationToken)
    {
        int conversationId = conversation.Id;
        var local = _tools.Definitions.Where(tool => localTools == null || localTools.Contains(tool.Name, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(tool => tool.Name, StringComparer.OrdinalIgnoreCase);

        List<ChatMessage> history = await _conversations.GetMessagesAsync(
            conversationId,
            cancellationToken);

        ChatMessage userMessage = new()
        {
            Role = "user",
            Content = content
        };
        List<ChatMessage> turnMessages = [userMessage];

        IAIProvider provider = await _providers.GetProviderForConversationAsync(
            conversationId, cancellationToken);

        if (!provider.Capabilities.SupportsFunctionCalling)
        {
            throw new NotSupportedException(
                $"Провайдер {provider.Name} не поддерживает вызов функций.");
        }

        PreparedContext context = await _context.PrepareAsync(
            conversation, history, provider, cancellationToken, currentUserText: content);
        bool weather = mcp?.Probe.ServerId == WeatherMcpServer.Id;
        if (weather)
            context = IncludePendingWeatherTurn(history, context);

        string systemPrompt = conversation.SystemPrompt;
        if (mcp != null)
        {
            systemPrompt += "\n" + mcp.AgentInstructions;
            if (!mcp.Probe.Connected)
                systemPrompt += $"\nСервер «{mcp.Probe.ServerName}» недоступен. Причина: {mcp.Probe.Error}";
            else if (!mcp.Probe.Tools.Any(tool => tool.Enabled))
                systemPrompt += $"\nСервер «{mcp.Probe.ServerName}» подключён, но разрешённый инструмент не обнаружен.";
        }

        List<ChatMessage> messages =
        [
            new ChatMessage
            {
                Role = "system",
                Content = systemPrompt
            },
            .. context.Messages,
            userMessage
        ];

        int toolRounds = 0;
        int promptTokens = 0;
        int completionTokens = 0;
        int totalTokens = 0;
        int estimatedPromptTokens = 0;
        List<AgentModelCallTrace> modelCalls = [];
        bool awaitingCity = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var remote = (mcp?.Probe.Tools ?? []).Where(tool => tool.Enabled).ToDictionary(tool => tool.Name,
                tool => new ChatFunctionDefinition { Name = tool.Name, Description = tool.Description, Parameters = tool.InputSchema },
                StringComparer.Ordinal);

            ChatRequest request = new()
            {
                Model = conversation.Model,
                Messages = messages,
                Tools = [.. local.Values, .. remote.Values],
                Temperature = conversation.Temperature,
                MaxTokens = conversation.MaxTokens,
                TopP = conversation.TopP,
                FrequencyPenalty = conversation.FrequencyPenalty,
                PresencePenalty = conversation.PresencePenalty,
                Seed = conversation.Seed,
                ReasoningEffort = conversation.ReasoningEffort,
                ReasoningBudgetTokens = conversation.ReasoningBudgetTokens
            };

            int currentEstimatedPrompt = TokenUsageCalculator.EstimateRequest(request);
            if (modelCalls.Count == 0)
            {
                estimatedPromptTokens = currentEstimatedPrompt;
            }

            ChatResult response;
            try
            {
                response = await provider.SendMessageAsync(
                    request,
                    cancellationToken);
            }
            catch (HttpRequestException exception) when (
                TokenUsageCalculator.IsContextLimitError(exception.Message))
            {
                throw new ModelContextLimitException(
                    request.Model,
                    currentEstimatedPrompt,
                    exception);
            }

            promptTokens += response.PromptTokens;
            completionTokens += response.CompletionTokens;
            totalTokens += response.TotalTokens;

            if (response.ToolCalls.Count == 0)
            {
                if (response.FinishReason is "tool_calls" or "function_call")
                {
                    throw new InvalidOperationException(
                        "Модель сообщила о вызове функции, но не вернула его данные.");
                }

                ChatResult finalResponse = new()
                {
                    Content = response.Content,
                    FinishReason = response.FinishReason,
                    PromptTokens = promptTokens,
                    CompletionTokens = completionTokens,
                    TotalTokens = totalTokens
                };

                modelCalls.Add(new AgentModelCallTrace(
                    modelCalls.Count + 1,
                    response.FinishReason,
                    response.PromptTokens,
                    response.CompletionTokens,
                    response.TotalTokens,
                    [])
                {
                    EstimatedPromptTokens = currentEstimatedPrompt
                });

                turnMessages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = finalResponse.Content,
                    UsageModel = promptTokens > 0 || completionTokens > 0
                        ? conversation.Model
                        : null,
                    UsagePromptTokens = promptTokens > 0 || completionTokens > 0
                        ? promptTokens
                        : null,
                    UsageCompletionTokens = promptTokens > 0 || completionTokens > 0
                        ? completionTokens
                        : null
                });
                await _conversations.SaveMessagesAsync(
                    conversationId,
                    turnMessages,
                    cancellationToken,
                    preparedContext: context);

                AgentTokenUsage tokenUsage = TokenUsageCalculator.CreateTurnUsage(
                    conversation.Model,
                    content,
                    history,
                    [.. history, .. turnMessages],
                    estimatedPromptTokens,
                    promptTokens,
                    completionTokens,
                    totalTokens);

                return new AgentTurnResult(
                    provider.Name,
                    conversation.Model,
                    finalResponse,
                    toolRounds,
                    modelCalls)
                {
                    TokenUsage = tokenUsage,
                    Context = context,
                    McpError = mcp?.Probe.Error
                };
            }

            if (toolRounds >= MaxToolRounds)
            {
                throw new InvalidOperationException(
                    $"Агент превысил лимит в {MaxToolRounds} циклов вызова инструментов.");
            }

            toolRounds++;
            ChatMessage assistantToolCallMessage = new()
            {
                Role = "assistant",
                Content = response.Content,
                ToolCalls = response.ToolCalls,
                FunctionsStateId = response.FunctionsStateId
            };
            messages.Add(assistantToolCallMessage);
            turnMessages.Add(assistantToolCallMessage);

            List<AgentToolCallTrace> toolCallTraces = [];
            foreach (ChatToolCall toolCall in response.ToolCalls)
            {
                string name = toolCall.Function.Name;
                string arguments = toolCall.Function.Arguments;
                string toolOutput;
                ToolExecutionInfo execution;
                JsonElement? mcpResult = null;
                if (mcp?.Handles(name) == true)
                {
                    var result = awaitingCity
                        ? McpToolResult.Failed("Попроси пользователя уточнить город и дождись следующего сообщения.")
                        : await mcp.CallAsync(name, arguments, cancellationToken);
                    if (weather && WeatherMcpServer.IsAmbiguousResult(result.Raw))
                        awaitingCity = true;
                    toolOutput = result.Content;
                    mcpResult = result.Raw;
                    execution = new(arguments, "mcp", mcp.Probe.ServerId, mcp.Probe.ServerName, result.Path, result.IsError);
                }
                else
                {
                    bool allowed = local.ContainsKey(name);
                    toolOutput = allowed ? _tools.Execute(name, arguments)
                        : JsonSerializer.Serialize(new { error = $"Неизвестный инструмент: {name}" });
                    using var result = JsonDocument.Parse(toolOutput);
                    execution = new(arguments, "local", null, null, null, result.RootElement.TryGetProperty("error", out _));
                }

                var trace = new AgentToolCallTrace(name, arguments, toolOutput)
                {
                    ToolCallId = toolCall.Id, Execution = execution, McpResult = mcpResult
                };
                toolCallTraces.Add(trace);
                onToolCall?.Invoke(trace);

                ChatMessage toolResultMessage = new()
                {
                    Role = "tool",
                    ToolCallId = toolCall.Id,
                    FunctionName = name,
                    Content = toolOutput,
                    ToolExecution = execution
                };
                messages.Add(toolResultMessage);
                turnMessages.Add(toolResultMessage);
            }

            modelCalls.Add(new AgentModelCallTrace(
                modelCalls.Count + 1,
                response.FinishReason,
                response.PromptTokens,
                response.CompletionTokens,
                response.TotalTokens,
                toolCallTraces)
            {
                EstimatedPromptTokens = currentEstimatedPrompt
            });
        }
    }

    private static PreparedContext IncludePendingWeatherTurn(List<ChatMessage> history, PreparedContext context)
    {
        int start = history.FindLastIndex(message => message.Role == "user");
        if (start < 0 || context.Messages.Contains(history[start]))
            return context;

        // A very short sliding window can omit an entire tool turn. Keep the
        // last unresolved search so the next reply can still refine its city/date.
        List<ChatMessage> turn = history.GetRange(start, history.Count - start);
        if (!turn.Any(IsAmbiguousWeatherResult)) return context;

        int tokens = TokenUsageCalculator.EstimateMessages(turn);
        var layers = context.LayerTokens;
        return context with
        {
            Messages = [.. context.Messages, .. turn],
            EffectiveHistoryTokens = context.EffectiveHistoryTokens + tokens,
            CoveredMessages = Math.Max(0, context.CoveredMessages - turn.Count),
            RecentMessages = context.RecentMessages + turn.Count,
            LayerTokens = layers == null ? null : layers with { ShortTerm = layers.ShortTerm + tokens }
        };
    }

    private static bool IsAmbiguousWeatherResult(ChatMessage message)
    {
        if (message.Role != "tool" || message.ToolExecution?.ServerId != WeatherMcpServer.Id)
            return false;
        try
        {
            using var document = JsonDocument.Parse(message.Content);
            return WeatherMcpServer.IsAmbiguousResult(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
