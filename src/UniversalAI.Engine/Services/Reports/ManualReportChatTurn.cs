using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using UniversalAI.Core;
using UniversalAI.Data.Entities;
using UniversalAI.Services.Agents;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Providers;

namespace UniversalAI.Services.Reports;

public sealed record ManualReportChatEvidence(ManualReportPeriod Period, Guid? SavedReportId,
    IReadOnlyList<ManualReportStep> Steps, McpServerProbe? Server = null);

internal static class ManualReportChatTurn
{
    public static async Task<AgentTurnResult> RunAsync(IServiceProvider services, ConversationService conversations,
        ConversationEntity conversation, ConversationModules modules, ManualReportCommand command, string content,
        string providerName, CancellationToken ct)
    {
        var history = await conversations.GetMessagesAsync(conversation.Id, ct);
        var user = new ChatMessage { Role = "user", Content = content };
        var reply = new ChatMessage { Role = "assistant" };
        IReadOnlyList<AgentModelCallTrace> modelCalls = [];
        PendingManualReportCommand? pending = null;
        string? mcpError = null;

        if (command.FirstDay is not { } from || command.LastDay is not { } through)
        {
            pending = new(command.Action, command.OriginalCommand);
            reply.Content = (command.Error == null ? "За какой период нужна сводка?" : command.Error) +
                " Например, «за вчера» или «с 10 по 12 ноября».";
        }
        else
        {
            var period = new ManualReportPeriod(from, through);
            if (command.Action == ManualReportAction.ShowSaved)
            {
                try
                {
                    var stored = await services.GetRequiredService<ManualReportStore>().FindLatestAsync(period, ct);
                    if (stored == null)
                        reply.Content = $"Сохранённых сводок за период {period} по Москве нет.";
                    else
                    {
                        reply.Content = $"Последняя сохранённая сводка создана {ManualReportPeriod.InMoscow(stored.CreatedAt):dd.MM.yyyy HH:mm:ss} МСК. " +
                            ManualReportWorkflow.FormatSummary(stored.Summary);
                        reply.ManualReport = new(period, stored.Id, []);
                    }
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
                {
                    reply.Content = $"Не удалось прочитать сохранённую сводку за период {period} по Москве. {error.Message}";
                }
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
                var workflow = services.GetRequiredService<ManualReportWorkflow>();
                var result = await workflow.RunAsync(provider, settings, period, command.OriginalCommand, ct: ct);
                reply.Content = result.Answer;
                reply.ManualReport = new(period, result.Saved?.Id, result.Steps, result.Probe);
                modelCalls = result.ModelCalls;
                mcpError = result.Probe.Error;
            }
        }

        int prompt = modelCalls.Sum(call => call.PromptTokens);
        int completion = modelCalls.Sum(call => call.CompletionTokens);
        int total = modelCalls.Sum(call => call.TotalTokens);
        if (prompt > 0 || completion > 0 || total > 0)
        {
            reply.UsageModel = conversation.Model;
            reply.UsagePromptTokens = prompt;
            reply.UsageCompletionTokens = completion;
        }
        conversation.ModulesJson = JsonSerializer.Serialize(modules with { PendingManualReport = pending });
        // Once the JSON is durably saved, record its link even if the caller has stopped waiting.
        bool saved = reply.ManualReport is { SavedReportId: not null, Steps.Count: > 0 };
        await conversations.SaveMessagesAsync(conversation.Id, [user, reply], saved ? CancellationToken.None : ct);
        var usage = TokenUsageCalculator.CreateTurnUsage(conversation.Model, content, history, [.. history, user, reply],
            modelCalls.Sum(call => call.EstimatedPromptTokens), prompt, completion, total);
        var response = new ChatResult
        {
            Content = reply.Content,
            FinishReason = "stop",
            PromptTokens = prompt,
            CompletionTokens = completion,
            TotalTokens = total
        };
        int toolRounds = reply.ManualReport?.Steps.Count(step => step.Arguments != null) ?? 0;
        return new AgentTurnResult(providerName, conversation.Model, response, toolRounds, modelCalls)
        {
            TokenUsage = usage,
            McpError = mcpError
        };
    }
}
