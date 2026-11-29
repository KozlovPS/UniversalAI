using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using UniversalAI.Core;
using UniversalAI.Data.Entities;
using UniversalAI.Services.Agents;
using UniversalAI.Services.Providers;
using UniversalAI.Services.Reports;

namespace UniversalAI.Services.Orchestration;

public sealed record McpOrchestrationChatEvidence(IReadOnlyList<McpOrchestrationConnection> Connections,
    IReadOnlyList<McpOrchestrationStep> Steps, IReadOnlyList<McpOrchestrationTool> Catalog, string? ExportFile, Guid? SavedReportId)
{
    public const string ServerGroupId = "orchestration";
    public const string ServerGroupName = "Оркестрация MCP";

    public static string ExportLink(string name) => $"/reports/exports/{Uri.EscapeDataString(name)}";
}

internal static class McpOrchestrationChatTurn
{
    private static readonly Regex StatusRequest = new(
        @"^(?:проверь\w*|покажи\w*|выведи\w*|узнай\w*)\s+(?:состояние|статус\w*)\s+.*(?:сервер\w*|MCP)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static async Task<AgentTurnResult?> TryRunAsync(IServiceProvider services, ConversationService conversations,
        ConversationEntity conversation, ConversationModules modules, McpOrchestrationWorkflow workflow,
        string content, string providerName, CancellationToken ct)
    {
        bool statusRequest = StatusRequest.IsMatch(content.Trim());
        var command = statusRequest ? null : ManualReportCommand.Resolve(content, modules.PendingManualReport, ManualReportPeriod.Today());
        if (!statusRequest && command == null) return null;

        var history = await conversations.GetMessagesAsync(conversation.Id, ct);
        var user = new ChatMessage { Role = "user", Content = content };
        var assistant = new ChatMessage { Role = "assistant" };
        IReadOnlyList<AgentModelCallTrace> calls = [];
        PendingManualReportCommand? pending = statusRequest ? modules.PendingManualReport : null;

        if (command is not null && (command.FirstDay == null || command.LastDay == null))
        {
            pending = new(command.Action, command.OriginalCommand);
            assistant.Content = (command.Error ?? "За какой период нужна сводка?") + " Например, «за вчера» или «с 10 по 12 ноября».";
        }
        else
        {
            ManualReportPeriod? period = command == null ? null : new(command.FirstDay!.Value, command.LastDay!.Value);
            McpOrchestrationResult result;
            if (command?.Action == ManualReportAction.ShowSaved)
            {
                result = await workflow.ShowSavedAsync(period!, ct);
            }
            else
            {
                var provider = await services.GetRequiredService<IProviderResolver>()
                    .GetProviderForConversationAsync(conversation.Id, ct);
                providerName = provider.Name;
                var settings = new ChatRequest
                {
                    Model = conversation.Model,
                    Temperature = conversation.Temperature,
                    MaxTokens = conversation.MaxTokens,
                    TopP = conversation.TopP,
                    FrequencyPenalty = conversation.FrequencyPenalty,
                    PresencePenalty = conversation.PresencePenalty,
                    Seed = conversation.Seed,
                    ReasoningEffort = conversation.ReasoningEffort,
                    ReasoningBudgetTokens = conversation.ReasoningBudgetTokens
                };
                var target = statusRequest ? null : services.GetRequiredService<McpExportStorage>().CreateTarget();
                result = await workflow.RunAsync(provider, settings,
                    statusRequest ? McpOrchestrationMode.Status : McpOrchestrationMode.FullReport,
                    period, command?.OriginalCommand ?? content, target, ct: ct);
            }
            assistant.Content = result.Answer;
            assistant.McpOrchestration = new(result.Connections, result.Steps, result.Catalog, result.ExportFile, result.Saved?.Id);
            calls = result.ModelCalls;
        }

        int prompt = calls.Sum(call => call.PromptTokens);
        int completion = calls.Sum(call => call.CompletionTokens);
        int total = calls.Sum(call => call.TotalTokens);
        if (prompt > 0 || completion > 0 || total > 0)
        {
            assistant.UsageModel = conversation.Model;
            assistant.UsagePromptTokens = prompt;
            assistant.UsageCompletionTokens = completion;
        }
        conversation.ModulesJson = JsonSerializer.Serialize(modules with { PendingManualReport = pending });
        await conversations.SaveMessagesAsync(conversation.Id, [user, assistant],
            assistant.McpOrchestration?.ExportFile != null ? CancellationToken.None : ct);
        var usage = TokenUsageCalculator.CreateTurnUsage(conversation.Model, content, history, [.. history, user, assistant],
            calls.Sum(call => call.EstimatedPromptTokens), prompt, completion, total);
        var response = new ChatResult
        {
            Content = assistant.Content, FinishReason = "stop", PromptTokens = prompt,
            CompletionTokens = completion, TotalTokens = total
        };
        return new AgentTurnResult(providerName, conversation.Model, response,
            assistant.McpOrchestration?.Steps.Count(step => step.Arguments != null) ?? 0, calls) { TokenUsage = usage };
    }
}

