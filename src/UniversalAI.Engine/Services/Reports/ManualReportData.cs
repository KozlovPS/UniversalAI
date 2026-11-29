using System.Text.Json;
using ModelContextProtocol;

namespace UniversalAI.Services.Reports;

internal static class ManualReportData
{
    private static readonly HashSet<string> TerminalStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Completed", "Failed", "Cancelled", "Interrupted"
    };

    public static ManualReportPeriod MoscowPeriod(DateTimeOffset from, DateTimeOffset to)
    {
        if (from >= to) throw new McpException("Конец периода должен быть позже начала.");
        var period = new ManualReportPeriod(ManualReportPeriod.DateInMoscow(from), ManualReportPeriod.DateInMoscow(to).AddDays(-1));
        period.Validate();
        if (from != period.Start || to != period.End)
            throw new McpException("Границы периода должны совпадать с полуночью по Москве.");
        return period;
    }

    public static async Task<ManualReportSelection> ReadAsync(IManualReportRunSource source, ManualReportPeriod period, CancellationToken ct)
    {
        DateTimeOffset from = period.Start, to = period.End;
        try
        {
            var runs = (await source.ReadAsync(from, to, ct))
                .Where(run => run.FinishedAt >= from && run.FinishedAt < to && TerminalStatuses.Contains(run.Status))
                .ToArray();
            if (runs.Any(run => !HasValidMetrics(run)))
                throw new InvalidDataException("Источник вернул некорректные метрики завершённого прогона.");
            return new(period, runs);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or KeyNotFoundException)
        {
            throw new McpException($"Не удалось получить данные прогонов. {error.Message}", error);
        }
    }

    public static ManualReportSummary Summarize(ManualReportSelection selection)
    {
        selection.Period.Validate();
        var from = selection.Period.Start;
        var to = selection.Period.End;
        if (selection.Runs.Any(run => run == null || run.FinishedAt < from || run.FinishedAt >= to ||
                !TerminalStatuses.Contains(run.Status) || !HasValidMetrics(run)))
            throw new McpException("Выборка содержит некорректные прогоны или прогоны за пределами периода.");

        var runs = selection.Runs.DistinctBy(run => run.RunId, StringComparer.OrdinalIgnoreCase).ToArray();
        int Count(string status) => runs.Count(run => run.Status.Equals(status, StringComparison.OrdinalIgnoreCase));
        return new(selection.Period, runs, Count("Completed"), Count("Failed"), Count("Cancelled"), Count("Interrupted"),
            runs.Sum(run => (long)run.Calls), runs.Sum(run => (long)run.Errors));
    }

    private static bool HasValidMetrics(ManualReportRun run) => !string.IsNullOrWhiteSpace(run.RunId) &&
        run.Calls >= 0 && run.Errors >= 0 && run.Errors <= run.Calls;
}
