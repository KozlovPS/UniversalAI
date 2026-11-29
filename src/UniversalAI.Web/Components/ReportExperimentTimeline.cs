using UniversalAI.Benchmarks;
using UniversalAI.Benchmarks.Reporting;

namespace UniversalAI.Web.Components;

internal static class ReportExperimentTimeline
{
    public sealed record Fact(string Label, string Value);
    public sealed record Event(string Title, string Summary, DateTimeOffset? At, IReadOnlyList<Fact> Facts,
        ReportTrace? Trace = null, bool IsError = false);

    public static IReadOnlyList<Event> Build(Day18ReportBenchmark.Report? evidence, string? stageId)
    {
        var stage = evidence?.Stages.FirstOrDefault(item => item.Id == stageId);
        if (evidence is null || stage is null) return [];

        bool recovery = stage.Id == "restart";
        var previous = recovery ? evidence.Stages.FirstOrDefault(item => item.Id == "collection")?.Snapshot : null;
        var deferred = recovery ? evidence.Deferred : null;
        var snapshot = stage.Snapshot ?? deferred;
        var events = ProcessEvents(evidence, recovery, previous, snapshot);
        if (snapshot is not null)
            events.AddRange(SchedulerEvents(snapshot, previous, deferred, recovery));
        if (stage.Error is { } error)
            events.Add(new("Этап завершился с ошибкой", error, null, [], IsError: true));
        return events;
    }

    private static List<Event> ProcessEvents(Day18ReportBenchmark.Report evidence, bool recovery,
        ReportDashboard? previous, ReportDashboard? snapshot)
    {
        List<Event> events = [];
        if (recovery)
        {
            if (evidence.StoppedAt is { } stoppedAt)
            {
                events.Add(new("Первый процесс остановлен",
                    "На время остановки стенд переводит календарь вперёд через два назначенных выпуска.", null,
                    [new("PID", evidence.FirstProcessId?.ToString() ?? "—"), new("Реальное время остановки по Москве", MoscowTime(stoppedAt))]));
            }
            if (evidence.SecondProcessId is { } second)
            {
                List<Fact> facts = [new("PID нового процесса", second.ToString())];
                if (evidence.RestartedAt is { } restartedAt)
                    facts.Add(new("Реальное время запуска по Москве", MoscowTime(restartedAt)));
                if (previous?.LastSuccessfulCollectionAt is { } cursor)
                    facts.Add(new("Последняя успешная отметка сбора", MoscowTime(cursor)));
                if (snapshot is not null && previous is not null)
                    facts.Add(new("В истории до перезапуска", $"Сборы — {previous.Collections.Count}, сводки — {previous.Reports.Count}"));
                bool restored = snapshot is not null && previous is not null && snapshot.Settings == previous.Settings &&
                    previous.Collections.All(item => snapshot.Collections.Any(saved => saved.Id == item.Id)) &&
                    previous.Reports.All(item => snapshot.Reports.Any(saved => saved.Date == item.Date));
                events.Add(new("Запущен новый процесс Web", restored
                    ? "Он открыл то же хранилище и восстановил расписания, историю сборов и выпущенные сводки."
                    : "Новый процесс открывает хранилище предыдущего запуска.", null, facts));
            }
        }
        else
        {
            if (evidence.FirstProcessId is { } first)
                events.Add(new("Стенд запущен", "В отдельном процессе Web работают планировщик и MCP-сервер.", null,
                    [new("PID первого процесса", first.ToString())]));
            if (snapshot is { Settings: { CollectionEnabled: true, ReportEnabled: true } })
                events.Add(new("Включены оба расписания",
                    "Первый сбор начинается сразу. Дальше таймер сам запускает сборы и в назначенное время выпускает сводку за предыдущие сутки.", null,
                    [new("Интервал сборов на стенде", "2,4 секунды"), new("Ежедневный выпуск по Москве", snapshot.Settings.ReportTime.ToString("HH:mm"))]));
        }
        return events;
    }

    private static IEnumerable<Event> SchedulerEvents(ReportDashboard snapshot, ReportDashboard? previous,
        ReportDashboard? deferred, bool recovery)
    {
        var earlierCollections = previous?.Collections ?? [];
        var earlierCollectionIds = earlierCollections.Select(item => item.Id).ToHashSet();
        var collections = snapshot.Collections.Concat(deferred?.Collections ?? [])
            .Where(item => !earlierCollectionIds.Contains(item.Id)).DistinctBy(item => item.Id).OrderBy(item => item.StartedAt).ToArray();
        var traces = snapshot.Traces.Concat(deferred?.Traces ?? []).DistinctBy(trace => trace.Id).ToArray();
        var knownRuns = earlierCollections.Where(item => item.Error is null).SelectMany(item => item.Runs)
            .Select(run => run.RunId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var firstCollection = earlierCollections.Concat(collections).MinBy(item => item.StartedAt);
        DateTimeOffset? firstDayEnd = firstCollection is null ? null
            : ReportPeriods.Midnight(ReportPeriods.DateInMoscow(firstCollection.From).AddDays(1));
        List<Event> events = [];
        bool retrying = false;
        for (int index = 0; index < collections.Length; index++)
        {
            var collection = collections[index];
            var trace = traces.FirstOrDefault(item => item.CollectionId == collection.Id);
            if (collection.Error is not null)
            {
                var deferredDate = deferred?.PendingReportDate ?? snapshot.PendingReportDate;
                events.Add(FailedCollection(collection, trace, deferredDate));
                retrying = true;
            }
            else
            {
                events.Add(SavedCollection(collection, trace, knownRuns, firstDayEnd, recovery, retrying, index + 1));
                retrying = false;
            }
        }

        var earlierDates = (previous?.Reports ?? []).Select(item => item.Date).ToHashSet();
        foreach (var report in snapshot.Reports.Where(item => !earlierDates.Contains(item.Date)).OrderBy(item => item.Date))
        {
            var trace = traces.FirstOrDefault(item => item.ReportDate == report.Date && item.Error is null);
            events.Add(PublishedReport(report, trace, recovery));
        }
        var earlierTraceIds = (previous?.Traces ?? []).Select(item => item.Id).ToHashSet();
        foreach (var trace in traces.Where(item => item.ReportDate is not null && item.Error is not null && !earlierTraceIds.Contains(item.Id)))
        {
            events.Add(new($"Ошибка выпуска за {trace.ReportDate:dd.MM.yyyy}", "Планировщик повторит выпуск после ошибки MCP.",
                trace.StartedAt, [new("Причина", DescribeError(trace.Error!))], trace, IsError: true));
        }

        return events.OrderBy(item => item.At);
    }

    private static Event SavedCollection(ReportCollection collection, ReportTrace? trace, HashSet<string> knownRuns,
        DateTimeOffset? firstDayEnd, bool recovery, bool retrying, int number)
    {
        List<ReportRun> added = [];
        List<ReportRun> repeated = [];
        foreach (var run in collection.Runs)
        {
            if (knownRuns.Add(run.RunId)) added.Add(run);
            else repeated.Add(run);
        }
        List<Fact> facts = [new("По расписанию", MoscowTime(collection.ScheduledAt)),
            new("Окно сбора", $"{MoscowTime(collection.From)} → {MoscowTime(collection.To)}"),
            new("Получены прогоны", RunNames(collection.Runs)), new("Добавлены впервые", RunNames(added)),
            new("Уникальных прогонов накоплено", knownRuns.Count.ToString())];
        if (repeated.Count > 0) facts.Add(new("Уже были в истории", RunNames(repeated)));
        var midnightRuns = added.Where(run => run.FinishedAt == firstDayEnd).ToArray();
        if (midnightRuns.Length > 0)
            facts.Add(new("Граница суток", $"Завершение {RunNames(midnightRuns)} пришлось ровно на полночь следующих суток."));
        string title = retrying ? "Повторный сбор прошёл успешно" : $"Автоматический сбор №{number}";
        string summary = recovery && retrying
            ? "Планировщик прочитал данные с прежней успешной отметки и сохранил результат. Выпуск сводок возобновился."
            : "Планировщик получил прогоны через MCP и сохранил результат сбора.";
        return new(title, summary, collection.StartedAt, facts, trace);
    }

    private static Event FailedCollection(ReportCollection collection, ReportTrace? trace, DateOnly? deferredDate)
    {
        List<Fact> facts = [new("Начало окна сбора", MoscowTime(collection.From)),
            new("Причина", DescribeError(collection.Error!))];
        if (deferredDate is { } date) facts.Add(new("Ожидает выпуска", $"Сводка за {date:dd.MM.yyyy}"));
        string summary = deferredDate is not null
            ? "Сбор прерван. Сводка ждёт успешного сбора, который начнётся с той же отметки."
            : "Планировщик повторит сбор с последней успешной отметки.";
        return new("Сбор завершился с ошибкой", summary, collection.StartedAt, facts, trace, IsError: true);
    }

    private static Event PublishedReport(DailyRunReport report, ReportTrace? trace, bool recovery)
    {
        string summary = report.Runs.Count == 0 ? "За этот день нет завершённых прогонов. Сохранена сводка с нулевыми итогами."
            : "Планировщик прочитал накопленные данные через MCP и посчитал каждый прогон один раз.";
        string title = recovery ? $"Догоняющая сводка за {report.Date:dd.MM.yyyy}" : $"Сводка за {report.Date:dd.MM.yyyy}";
        return new(title, summary, report.PublishedAt,
            [new("Выпуск по расписанию", MoscowTime(report.ScheduledAt)), new("Фактический выпуск", MoscowTime(report.PublishedAt)),
            new("Отчётное окно", $"{MoscowTime(report.From)} → {MoscowTime(report.To)}"), new("Прогоны в сводке", RunNames(report.Runs)),
            new("Статусы прогонов", $"Успешных — {report.Completed}, с ошибкой — {report.Failed}, отменённых — {report.Cancelled}, прерванных — {report.Interrupted}"),
            new("Записано обращений к модели", $"{report.Calls}, из них с ошибкой — {report.Errors}")], trace);
    }

    private static string DescribeError(string error) => error.Contains("The JSON value could not be converted", StringComparison.Ordinal)
        || error.Contains("does not contain any JSON tokens", StringComparison.Ordinal)
        ? "Контрольный файл с прогонами содержит повреждённый JSON." : error;

    private static string MoscowTime(DateTimeOffset date) => ReportPeriods.ToMoscow(date).ToString("dd.MM.yyyy HH:mm:ss");

    private static string RunNames(IReadOnlyList<ReportRun> runs)
    {
        const string prefix = "Контрольный прогон ";
        return runs.Count == 0 ? "—" : string.Join(" + ", runs.Select(run => run.Model.StartsWith(prefix, StringComparison.Ordinal)
            ? run.Model[prefix.Length..] : run.Model));
    }
}
