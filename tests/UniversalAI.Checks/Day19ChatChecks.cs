using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using UniversalAI.Configuration;
using UniversalAI.Core;
using UniversalAI.Core.Capabilities;
using UniversalAI.Providers;
using UniversalAI.Services;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Providers;
using UniversalAI.Services.Reports;

internal static class Day19ChatChecks
{
    public static async Task RunAsync(string root)
    {
        string directory = Path.Combine(root, "day19-chat");
        var configuration = new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build();
        var provider = new PipelineProvider();
        var source = new RunSource();
        var store = new ManualReportStore(Path.Combine(directory, "on-demand"));
        var server = new ManualReportsMcpServer(source, store, new AdvancingClock());

        await using var firstServices = CreateServices(directory, configuration, provider, server, store);
        await firstServices.InitializeUniversalAIAsync();
        var workspace = firstServices.GetRequiredService<IWorkspaceClient>();
        var chat = await workspace.CreateAsync(new("Отчёты", "ollama", "fake-local", "tools"));
        await workspace.UpdateAsync(chat.Id, new(McpServerId: ManualReportsMcpServer.Id));
        var probe = await workspace.ProbeMcpServerAsync(ManualReportsMcpServer.Id);
        Check(probe.Connected && probe.Tools.Count == 3 && probe.Tools.All(tool => tool.Enabled) && source.Windows.Count == 0,
            "Day19 chat: выбор сервера проверяет три MCP-инструмента без чтения данных");

        const string original = "Собери и сохрани сводку по экспериментам";
        var clarification = await workspace.SendAsync(chat.Id, original);
        Check(clarification.Response.Content.Contains("За какой период") && source.Windows.Count == 0 &&
            provider.Requests.Count == 0 && (await workspace.GetAsync(chat.Id)).Modules?.PendingManualReport?.OriginalCommand == original,
            "Day19 chat: уточнение даты сохраняет исходную команду и не вызывает модель или MCP");

        var branch = await workspace.BranchAsync(chat.Id, "Ветка с уточнением");
        await workspace.ResetAsync(branch.Id);
        Check((await workspace.GetAsync(branch.Id)).Modules?.PendingManualReport == null,
            "Day19 chat: сброс ветки очищает её ожидающее уточнение");

        await using var reopenedServices = CreateServices(directory, configuration, provider, server, store);
        var reopened = reopenedServices.GetRequiredService<IWorkspaceClient>();
        await reopened.UpdateAsync(chat.Id, new(Modules: new()));
        const string range = "с 10 по 12 ноября 2026";
        var completed = await reopened.SendAsync(chat.Id, range);
        var before = (await reopened.MessagesAsync(chat.Id)).Items.Last().ManualReport;
        Check(completed.ToolRounds == 3 && before is { SavedReportId: not null, Steps.Count: 3 } &&
            before.Steps.All(step => step is { Status: ManualReportStepStatus.Succeeded, Arguments: not null, McpResult: not null }) &&
            provider.Requests.First().Messages.Last().Content == original,
            "Day19 chat: новый workspace продолжает исходную команду, а сообщение хранит все три шага и журнал MCP");
        var window = source.Windows.Single();
        Check(window.From == new DateTimeOffset(2026, 11, 10, 0, 0, 0, TimeSpan.FromHours(3)) &&
            window.To == new DateTimeOffset(2026, 11, 13, 0, 0, 0, TimeSpan.FromHours(3)),
            $"Day19 chat: диапазон включает все три календарных дня по Москве. Получено {window.From:O} — {window.To:O}");

        await reopened.SendAsync(chat.Id, original + " за период с 10.11.2026 по 12.11.2026.");
        var latest = (await reopened.MessagesAsync(chat.Id)).Items.Last().ManualReport!;
        var versions = await store.ListAsync();
        Check(versions.Count == 2 && latest.SavedReportId == versions[0].Id && before?.SavedReportId == versions[1].Id &&
            versions[0].Url != versions[1].Url && await store.GetAsync(versions[1].Id) != null,
            "Day19 chat: повторный сбор создаёт новую версию, старый JSON и ссылка доступны");

        int beforeLookup = provider.Requests.Count;
        var shown = await reopened.SendAsync(chat.Id, "Покажи сохранённую сводку " + range);
        var shownEvidence = (await reopened.MessagesAsync(chat.Id)).Items.Last().ManualReport;
        Check(shownEvidence is { Steps.Count: 0 } && shownEvidence.SavedReportId == latest.SavedReportId &&
            shown.Response.Content.Contains("МСК") && source.Windows.Count == 2 && provider.Requests.Count == beforeLookup,
            "Day19 chat: показ последней версии выводит время создания и не запускает новый сбор");

        source.Empty = true;
        var today = ManualReportPeriod.Today();
        await reopened.SendAsync(chat.Id, original + " за вчера");
        var empty = (await reopened.MessagesAsync(chat.Id)).Items.Last().ManualReport!;
        Check(empty.Period.From == today.AddDays(-1) && empty.Period.Through == today.AddDays(-1) &&
            empty.SavedReportId == null &&
            empty.Steps.Select(step => step.Status).SequenceEqual([ManualReportStepStatus.Empty, ManualReportStepStatus.Skipped, ManualReportStepStatus.Skipped]) &&
            (await store.ListAsync()).Count == 2,
            "Day19 chat: «за вчера» использует предыдущий московский день, после пустой выборки сохранены два пропущенных шага");
        await reopened.SendAsync(chat.Id, "Сколько будет 2 + 2?");
        Check(provider.Requests.Last().Tools.Any(tool => tool.Name == "calculate") &&
            provider.Requests.Last().Tools.All(tool => tool.Name != ManualReportsMcpServer.GetRunsTool) && source.Windows.Count == 3,
            "Day19 chat: выбор сервера отчётов сохраняет обычные инструменты в постороннем ходе");
    }

    private static ServiceProvider CreateServices(string directory, IConfiguration configuration, PipelineProvider provider,
        ManualReportsMcpServer server, ManualReportStore store)
    {
        var services = new ServiceCollection();
        string? previous = Environment.GetEnvironmentVariable("UNIVERSALAI_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("UNIVERSALAI_DATA_DIR", directory);
            services.AddLogging().AddUniversalAI(configuration);
        }
        finally { Environment.SetEnvironmentVariable("UNIVERSALAI_DATA_DIR", previous); }
        services.AddSingleton<IProviderFactory>(new ModelFactory(provider));
        services.AddSingleton<IMcpServer>(server).AddSingleton(store).AddSingleton(new ManualReportWorkflow(server));
        return services.BuildServiceProvider();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("OK: " + message);
    }

    private sealed class RunSource : IManualReportRunSource
    {
        public bool Empty { get; set; }
        public List<(DateTimeOffset From, DateTimeOffset To)> Windows { get; } = [];

        public Task<IReadOnlyList<ManualReportRun>> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
        {
            Windows.Add((from, to));
            IReadOnlyList<ManualReportRun> runs = Empty ? [] : [new("a", "day6", "fixture", from.AddHours(1), "Completed", 3, 1)];
            return Task.FromResult(runs);
        }
    }

    private sealed class AdvancingClock : TimeProvider
    {
        private int _seconds;
        public override DateTimeOffset GetUtcNow() =>
            new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero).AddSeconds(Interlocked.Increment(ref _seconds));
    }

    private sealed class ModelFactory(IAIProvider provider) : IProviderFactory
    {
        public IAIProvider Create(ProviderProfile profile) => provider;
    }

    private sealed class PipelineProvider : IAIProvider
    {
        public string Name => "Model fixture";
        public ProviderCapabilities Capabilities { get; } = new() { SupportsFunctionCalling = true };
        public List<ChatRequest> Requests { get; } = [];

        public Task<ChatResult> SendMessageAsync(ChatRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (!request.Tools.Any(tool => tool.Name == ManualReportsMcpServer.SummarizeTool))
                return Task.FromResult(new ChatResult { Content = "4" });
            string[] names = [ManualReportsMcpServer.GetRunsTool, ManualReportsMcpServer.SummarizeTool, ManualReportsMcpServer.SaveTool];
            int step = request.Messages.Count(message => message.Role == "tool");
            return Task.FromResult(new ChatResult
            {
                FinishReason = "tool_calls",
                ToolCalls = [new() { Id = $"step-{step}", Function = new() { Name = names[step], Arguments = "{}" } }]
            });
        }

        public IAsyncEnumerable<string> StreamMessageAsync(ChatRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
