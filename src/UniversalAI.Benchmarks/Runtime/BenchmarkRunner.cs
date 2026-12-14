using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using UniversalAI.Benchmarks.Reporting;
using UniversalAI.Configuration;
using UniversalAI.Core;
using UniversalAI.Core.Capabilities;
using UniversalAI.Providers;
using UniversalAI.Providers.Local;
using UniversalAI.Services.Orchestration;
using UniversalAI.Services.Providers;

namespace UniversalAI.Benchmarks.Runtime;

public sealed class BenchmarkRunner(BenchmarkRegistry registry, FileRunStore store,
    ProviderCatalog profiles, IProviderFactory providers)
{
    public async Task<BenchmarkRun> CreateAsync(string benchmarkId, BenchmarkSettings settings, CancellationToken ct = default,
        ProviderProfile? profileOverride = null)
    {
        var benchmark = registry.Get(benchmarkId);
        string id = benchmark.Definition.Id;
        bool localRewrite = id == "day23" && settings.ProviderId == "lsa";
        bool local = id is "day18" or "day21" or "day26" or "day27" or "day28" or "day29" || localRewrite;
        var profile = id switch
        {
            "day18" => new ProviderProfile { Id = "mcp", Name = "MCP", Type = "Local", RequireApiKey = false },
            "day21" => new ProviderProfile { Id = "lsa", Name = "Локальный индекс", Type = "Local", RequireApiKey = false },
            "day27" or "day28" => new ProviderProfile { Id = "llama.cpp", Name = "llama.cpp CPU", Type = "Local", RequireApiKey = false, DefaultModel = LocalChatGeneration.Model },
            "day29" => new ProviderProfile { Id = "llama.cpp", Name = "llama.cpp CPU", Type = "Local", RequireApiKey = false, DefaultModel = Day29OptimizationBenchmark.Models },
            "day26" => new ProviderProfile { Id = "llama.cpp", Name = "llama.cpp CPU", Type = "Local", RequireApiKey = false, DefaultModel = Day26HardwareBenchmark.Models },
            "day23" when localRewrite => new ProviderProfile { Id = "lsa", Name = "Локальная модель запроса", Type = "Local", RequireApiKey = false, DefaultModel = Day23RetrievalBenchmark.LocalModel },
            _ => profileOverride ?? profiles.Get(settings.ProviderId)
        };
        if (id == "day30" && (profile.Id != "proxyapi" || profile.Type != "OpenAICompatible" ||
            !Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var cloud) || cloud.IsLoopback || cloud.Scheme != "https"))
            throw new ArgumentException("Для гибридного эксперимента требуется серверный HTTPS-профиль ProxyAPI.");
        if (settings.Keep < 2 || settings.Batch < 1) throw new ArgumentException("keep >= 2, batch >= 1.");
        if (!local && profile.Type is not ("OpenAICompatible" or LlamaCppProvider.ProviderType)) throw new ArgumentException("Эти бенчмарки используют протокол OpenAI-compatible.");
        if (profile.Type == LlamaCppProvider.ProviderType)
        {
            profile.ResolveModel(settings.Model);
            if (id == "day8") settings = settings with { ContextWindowTokens = LlamaCppProvider.ContextWindow };
        }
        if (benchmarkId == "day5" && profile.Id != "proxyapi")
            throw new ArgumentException("Day-5 сравнивает зафиксированные облачные модели. Для локальной модели используйте другой эксперимент.");
        if (benchmarkId == "day3" && profile.ModelCapabilities?.SupportsReasoningEffort == false)
            throw new ArgumentException("Day-3 требует модель с поддержкой reasoning_effort.");
        // Freeze the endpoint and settings now, not when the queue eventually executes.
        var frozenProfile = JsonSerializer.Deserialize<ProviderProfile>(JsonSerializer.Serialize(profile))!;
        string model = id == "day18" ? Day18ReportBenchmark.NoModel : id == "day21" ? Indexing.CorpusEmbedding.Model : settings.Model ?? (benchmarkId is "day2" or "day4" or "day8" or "day9" or "day10" && profile.Id == "proxyapi"
            ? "openai/gpt-4o-mini" : profile.DefaultModel);
        if (id is "day27" or "day28") model = LocalChatGeneration.Model;
        if (id == "day28") settings = settings with { ContextWindowTokens = LlamaCppProvider.ContextWindow };
        if (id == "day29") { model = Day29OptimizationBenchmark.Models; settings = settings with { ContextWindowTokens = Day29OptimizationBenchmark.Variants[0].Window }; }
        if (localRewrite) model = Day23RetrievalBenchmark.LocalModel;
        if (id == "day26") model = Day26HardwareBenchmark.Models;
        if (string.IsNullOrWhiteSpace(model)) throw new ArgumentException("Укажите модель.");
        var run = new BenchmarkRun
        {
            Id = Guid.NewGuid().ToString("N"), BenchmarkId = benchmark.Definition.Id,
            Settings = local ? settings with { Model = null, ProviderId = profile.Id } : settings with { Model = model },
            Provider = frozenProfile, Model = model,
            ScenarioVersion = benchmark.Definition.ScenarioVersion, ScorerVersion = benchmark.Definition.ScorerVersion
        };
        await store.SaveAsync(run, ct);
        return run;
    }

    public async Task<BenchmarkRun> ExecuteAsync(BenchmarkRun run, TextWriter? console = null,
        bool interactive = false, CancellationToken ct = default)
    {
        if (run.Status != RunStatus.Queued) throw new InvalidOperationException("Запуск уже выполнялся.");
        string directory = store.GetArtifactsDirectory(run.Id);
        Directory.CreateDirectory(directory);
        await using var log = new StreamWriter(Path.Combine(store.GetDirectory(run.Id), "output.log"), append: false, new UTF8Encoding(false)) { AutoFlush = true };
        var writer = new TeeWriter(log, console);
        var materials = BenchmarkMaterialsCatalog.Create(registry.Get(run.BenchmarkId).Definition);
        // Save before the first API call, after each benchmark's empty-directory check.
        var saveMaterials = new Lazy<Task>(() => SnapshotFile.WriteAllTextAsync(Path.Combine(directory, "experiment-materials.json"),
            JsonSerializer.Serialize(materials, FileRunStore.Json), CancellationToken.None));
        try
        {
            ct.ThrowIfCancellationRequested();
            run = run with { Status = RunStatus.Running, StartedAt = DateTimeOffset.UtcNow };
            await store.SaveAsync(run, ct);
            await SnapshotFile.WriteAllTextAsync(Path.Combine(store.GetDirectory(run.Id), "pricing.json"),
                JsonSerializer.Serialize(PricingCatalog.Default, FileRunStore.Json), ct);
            writer.WriteLine($"ИСХОДНОЕ ЗАДАНИЕ БЕЗ СОКРАЩЕНИЙ\n{materials.AssignmentSource}\n{materials.Assignment}\nКОНЕЦ ИСХОДНОГО ЗАДАНИЯ\n");
            bool local = run.BenchmarkId is "day18" or "day21" or "day26" or "day27" or "day28" or "day29" || (run.BenchmarkId == "day23" && run.Provider.Id == "lsa");
            if (local) await saveMaterials.Value;
            int callNumber = run.CompletedCalls;
            RecordingProvider Record(IAIProvider inner) => new(inner, directory, ct, async () =>
            {
                run = run with { CompletedCalls = run.CompletedCalls + 1 };
                await store.SaveAsync(run, CancellationToken.None);
            }, () => saveMaterials.Value, run.BenchmarkId is "day16" or "day17" or "day19" or "day20" or "day26" or "day27" or "day28" or "day29" or "day30", () => Interlocked.Increment(ref callNumber));
            var recorder = local ? null : Record(providers.Create(run.Provider));
            int code = await registry.Get(run.BenchmarkId).ExecuteAsync(run.Settings, new BenchmarkExecutionContext
            {
                Directory = directory, Profile = new(run.Provider.Name, run.Provider.BaseUrl, run.Provider.ApiKeyEnvironmentVariable ?? "", run.Provider.ModelCapabilities),
                CreateProvider = () => recorder ?? throw new InvalidOperationException("Этот эксперимент выполняется без модели."),
                RecordLocalProvider = Record,
                Output = writer, Interactive = interactive, CancellationToken = ct, HttpRequests = recorder?.HttpRequests ?? []
            });
            ct.ThrowIfCancellationRequested();
            run = run with { Status = code == 0 ? RunStatus.Completed : RunStatus.Failed, ExitCode = code,
                Error = code == 0 ? null : "Эксперимент завершился с ошибкой. Подробности в журнале и артефактах." };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run = run with { Status = RunStatus.Cancelled, Error = "Выполнение отменено; частичные результаты сохранены." };
        }
        catch (Exception e)
        {
            run = run with { Status = RunStatus.Failed, Error = e.Message };
            writer.WriteLine(e.Message);
        }
        finally
        {
            run = run with { FinishedAt = DateTimeOffset.UtcNow };
            await store.SaveAsync(run, CancellationToken.None);
            await SnapshotFile.WriteAllTextAsync(Path.Combine(directory, "pricing.json"), JsonSerializer.Serialize(PricingCatalog.Default, FileRunStore.Json));
            await saveMaterials.Value;
        }
        return run;
    }

    private sealed class TeeWriter(TextWriter file, TextWriter? console) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(string? value) { file.Write(value); console?.Write(value); }
        public override void WriteLine(string? value) { file.WriteLine(value); console?.WriteLine(value); }
    }

    private sealed class RecordingProvider(IAIProvider inner, string directory, CancellationToken runToken,
        Func<Task> progress, Func<Task> saveMaterials, bool captureHttpBody, Func<int> nextNumber) : IAIProvider
    {
        private readonly List<BenchmarkHttpRequest> _httpRequests = [];
        public IReadOnlyList<BenchmarkHttpRequest> HttpRequests => _httpRequests;
        public string Name => inner.Name;
        public ProviderCapabilities Capabilities => inner.Capabilities;
        public async Task<ChatResult> SendMessageAsync(ChatRequest request, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(runToken, cancellationToken);
            linked.Token.ThrowIfCancellationRequested();
            await saveMaterials();
            int number = nextNumber();
            var clock = Stopwatch.StartNew();
            string kind = request.Messages.FirstOrDefault()?.Content is { } prompt &&
                (prompt.StartsWith("Сожми историю", StringComparison.Ordinal) || prompt == UniversalAI.Services.Context.StickyFactsMemory.Instructions || prompt == UniversalAI.Services.Context.UserProfileMemory.Instructions)
                ? "memory" : "answer";
            if (request.Messages.FirstOrDefault()?.Content.StartsWith(UniversalAI.Services.Tasks.TaskWorkflow.IntentInstructions, StringComparison.Ordinal) == true)
                kind = "task-intent";
            await File.AppendAllTextAsync(Path.Combine(directory, "api-requests.jsonl"),
                JsonSerializer.Serialize(new { number, kind, request }) + "\n", linked.Token);
            ChatResult? response = null; string? error = null;
            string? httpBody = null;
            var previousObserver = request.ObserveHttpBody;
            if (captureHttpBody)
            {
                request.ObserveHttpBody = body => { httpBody = body; previousObserver?.Invoke(body); };
            }
            try { response = await inner.SendMessageAsync(request, linked.Token); return response; }
            catch (Exception e) { error = e.Message; throw; }
            finally
            {
                request.ObserveHttpBody = previousObserver;
                if (httpBody != null)
                {
                    var recorded = new BenchmarkHttpRequest(number, httpBody);
                    await File.AppendAllTextAsync(Path.Combine(directory, BenchmarkHttpRequest.ArtifactName),
                        JsonSerializer.Serialize(recorded) + "\n");
                    _httpRequests.Add(recorded);
                }
                await File.AppendAllTextAsync(Path.Combine(directory, "api-calls.jsonl"),
                    JsonSerializer.Serialize(new { number, kind, model = request.Model, response, error, milliseconds = clock.ElapsedMilliseconds }) + "\n");
                await progress();
            }
        }
        public IAsyncEnumerable<string> StreamMessageAsync(ChatRequest request, CancellationToken cancellationToken = default) =>
            inner.StreamMessageAsync(request, cancellationToken);
    }
}

public static class BenchmarkRegistration
{
    public static IServiceCollection AddUniversalAIBenchmarks(this IServiceCollection services)
    {
        foreach (int number in new[] { 1, 2, 6, 7, 8 })
        {
            int day = number;
            var assignment = CourseAssignments.Find("day" + day)!;
            services.AddSingleton<IBenchmark>(new DayBenchmark(new("day" + day, assignment.Title,
                day == 2 ? "6 способов контроля формата × 3 повтора: JSON, max_tokens, stop и строгая schema"
                : day == 6 ? "Без инструментов, один инструмент и два зависимых вызова подряд"
                : day == 7 ? "SQLite: история с tool calls/results, закрытие runtime и восстановление"
                : day == 8 ? "Токены короткого/длинного диалога и фактическая ошибка переполнения"
                : "Один запрос через HTTP API, ответ и вывод результата", true), (s, c) => FoundationBenchmarks.ExecuteAsync(day, s, c)));
        }
        services.AddSingleton<IBenchmark>(new DayBenchmark(new("day3", "Промптинг", "Четыре стратегии и два уровня reasoning", true, HasReasoning: true, ScenarioVersion: "2"), Day3PromptingBenchmark.ExecuteAsync));
        services.AddSingleton<IBenchmark>(new DayBenchmark(new("day4", "Температура", "Повторяемость и разнообразие ответов", true, ScenarioVersion: "2"), Day4TemperatureBenchmark.ExecuteAsync));
        services.AddSingleton<IBenchmark>(new DayBenchmark(new("day5", "Сравнение моделей", "Точность, скорость и стоимость трёх моделей", false, ScenarioVersion: "2"), Day5ModelComparisonBenchmark.ExecuteAsync));
        services.AddSingleton<IBenchmark>(new DayBenchmark(new("day9", "Сжатие истории", "Полная история и накопительное summary", true, ScenarioVersion: "2"), Day9CompressionBenchmark.ExecuteAsync));
        services.AddSingleton<IBenchmark>(new DayBenchmark(new("day10", "Стратегии памяти", "Окно, facts, summary и независимые ветки", true, HasMemory: true, HasBranches: true, ScenarioVersion: "2"), Day10ContextBenchmark.ExecuteAsync));
        services.AddSingleton<IBenchmark>(new DayBenchmark(new("day11", "Слои памяти", "Диалог, задача и долговременные facts: состав промпта, токены и пошаговая очистка", true, ScenarioVersion: Day11MemoryLayersBenchmark.ScenarioVersion), Day11MemoryLayersBenchmark.ExecuteAsync));
        services.AddSingleton<BenchmarkRegistry>();
        services.AddSingleton<IBenchmark>(new DayBenchmark(new("day15", "Обновление памяти", "Четыре замены фактов, приоритет времени, журнал конфликтов и очистка задачи", true,
            ScenarioVersion: Day15MemoryUpdatesBenchmark.ScenarioVersion, ScorerVersion: Day15MemoryUpdatesBenchmark.ScorerVersion), Day15MemoryUpdatesBenchmark.ExecuteAsync));
        services.AddSingleton<IBenchmark>(new DayBenchmark(new("day14", "Инварианты", "Проверка решений кодом, 8 попыток обхода и явная замена с аудитом", true,
            ScenarioVersion: Day14InvariantsBenchmark.ScenarioVersion, ScorerVersion: Day14InvariantsBenchmark.ScorerVersion), Day14InvariantsBenchmark.ExecuteAsync));
        services.AddSingleton<IBenchmark>(new DayBenchmark(new("day13", "Состояние задачи", "Конечный автомат, утверждение плана, паузы, продолжение и запреты переходов", true,
            ScenarioVersion: Day13TaskStateBenchmark.ScenarioVersion, ScorerVersion: Day13TaskStateBenchmark.ScorerVersion), Day13TaskStateBenchmark.ExecuteAsync));
        services.AddSingleton<IBenchmark>(new DayBenchmark(new("day12", "Персонализация", "Три противоположных профиля, пополнение из диалога и устойчивость на 10 вопросах", true, ScenarioVersion: Day12PersonalizationBenchmark.ScenarioVersion, ScorerVersion: Day12PersonalizationBenchmark.ScorerVersion), Day12PersonalizationBenchmark.ExecuteAsync));
        services.AddSingleton<IBenchmark, Day16McpBenchmark>();
        services.AddHttpClient(Day17WeatherBenchmark.OracleClient, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
        });
        services.AddSingleton<IBenchmark, Day17WeatherBenchmark>();
        services.AddSingleton<IBenchmark, Day18ReportBenchmark>();
        services.AddSingleton<IBenchmark, Day19McpCompositionBenchmark>();
        services.AddSingleton<IBenchmark, Day20McpOrchestrationBenchmark>();
        services.AddSingleton<IBenchmark, Day21IndexBenchmark>();
        services.AddSingleton<IBenchmark, Day22RagBenchmark>();
        services.AddSingleton<IBenchmark, Day23RetrievalBenchmark>();
        services.AddSingleton<IBenchmark, Day24CitationBenchmark>();
        services.AddSingleton<IBenchmark, Day25DialogueBenchmark>();
        services.AddSingleton<IBenchmark, Day26HardwareBenchmark>();
        services.AddSingleton<IBenchmark, Day27TelegramBenchmark>();
        services.AddSingleton<IBenchmark, Day28LocalRagBenchmark>();
        services.AddSingleton<IBenchmark, Day29OptimizationBenchmark>();
        services.AddSingleton<IBenchmark, Day30HybridBenchmark>();
        services.AddScoped<Services.Agents.IAgent, Indexing.RevitConversationAgent>();
        services.AddScoped<Services.Agents.IAgent, Indexing.RevitCitationAgent>();
        services.AddScoped<Services.Agents.IAgent, Indexing.RevitManualAgent>();
        services.AddScoped<Services.Agents.IAgent>(sp => new Indexing.RevitManualAgent(sp.GetRequiredService<Services.ChatService>(), hybrid: true));
        services.AddSingleton<FileRunStore>();
        services.AddSingleton<BenchmarkRunner>();
        services.AddSingleton<RunMetricsReader>();
        services.AddOnDemandReports();
        services.AddMcpOrchestrationServers();
        return services;
    }
}
