using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UniversalAI.Data;
using UniversalAI.Services.Agents;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Orchestration;
using UniversalAI.Services.Providers;
using UniversalAI.Services.Reports;

namespace UniversalAI.Services;

/// <summary>Shared use cases. Each call owns a scope; one conversation executes sequentially.</summary>
public sealed class WorkspaceService(IServiceScopeFactory scopes, ConversationGate gate,
    ProviderCatalog profiles, McpServerCatalog mcpServers, McpOrchestrationWorkflow? orchestration = null) : IWorkspaceClient
{
    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private static async Task<ConversationInfo> InfoAsync(ConversationService service, int id)
    {
        var c = await service.GetConversationAsync(id) ?? throw new KeyNotFoundException("Диалог не найден.");
        var summary = await service.GetSummaryAsync(id);
        var modules = ConversationModules.Resolve(c);
        return new(c.Id, c.Title, c.Model, c.AgentId, c.ProviderProfileId, c.MemoryStrategy,
            c.CompressionEnabled, c.ContextKeepLastMessages, c.ContextCompressionBatchSize,
            c.Temperature, c.MaxTokens, c.SystemPrompt, c.UpdatedAt, c.FactsJson, summary?.Content,
            c.TopP, c.FrequencyPenalty, c.PresencePenalty, c.Seed, c.ReasoningEffort, c.ReasoningBudgetTokens, c.WorkingMemoryJson, c.UserProfileJson,
            Tasks.TaskStateMachine.Parse(c.TaskStateJson), c.InvariantStateJson, modules, c.EvolvingMemoryJson, modules.McpServerId);
    }

    public Task<IReadOnlyList<ProviderInfo>> ProvidersAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ProviderInfo>>(
        profiles.Profiles.Select(p => new ProviderInfo(p.Id, p.Name, p.Type, p.BaseUrl, p.DefaultModel, p.SupportsTools,
            !p.RequireApiKey || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(p.ApiKeyEnvironmentVariable ?? "")))).ToList());

    public Task<IReadOnlyList<AgentInfo>> AgentsAsync(CancellationToken ct = default) => InScopeAsync(sp =>
        Task.FromResult<IReadOnlyList<AgentInfo>>(sp.GetRequiredService<AgentRegistry>().GetAvailableAgents()
            .Select(a => new AgentInfo(a.Id, a.DisplayName, a.Description)).ToList()));

    public Task<IReadOnlyList<McpServerInfo>> McpServersAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<McpServerInfo>>(orchestration == null ? mcpServers.List() :
            [.. mcpServers.List(), new(McpOrchestrationChatEvidence.ServerGroupId, McpOrchestrationChatEvidence.ServerGroupName)]);

    public async Task<McpServerProbe> ProbeMcpServerAsync(string serverId, CancellationToken ct = default)
    {
        if (serverId == McpOrchestrationChatEvidence.ServerGroupId && orchestration != null)
        {
            var probes = (await orchestration.ProbeAsync(ct)).Select(connection => connection.Probe).ToArray();
            bool connected = probes.Any(probe => probe.Connected);
            return new(serverId, McpOrchestrationChatEvidence.ServerGroupName, connected,
                connected ? null : "Ни один сервер группы не подключился.", []) { Servers = probes };
        }
        var server = mcpServers.Find(serverId) ?? throw new KeyNotFoundException("MCP-сервер не найден.");
        await using var session = await server.OpenAsync(ct);
        return session.Probe;
    }

    public Task<IReadOnlyList<string>> ModelsAsync(int id, CancellationToken ct = default) => InScopeAsync(async sp =>
    {
        var provider = await sp.GetRequiredService<ProviderManager>().GetProviderForConversationAsync(id, ct);
        if (provider is UniversalAI.Providers.Local.LlamaCppProvider local)
            return [local.ModelId];
        if (provider is UniversalAI.Providers.OpenAICompatible.OpenAICompatibleProvider compatible)
            return (IReadOnlyList<string>)(await compatible.GetModelsAsync(ct)).Select(m => m.Id).ToList();
        return [(await InfoAsync(sp.GetRequiredService<ConversationService>(), id)).Model];
    });

    public Task<TokenStatistics> TokensAsync(int id, CancellationToken ct = default) => InScopeAsync(async sp =>
    {
        var service = sp.GetRequiredService<ConversationService>();
        _ = await InfoAsync(service, id);
        var summary = await service.GetSummaryAsync(id, ct);
        var conversation = (await service.GetConversationAsync(id))!;
        return new TokenStatistics(TokenUsageCalculator.SummarizeHistory(await service.GetMessagesAsync(id, ct)),
            (summary?.PromptTokens ?? 0) + conversation.FactsPromptTokens + conversation.ProfilePromptTokens,
            (summary?.CompletionTokens ?? 0) + conversation.FactsCompletionTokens + conversation.ProfileCompletionTokens,
            (summary?.UsageComplete ?? true) && conversation.FactsUsageComplete && conversation.ProfileUsageComplete);
    });

    public Task<IReadOnlyList<ConversationInfo>> ListAsync(CancellationToken ct = default) => InScopeAsync(async sp =>
    {
        var service = sp.GetRequiredService<ConversationService>();
        var result = new List<ConversationInfo>();
        foreach (var row in await service.GetConversationsAsync(ct)) result.Add(await InfoAsync(service, row.Id));
        return (IReadOnlyList<ConversationInfo>)result;
    });
    public Task<ConversationInfo> GetAsync(int id, CancellationToken ct = default) =>
        InScopeAsync(sp => InfoAsync(sp.GetRequiredService<ConversationService>(), id));

    public async Task DeleteAsync(int id, CancellationToken ct = default)
    {
        using var lease = await gate.EnterAsync(id, ct);
        await InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var conversation = await db.Conversations.SingleOrDefaultAsync(c => c.Id == id, ct)
                ?? throw new KeyNotFoundException("Диалог не найден.");
            // Messages and summary belong to the conversation and cascade in the same transaction.
            db.Conversations.Remove(conversation);
            await db.SaveChangesAsync(ct);
            return true;
        });
    }

    public Task<ConversationInfo> CreateAsync(CreateConversationRequest request, CancellationToken ct = default) => InScopeAsync(async sp =>
    {
        var profile = profiles.Get(request.ProviderId ?? profiles.DefaultId);
        string model = profile.ResolveModel(request.Model);
        var agent = sp.GetRequiredService<AgentRegistry>().Get(request.AgentId);
        var service = sp.GetRequiredService<ConversationService>();
        int id = await service.CreateConversationAsync(ct);
        var c = (await service.GetConversationAsync(id))!;
        c.ProviderProfileId = profile.Id; c.Model = model; c.AgentId = request.AgentId;
        if (!string.IsNullOrWhiteSpace(request.Title)) c.Title = request.Title.Trim();
        await service.PrepareOpeningMessageAsync(c, agent.OpeningMessage, ct);
        await sp.GetRequiredService<AppDbContext>().SaveChangesAsync(ct);
        return await InfoAsync(service, id);
    });

    public Task<MessagePage> MessagesAsync(int id, int offset = 0, int limit = 100, CancellationToken ct = default) => InScopeAsync(async sp =>
    {
        if (offset < 0 || limit is < 1 or > 500) throw new ArgumentException("offset >= 0; limit от 1 до 500.");
        var service = sp.GetRequiredService<ConversationService>();
        if (!await service.ConversationExistsAsync(id, ct)) throw new KeyNotFoundException("Диалог не найден.");
        return await service.GetMessagePageAsync(id, offset, limit, ct);
    });

    public async Task<ConversationInfo> UpdateAsync(int id, ConversationSettings settings, CancellationToken ct = default)
    {
        using var lease = await gate.EnterAsync(id, ct);
        return await InScopeAsync(async sp =>
        {
            var service = sp.GetRequiredService<ConversationService>();
            var c = await service.GetConversationAsync(id) ?? throw new KeyNotFoundException("Диалог не найден.");
            ValidateSettings(settings);
            if (settings.Model != null && (settings.ProviderId ?? c.ProviderProfileId) is { } selected)
                profiles.Get(selected).ResolveModel(settings.Model);
            if (settings.AgentId != null)
            {
                var agent = sp.GetRequiredService<AgentRegistry>().Get(settings.AgentId);
                if (c.AgentId != settings.AgentId) await service.PrepareOpeningMessageAsync(c, agent.OpeningMessage, ct);
                c.AgentId = settings.AgentId;
            }
            if (settings.ProviderId != null)
            {
                var profile = profiles.Get(settings.ProviderId);
                c.ProviderProfileId = profile.Id; c.ProviderConnectionId = null; c.Model = profile.DefaultModel;
                if (!profile.SupportsTools && settings.AgentId == null && c.AgentId is not ("revit-manual" or "revit-hybrid" or "revit-cited" or "revit-dialog")) c.AgentId = "direct";
            }
            if (settings.MemoryStrategy != null) c.MemoryStrategy = settings.MemoryStrategy;
            await using var transaction = await sp.GetRequiredService<AppDbContext>().Database.BeginTransactionAsync(ct);
            if (settings.Modules != null || settings.McpServerId != null)
            {
                var before = ConversationModules.Resolve(c);
                var selectedMcp = settings.McpServerId switch
                {
                    null => before.McpServerId,
                    "" => null,
                    _ => settings.McpServerId
                };
                var modules = (settings.Modules ?? before) with
                {
                    McpServerId = selectedMcp,
                    PendingManualReport = selectedMcp == before.McpServerId &&
                        selectedMcp is ManualReportsMcpServer.Id or McpOrchestrationChatEvidence.ServerGroupId ? before.PendingManualReport : null
                };
                if (before.Invariants != modules.Invariants)
                {
                    var invariants = Invariants.InvariantPolicy.Parse(c.InvariantStateJson);
                    invariants = invariants with { Audit = [.. invariants.Audit,
                        new(DateTimeOffset.UtcNow, "$module.enabled", before.Invariants.ToString(), modules.Invariants.ToString())] };
                    c.InvariantStateJson = System.Text.Json.JsonSerializer.Serialize(invariants);
                }
                c.ModulesJson = System.Text.Json.JsonSerializer.Serialize(modules);
                if (!string.IsNullOrEmpty(settings.McpServerId) && settings.AgentId == null && c.AgentId == "direct" &&
                    profiles.Get(c.ProviderProfileId ?? profiles.DefaultId).SupportsTools)
                    c.AgentId = ToolCallingAgent.AgentId;
            }
            if (settings.WorkingMemoryJson != null) c.WorkingMemoryJson = settings.WorkingMemoryJson;
            if (settings.LongTermMemoryJson != null) c.FactsJson = settings.LongTermMemoryJson;
            if (settings.UserProfileJson != null) c.UserProfileJson = settings.UserProfileJson;
            if (settings.ClearMaxTokens) c.MaxTokens = null;
            if (settings.ClearShortTerm) await service.ClearShortTermAsync(id, ct);
            if (settings.ResetGeneration) await service.ResetGenerationSettingsAsync(id);
            if (settings.ClearReasoning) { c.ReasoningEffort = null; c.ReasoningBudgetTokens = null; }
            await service.UpdateSettingsAsync(id, systemPrompt: settings.SystemPrompt, model: settings.Model,
                temperature: settings.Temperature, maxTokens: settings.MaxTokens, topP: settings.TopP,
                frequencyPenalty: settings.FrequencyPenalty, presencePenalty: settings.PresencePenalty,
                seed: settings.Seed, reasoningEffort: settings.ReasoningEffort, reasoningBudgetTokens: settings.ReasoningBudgetTokens);
            await service.SetCompressionAsync(id, settings.CompressionEnabled, settings.Keep, settings.Batch, ct);
            if (settings.Title != null) await service.RenameConversationAsync(id, settings.Title);
            await sp.GetRequiredService<AppDbContext>().SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return await InfoAsync(service, id);
        });
    }

    private void ValidateSettings(ConversationSettings s)
    {
        if (s.MemoryStrategy != null && s.MemoryStrategy is not ("Summary" or "SlidingWindow" or "StickyFacts" or "Layered"))
            throw new ArgumentException("Стратегия: Summary, SlidingWindow, StickyFacts или Layered.");
        if (s.WorkingMemoryJson != null) _ = Context.LayeredMemory.Parse(s.WorkingMemoryJson);
        if (s.LongTermMemoryJson != null) _ = Context.LayeredMemory.Parse(s.LongTermMemoryJson);
        if (s.UserProfileJson != null) _ = Context.UserProfileMemory.Parse(s.UserProfileJson);
        if (s.Keep is < 2 || s.Batch is < 1 || s.MaxTokens is < 1 ||
            s.Temperature is < 0 or > 2 || s.Temperature.HasValue && !double.IsFinite(s.Temperature.Value))
            throw new ArgumentException("Проверьте параметры генерации и памяти.");
        if (s.Model != null && string.IsNullOrWhiteSpace(s.Model)) throw new ArgumentException("Модель пустая.");
        if (s.SystemPrompt != null && string.IsNullOrWhiteSpace(s.SystemPrompt)) throw new ArgumentException("Промпт пустой.");
        if (s.Title != null && string.IsNullOrWhiteSpace(s.Title)) throw new ArgumentException("Название пустое.");
        if (!string.IsNullOrEmpty(s.McpServerId) && mcpServers.Find(s.McpServerId) == null &&
            (s.McpServerId != McpOrchestrationChatEvidence.ServerGroupId || orchestration == null))
            throw new ArgumentException("Неизвестный MCP-сервер.");
    }

    public async Task ResetAsync(int id, CancellationToken ct = default)
    {
        using var lease = await gate.EnterAsync(id, ct);
        await InScopeAsync(async sp => { await sp.GetRequiredService<ConversationService>().ClearConversationAsync(id, ct); return true; });
    }

    public async Task<AgentTurnResult> SendAsync(int id, string content, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(content)) throw new ArgumentException("Сообщение пустое.");
        using var lease = await gate.EnterAsync(id, ct);
        return await InScopeAsync(async sp =>
        {
            var conversations = sp.GetRequiredService<ConversationService>();
            var c = await conversations.GetConversationAsync(id)
                ?? throw new KeyNotFoundException("Диалог не найден.");
            var modules = ConversationModules.Resolve(c);
            if (modules.Invariants || content.StartsWith("/invariant", StringComparison.Ordinal))
                return await sp.GetRequiredService<InvariantAgent>().RunAsync(id, content, ct);
            if (content.StartsWith("/remember ", StringComparison.Ordinal))
                return await sp.GetRequiredService<EvolvingMemoryAgent>().RunAsync(id, content, ct);
            if ((modules.Tasks && c.AgentId != "revit-dialog") || content.StartsWith("/task ", StringComparison.OrdinalIgnoreCase))
                return await sp.GetRequiredService<TaskWorkflowAgent>().RunAsync(id, content, ct);
            string baseAgent = c.AgentId is "task" or "invariants" ? "direct" : c.AgentId;
            if (baseAgent == ToolCallingAgent.AgentId && modules.McpServerId == ManualReportsMcpServer.Id &&
                ManualReportCommand.Resolve(content, modules.PendingManualReport, ManualReportPeriod.Today()) is { } report)
                return await ManualReportChatTurn.RunAsync(sp, conversations, c, modules, report, content,
                    profiles.Get(c.ProviderProfileId ?? profiles.DefaultId).Name, ct);
            if (modules.McpServerId == McpOrchestrationChatEvidence.ServerGroupId && orchestration != null &&
                await McpOrchestrationChatTurn.TryRunAsync(sp, conversations, c, modules, orchestration, content,
                    profiles.Get(c.ProviderProfileId ?? profiles.DefaultId).Name, ct) is { } handled)
                return handled;
            return await sp.GetRequiredService<AgentRegistry>().Get(baseAgent).RunAsync(id, content, ct);
        });
    }

    public async Task<ConversationInfo> CompressAsync(int id, CancellationToken ct = default)
    {
        using var lease = await gate.EnterAsync(id, ct);
        return await InScopeAsync(async sp =>
        {
            var service = sp.GetRequiredService<ConversationService>();
            var c = await service.GetConversationAsync(id) ?? throw new KeyNotFoundException("Диалог не найден.");
            if (!c.CompressionEnabled || c.MemoryStrategy != "Summary") throw new ArgumentException("Включите стратегию Summary.");
            var provider = await sp.GetRequiredService<ProviderManager>().GetProviderForConversationAsync(id, ct);
            await sp.GetRequiredService<ContextCompressionService>().PrepareAsync(c, await service.GetMessagesAsync(id, ct), provider, ct, force: true);
            return await InfoAsync(service, id);
        });
    }

    public async Task<ConversationInfo> BranchAsync(int id, string title, CancellationToken ct = default)
    {
        using var lease = await gate.EnterAsync(id, ct);
        return await InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var service = sp.GetRequiredService<ConversationService>();
            var original = await db.Conversations.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct)
                ?? throw new KeyNotFoundException("Диалог не найден.");
            original.Id = 0; original.Title = string.IsNullOrWhiteSpace(title) ? original.Title + " (ветка)" : title.Trim();
            original.CreatedAt = original.UpdatedAt = DateTime.UtcNow;
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            db.Conversations.Add(original); await db.SaveChangesAsync(ct);
            var messages = await db.ChatMessages.AsNoTracking().Where(m => m.ConversationId == id).ToListAsync(ct);
            foreach (var message in messages) { message.Id = 0; message.ConversationId = original.Id; message.Conversation = null!; }
            db.ChatMessages.AddRange(messages);
            var summary = await db.ContextSummaries.AsNoTracking().SingleOrDefaultAsync(s => s.ConversationId == id, ct);
            if (summary != null) { summary.ConversationId = original.Id; db.ContextSummaries.Add(summary); }
            await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
            return await InfoAsync(service, original.Id);
        });
    }
}
