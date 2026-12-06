using UniversalAI.Core;
using UniversalAI.Services;
using UniversalAI.Services.Agents;
using UniversalAI.Services.Providers;

namespace UniversalAI.Benchmarks.Indexing;

public sealed class RevitCitationAgent(ConversationService conversations, IProviderResolver providers) : IAgent
{
    public string Id => "revit-cited";
    public string DisplayName => "RAG · Revit с цитатами и страницами";
    public string Description => "Отвечает цитатами из найденных разделов и просит уточнение при нехватке сведений.";

    public async Task<AgentTurnResult> RunAsync(int conversationId, string content, CancellationToken cancellationToken = default)
    {
        var c = await conversations.GetConversationAsync(conversationId) ?? throw new KeyNotFoundException("Диалог не найден.");
        var hits = RevitCitedAnswer.Retrieve(content);
        var answer = RevitCitedAnswer.BelowThreshold();
        string providerName = "local";
        var response = new ChatResult { FinishReason = "stop" };
        List<AgentModelCallTrace> calls = [];
        int estimated = 0;
        if (RevitCitedAnswer.CanAsk(hits))
        {
            var provider = await providers.GetProviderForConversationAsync(conversationId, cancellationToken);
            providerName = provider.Name;
            var request = RevitCitedAnswer.Request(c.Model, content, hits);
            request.Temperature = c.Temperature;
            request.MaxTokens = c.MaxTokens;
            request.TopP = c.TopP;
            request.FrequencyPenalty = c.FrequencyPenalty;
            request.PresencePenalty = c.PresencePenalty;
            request.Seed = c.Seed;
            request.ReasoningEffort = c.ReasoningEffort;
            request.ReasoningBudgetTokens = c.ReasoningBudgetTokens;
            estimated = TokenUsageCalculator.EstimateRequest(request);
            response = await provider.SendMessageAsync(request, cancellationToken);
            calls.Add(new(1, response.FinishReason, response.PromptTokens, response.CompletionTokens, response.TotalTokens, [])
                { EstimatedPromptTokens = estimated });
            answer = RevitCitedAnswer.Validate(response.Content, hits);
        }
        response.Content = answer.Text;
        bool hasUsage = response.PromptTokens > 0 || response.CompletionTokens > 0;
        var history = await conversations.GetMessagesAsync(conversationId, cancellationToken);
        List<ChatMessage> saved = [new() { Role = "user", Content = content }, new() { Role = "assistant", Content = answer.Text,
            UsageModel = hasUsage ? c.Model : null, UsagePromptTokens = hasUsage ? response.PromptTokens : null,
            UsageCompletionTokens = hasUsage ? response.CompletionTokens : null }];
        await conversations.SaveMessagesAsync(conversationId, saved, cancellationToken);
        return new AgentTurnResult(providerName, c.Model, response, 0, calls) { TokenUsage = TokenUsageCalculator.CreateTurnUsage(
            c.Model, content, history, [.. history, .. saved], estimated, response.PromptTokens, response.CompletionTokens, response.TotalTokens) };
    }
}
