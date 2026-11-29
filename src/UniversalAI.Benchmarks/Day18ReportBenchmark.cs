using System.Globalization;
using System.Text;
using System.Text.Json;
using UniversalAI.Benchmarks.Reporting;
using UniversalAI.Benchmarks.Runtime;

namespace UniversalAI.Benchmarks;

public sealed class Day18ReportBenchmark : IBenchmark
{
    public const string IntervalEvidence = "Сбор каждые 2,4 секунды реального времени, отчёт в 09:00 по Москве по календарю стенда.";
    public const string CollectionExpected = "Три автоматических сбора A+B, B+C и C, затем отчёт по A, B, C без двойного подсчёта.";
    public const string RecoveryExpected = "Новый процесс дочитывает данные, откладывает выпуск при ошибке и создаёт по одному отчёту за каждый пропущенный день.";
    public const string NoModel = "Без модели";
    public const string ModelExplanation = "Планировщик вызывает MCP напрямую и считает сводку в приложении. За этот эксперимент — 0 вызовов модели. Счётчики в сводках взяты из контрольных прогонов.";
    public const int CollectionIntervalMilliseconds = 2400;
    public const int PollIntervalMilliseconds = 75;
    private static readonly DateOnly FirstDay = new(2026, 10, 23);
    private static readonly DateTimeOffset FirstClock = new(2026, 10, 24, 5, 59, 44, TimeSpan.Zero);
    private static readonly DateTimeOffset RecoveryClock = new(2026, 10, 26, 7, 15, 0, TimeSpan.Zero);
    private static readonly ReportSettings Enabled = new() { CollectionEnabled = true, ReportEnabled = true };

    public BenchmarkDefinition Definition { get; } = new("day18", "Планировщик и фоновые задачи",
        "Фоновые сборы через MCP, дневная сводка и восстановление после перезапуска Web", false);

    public sealed record Check(string Name, bool Passed);
    public sealed record Stage(string Id, string Title, string Expected, List<Check> Checks)
    {
        public ReportDashboard? Snapshot { get; init; }
        public string? Error { get; init; }
        public string? WaitingFor { get; init; }
    }
    public sealed record Report(bool Completed, string? Error, Stage[] Stages, int? FirstProcessId,
        int? SecondProcessId, DateTimeOffset? StoppedAt, DateTimeOffset? RestartedAt, ReportDashboard? Deferred);
    private sealed record HostOptions(DateTimeOffset ClockAnchorUtc, int CollectionIntervalMilliseconds, int PollIntervalMilliseconds);

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        CancellationToken ct = context.CancellationToken;
        string trial = Path.Combine(context.Directory, "report-benchmark");
        Directory.CreateDirectory(trial);
        string fixture = Path.Combine(trial, "source.json");
        string options = Path.Combine(trial, "report-benchmark.json");
        Stage[] stages =
        [
            new("collection", "Автоматические сборы и сводка", CollectionExpected, []) { WaitingFor = "Запускаем первый процесс Web." },
            new("restart", "Перезапуск и догоняющий выпуск", RecoveryExpected, [])
        ];
        int active = 0;
        bool completed = false;
        string? error = null;
        int? firstProcess = null, secondProcess = null;
        DateTimeOffset? stoppedAt = null, restartedAt = null;
        ReportDashboard? deferred = null;
        ReportRun a = Run("a", FirstDay, 0, RunStatus.Completed, 2, 0);
        ReportRun b = Run("b", FirstDay, 1, RunStatus.Failed, 5, 2);
        ReportRun c = Run("c", FirstDay, 2, RunStatus.Cancelled, 3, 1);
        ReportRun d = Run("d", FirstDay.AddDays(1), 0, RunStatus.Interrupted, 7, 1);
        ReportRun e = Run("e", FirstDay.AddDays(1), 17, RunStatus.Completed, 8, 1);

        context.Output.WriteLine("ДЕНЬ 18. ПЛАНИРОВЩИК И ФОНОВЫЕ ЗАДАЧИ");
        context.Output.WriteLine(IntervalEvidence);
        context.Output.WriteLine(ModelExplanation);
        context.Output.WriteLine("Два отдельных процесса Web. На время простоя стенд переносит календарь, каждый таймер работающего процесса использует реальное время.");
        await SaveAsync("fixtures.json", new { firstClock = FirstClock, recoveryClock = RecoveryClock,
            collectionIntervalMilliseconds = CollectionIntervalMilliseconds, runs = new[] { a, b, c, d, e } });
        await PublishAsync();

        try
        {
            context.Output.WriteLine("\nЭТАП 1 · АВТОМАТИЧЕСКИЕ СБОРЫ И СВОДКА");
            await WriteHostOptionsAsync(FirstClock);
            await WriteFixtureAsync(a, b);
            ReportDashboard before;
            await using (var web = await Day18WebHost.StartAsync(trial, Artifact("web-before-restart.log"), ct))
            {
                firstProcess = web.ProcessId;
                context.Output.WriteLine($"Запущен отдельный процесс UniversalAI.Web · PID {firstProcess}");
                var initial = await web.ReadAsync(ct);
                stages[active] = stages[active] with { Snapshot = initial, WaitingFor = "Проверяем исходные настройки и включаем расписания." };
                await PublishAsync();
                Check("Сбор и ежедневный выпуск выключены по умолчанию, интервал 15 минут, отчёт в 09:00",
                    initial.Settings == new ReportSettings());
                await web.ConfigureAsync(Enabled, ct);
                context.Output.WriteLine("Оба расписания включены одной настройкой. Браузер в стенде отсутствует.");
                before = await ObserveAsync(web, dashboard => Successful(dashboard).Length >= 1, "первый автоматический сбор",
                    "Ждём первого сбора. Источник подготовил контрольные прогоны A и B.");
                await WriteFixtureAsync(b, c);
                before = await ObserveAsync(web, dashboard => Successful(dashboard).Length >= 2, "второй автоматический сбор",
                    "Ждём второго сбора по таймеру. Источник вернёт B повторно и добавит C.");
                await WriteFixtureAsync(c);
                before = await ObserveAsync(web, dashboard => Successful(dashboard).Length >= 3, "третий автоматический сбор",
                    "Ждём третьего сбора по таймеру. Источник снова вернёт C.");
                await WriteFixtureAsync(d);
                before = await ObserveAsync(web, dashboard => dashboard.Reports.Any(item => item.Date == FirstDay) &&
                    Successful(dashboard).Any(item => item.Runs.Any(run => run.RunId == d.RunId)), "ежедневный отчёт и сбор на границе периода",
                    "Ждём 09:00 по календарю стенда. Дневная сводка должна учесть A, B и C. Прогон D относится к следующим суткам.");
                var successful = Successful(before);
                Check("Первые три сбора сохранили A+B, B+C и C в отдельных записях",
                    SameRuns(successful[0].Runs, a, b) && SameRuns(successful[1].Runs, b, c) && SameRuns(successful[2].Runs, c) &&
                    successful.Take(3).Select(item => item.Id).Distinct().Count() == 3);
                Check("Первый сбор начинается с полуночи предыдущего дня, следующие продвигают курсор",
                    successful[0].From == ReportPeriods.Midnight(FirstDay) &&
                    successful[1].From == successful[0].To && successful[2].From == successful[1].To &&
                    successful[0].StartedAt < successful[1].StartedAt && successful[1].StartedAt < successful[2].StartedAt &&
                    successful.Take(3).All(item => item.ScheduledAt <= item.StartedAt && item.StartedAt <= item.FinishedAt));
                Check("Каждый из первых трёх сборов фактически вызвал get_runs и save_collection через MCP",
                    successful.Take(3).All(collection => before.Traces.Any(trace => trace.CollectionId == collection.Id &&
                        IsTrace(trace, "collection", "get_runs", "save_collection"))));
                var firstReport = before.Reports.Single(item => item.Date == FirstDay);
                Check("Отчёт вышел по своему расписанию и прочитал накопленные данные через MCP",
                    firstReport.ScheduledAt == ReportPeriods.ReleaseTime(FirstDay, Enabled.ReportTime) &&
                    firstReport.PublishedAt >= firstReport.ScheduledAt && before.Traces.Any(trace => trace.ReportDate == FirstDay &&
                        IsTrace(trace, "report", "read_runs")));
                Check("Сводка содержит A, B и C по одному разу, раздельные статусы, 10 обращений и 3 ошибки",
                    Matches(firstReport, FirstDay, 1, 1, 1, 0, 10, 3, a, b, c));
                Check("Прогон D завершился ровно на правой границе и сохранился для следующего периода",
                    d.FinishedAt == firstReport.To && firstReport.Runs.All(item => item.RunId != d.RunId));
            }
            stoppedAt = DateTimeOffset.UtcNow;
            await SaveAsync("before-restart.json", before);

            active = 1;
            stages[active] = stages[active] with { WaitingFor = "Первый процесс остановлен. Запускаем второй с тем же хранилищем и переносим календарь на два срока выпуска." };
            await PublishAsync();
            context.Output.WriteLine("\nЭТАП 2 · ПЕРЕЗАПУСК И ДОГОНЯЮЩИЙ ВЫПУСК");
            context.Output.WriteLine($"Процесс {firstProcess} завершён · {stoppedAt:O}. Стенд пропускает два срока выпуска.");
            await WriteHostOptionsAsync(RecoveryClock);
            await SnapshotFile.WriteAllTextAsync(fixture, "{", ct);
            ReportDashboard after;
            await using (var web = await Day18WebHost.StartAsync(trial, Artifact("web-after-restart.log"), ct))
            {
                secondProcess = web.ProcessId;
                restartedAt = DateTimeOffset.UtcNow;
                context.Output.WriteLine($"Новый процесс UniversalAI.Web · PID {secondProcess} · {restartedAt:O}");
                deferred = await ObserveAsync(web, dashboard => dashboard.CollectionError != null &&
                    dashboard.Collections.Any(item => item.StartedAt >= RecoveryClock && item.Error != null),
                    "сбор с ошибкой и отложенный выпуск",
                    "Источник намеренно повреждён. Ждём ошибки сбора и проверяем, что ежедневный выпуск отложен.");
                Check("В новом процессе сохранены оба расписания, история сборов и выпущенный отчёт",
                    firstProcess != secondProcess && deferred.Settings == Enabled && before.Collections.All(item =>
                        deferred.Collections.Any(restored => restored.Id == item.Id && restored.FinishedAt == item.FinishedAt)) &&
                    deferred.Reports.Any(item => item.Date == FirstDay &&
                        item.PublishedAt == before.Reports.Single(report => report.Date == FirstDay).PublishedAt));
                Check("При ошибке сбора очередной выпуск ждёт данных, причина показана",
                    !string.IsNullOrWhiteSpace(deferred.CollectionError) && deferred.PendingReportDate == FirstDay.AddDays(1) &&
                    deferred.Reports.Count == before.Reports.Count);
                await SaveAsync("deferred-report.json", deferred);
                await WriteFixtureAsync(e);
                after = await ObserveAsync(web, dashboard => dashboard.CollectionError == null &&
                    dashboard.Reports.Any(item => item.Date == FirstDay.AddDays(1)) &&
                    dashboard.Reports.Any(item => item.Date == FirstDay.AddDays(2)), "успешный повторный сбор и догоняющие отчёты",
                    "Источник восстановлен. Ждём повторного сбора с сохранённого курсора и две отдельные сводки.");
                var actual = Successful(after);
                var lastBefore = actual.Last(item => item.StartedAt < RecoveryClock);
                var firstAfter = actual.First(item => item.StartedAt >= RecoveryClock);
                Check("После восстановления сбор продолжился с последнего успешного курсора и сохранил поздний прогон E",
                    firstAfter.From == lastBefore.To && SameRuns(firstAfter.Runs, e) &&
                    firstAfter.StartedAt > deferred.Collections.First(item => item.StartedAt >= RecoveryClock).StartedAt);
                Check("За время остановки не появилось вымышленных успешных сборов",
                    after.Collections.All(item => item.StartedAt < FirstClock.AddMinutes(2) || item.StartedAt >= RecoveryClock) &&
                    stoppedAt < restartedAt);
                var recovered = after.Reports.Single(item => item.Date == FirstDay.AddDays(1));
                Check("D попал только в следующий день, D и E дают 15 обращений и 2 ошибки",
                    Matches(recovered, FirstDay.AddDays(1), 1, 0, 0, 1, 15, 2, d, e) &&
                    after.Reports.Count(item => item.Runs.Any(run => run.RunId == d.RunId)) == 1);
                var empty = after.Reports.Single(item => item.Date == FirstDay.AddDays(2));
                Check("За пустой день сохранён отчёт с нулевыми итогами", Matches(empty, FirstDay.AddDays(2), 0, 0, 0, 0, 0, 0));
                Check("Выпущен ровно один отчёт за каждый пропущенный день с фактическим временем после восстановления",
                    after.Reports.Select(item => item.Date).Order().SequenceEqual([FirstDay, FirstDay.AddDays(1), FirstDay.AddDays(2)]) &&
                    new[] { recovered, empty }.All(item => item.PublishedAt >= firstAfter.FinishedAt && item.PublishedAt > item.ScheduledAt));
                Check("Догоняющие выпуски прочитали данные через MCP и показано время следующего выпуска",
                    after.Traces.Any(trace => trace.ReportDate == recovered.Date && IsTrace(trace, "report", "read_runs")) &&
                    after.Traces.Any(trace => trace.ReportDate == empty.Date && IsTrace(trace, "report", "read_runs")) &&
                    after.NextReportAt == ReportPeriods.ReleaseTime(FirstDay.AddDays(3), Enabled.ReportTime));
            }
            await SaveAsync("after-restart.json", after);
            completed = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error = "Эксперимент отменён.";
            stages[active] = stages[active] with { Error = error };
            throw;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            stages[active] = stages[active] with { Error = error };
            context.Output.WriteLine($"ОШИБКА · {error}");
        }
        finally
        {
            stages[active] = stages[active] with { WaitingFor = null };
            await PublishAsync();
        }
        return error == null && stages.All(stage => stage.Checks.Count > 0 && stage.Checks.All(check => check.Passed)) ? 0 : 1;

        async Task<ReportDashboard> ObserveAsync(Day18WebHost web, Func<ReportDashboard, bool> predicate, string description, string waitingFor)
        {
            stages[active] = stages[active] with { WaitingFor = waitingFor };
            await PublishAsync();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                while (true)
                {
                    ReportDashboard snapshot = await web.ReadAsync(deadline.Token);
                    var previous = stages[active].Snapshot;
                    stages[active] = stages[active] with { Snapshot = snapshot };
                    if (predicate(snapshot))
                    {
                        stages[active] = stages[active] with { WaitingFor = null };
                        context.Output.WriteLine($"Наблюдение · {description} · сборов {snapshot.Collections.Count}, сводок {snapshot.Reports.Count}");
                        if (snapshot.Collections.OrderByDescending(item => item.StartedAt).FirstOrDefault() is { } collection)
                            context.Output.WriteLine($"Последний сбор · {collection.StartedAt:O} · {ObservedRuns(collection)}");
                        return snapshot;
                    }
                    if (previous?.Collections.Count != snapshot.Collections.Count || previous?.Reports.Count != snapshot.Reports.Count)
                        await PublishAsync();
                    await Task.Delay(100, deadline.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Не удалось дождаться события «{description}». Причина сбора: {stages[active].Snapshot?.CollectionError ?? "не сохранена"}.");
            }
        }

        void Check(string name, bool passed)
        {
            stages[active].Checks.Add(new(name, passed));
            context.Output.WriteLine($"ПРОВЕРКА · {(passed ? "✓" : "✗")} {name}");
        }

        async Task PublishAsync()
        {
            var report = new Report(completed,
                error, stages, firstProcess, secondProcess, stoppedAt, restartedAt, deferred);
            await SaveAsync("report.json", report);
            await SaveAsync("experiment-view.json", new ExperimentPresentation { Stages = stages.Select(Presentation).ToList() });
            await SaveAsync("mcp-traces.json", stages.LastOrDefault(stage => stage.Snapshot != null)?.Snapshot?.Traces ?? []);
            await SnapshotFile.WriteAllTextAsync(Artifact("report.md"), Markdown(report), CancellationToken.None);
        }
        string Artifact(string name) => Path.Combine(context.Directory, name);
        Task SaveAsync<T>(string name, T value) =>
            SnapshotFile.WriteAllTextAsync(Artifact(name), JsonSerializer.Serialize(value, FileRunStore.Json), CancellationToken.None);
        Task WriteFixtureAsync(params ReportRun[] runs) =>
            SnapshotFile.WriteAllTextAsync(fixture, JsonSerializer.Serialize(runs, FileRunStore.Json), ct);
        Task WriteHostOptionsAsync(DateTimeOffset clock) =>
            SnapshotFile.WriteAllTextAsync(options, JsonSerializer.Serialize(
                new HostOptions(clock, CollectionIntervalMilliseconds, PollIntervalMilliseconds), FileRunStore.Json), ct);
    }

    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("День 18: --benchmark day18 --auto. Нужна сборка UniversalAI.Web. Вызовов LLM нет.");
        return Task.FromResult(args.Any(value => value is "--help" or "-h" or "help") ? 0 : 2);
    }

    private static ReportRun Run(string letter, DateOnly date, int hour, RunStatus status, int calls, int errors) =>
        new(letter.PadLeft(32, '0'), "day6", "Контрольный прогон " + letter.ToUpperInvariant(),
            ReportPeriods.Midnight(date).AddHours(hour), status, calls, errors);

    private static ReportCollection[] Successful(ReportDashboard dashboard) => dashboard.Collections
        .Where(item => item.Error == null).OrderBy(item => item.StartedAt).ToArray();

    private static bool SameRuns(IReadOnlyList<ReportRun> runs, params ReportRun[] expected) =>
        runs.OrderBy(item => item.RunId, StringComparer.Ordinal).SequenceEqual(expected.OrderBy(item => item.RunId, StringComparer.Ordinal));

    private static bool IsTrace(ReportTrace trace, string operation, params string[] tools) =>
        trace.Operation == operation && !string.IsNullOrWhiteSpace(trace.ProtocolVersion) && trace.Discovery != null &&
        trace.Error == null && trace.Calls.Select(call => call.Tool).SequenceEqual(tools) &&
        trace.Calls.All(call => call.Error == null && call.Result != null);

    private static bool Matches(DailyRunReport report, DateOnly date, int completed, int failed, int cancelled,
        int interrupted, long calls, long errors, params ReportRun[] runs) =>
        report.Date == date && report.From == ReportPeriods.Midnight(date) && report.To == ReportPeriods.Midnight(date.AddDays(1)) &&
        report.Completed == completed && report.Failed == failed && report.Cancelled == cancelled &&
        report.Interrupted == interrupted && report.Calls == calls && report.Errors == errors && SameRuns(report.Runs, runs);

    private static ExperimentStage Presentation(Stage stage)
    {
        List<ExperimentMetric> metrics = [];
        List<ExperimentChange> changes = [];
        if (stage.Snapshot is { } snapshot)
        {
            metrics.Add(new("Накоплено сборов", snapshot.Collections.Count.ToString(CultureInfo.InvariantCulture)));
            foreach (var collection in snapshot.Collections.Where(item => stage.Id == "collection" || item.StartedAt >= RecoveryClock).OrderBy(item => item.StartedAt))
            {
                string actual = ObservedRuns(collection);
                changes.Add(new($"Сбор · {ReportPeriods.ToMoscow(collection.StartedAt):dd.MM.yyyy HH:mm:ss}",
                    $"{ReportPeriods.ToMoscow(collection.From):dd.MM.yyyy HH:mm:ss} – {ReportPeriods.ToMoscow(collection.To):dd.MM.yyyy HH:mm:ss}",
                    actual));
            }
            foreach (var report in snapshot.Reports.OrderBy(item => item.Date))
            {
                metrics.Add(new($"Сводка за {report.Date:dd.MM.yyyy}", $"{report.Runs.Count} прогонов · {report.Calls} обращений · {report.Errors} ошибок",
                    $"Выпущена {ReportPeriods.ToMoscow(report.PublishedAt):dd.MM.yyyy HH:mm:ss} по Москве"));
                if (stage.Id == "collection" || report.Date > FirstDay)
                    changes.Add(new($"Сводка за {report.Date:dd.MM.yyyy}",
                        $"По расписанию {ReportPeriods.ToMoscow(report.ScheduledAt):dd.MM.yyyy HH:mm:ss}",
                        $"Фактически {ReportPeriods.ToMoscow(report.PublishedAt):dd.MM.yyyy HH:mm:ss} · {report.Runs.Count} прогонов"));
            }
        }
        if (stage.Error != null) metrics.Add(new("Ошибка этапа", stage.Error));
        foreach (var check in stage.Checks) metrics.Add(new(check.Name, check.Passed ? "Пройдена" : "Не пройдена"));
        return new() { Id = stage.Id, Title = stage.Title, Description = stage.Expected, Metrics = metrics, Changes = changes };
    }

    private static string ObservedRuns(ReportCollection collection) => collection.Error ??
        (collection.Runs.Count == 0 ? "Завершённых прогонов нет" : string.Join(", ", collection.Runs.Select(run => run.Model)));

    private static string Markdown(Report report)
    {
        var text = new StringBuilder("# День 18. Планировщик и фоновые задачи\n\n");
        text.AppendLine(IntervalEvidence).AppendLine();
        text.AppendLine(ModelExplanation).AppendLine();
        if (report.Error != null) text.AppendLine($"Ошибка — {report.Error}").AppendLine();
        if (report.FirstProcessId != null)
            text.AppendLine($"Первый процесс Web — {report.FirstProcessId}. Второй — {report.SecondProcessId?.ToString() ?? "ожидается"}.").AppendLine();
        foreach (var stage in report.Stages)
        {
            text.AppendLine($"## {stage.Title}").AppendLine().AppendLine(stage.Expected).AppendLine();
            foreach (var check in stage.Checks)
                text.AppendLine($"- {(check.Passed ? "✓" : "✗")} {check.Name}");
            if (stage.Snapshot is not { } snapshot) continue;
            text.AppendLine().AppendLine($"Сборов — {snapshot.Collections.Count}, записей выпуска — {snapshot.Reports.Count}.").AppendLine();
            text.AppendLine("| День по Москве | Завершено | С ошибкой | Отменено | Прервано | Обращения | Ошибки обращений | Выпуск по Москве |");
            text.AppendLine("|---|---:|---:|---:|---:|---:|---:|---|");
            foreach (var day in snapshot.Reports.OrderBy(item => item.Date))
                text.AppendLine($"| {day.Date:dd.MM.yyyy} | {day.Completed} | {day.Failed} | {day.Cancelled} | {day.Interrupted} | {day.Calls} | {day.Errors} | {ReportPeriods.ToMoscow(day.PublishedAt):dd.MM.yyyy HH:mm:ss} |");
            text.AppendLine();
        }
        return text.ToString();
    }
}
