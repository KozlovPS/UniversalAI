using System.Text.Json;
using UniversalAI.Benchmarks.Runtime;

namespace UniversalAI.Benchmarks.Reporting;

public sealed record ReportSettings
{
    public bool CollectionEnabled { get; init; }
    public int IntervalMinutes { get; init; } = 15;
    public bool ReportEnabled { get; init; }
    public TimeOnly ReportTime { get; init; } = new(9, 0);
}

public sealed record ReportTiming(TimeSpan? CollectionIntervalOverride = null, TimeSpan? PollInterval = null);

public sealed record ReportRun(string RunId, string BenchmarkId, string Model,
    DateTimeOffset FinishedAt, RunStatus Status, int Calls, int Errors);

public sealed record ReportCollection(Guid Id, DateTimeOffset ScheduledAt, DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt, DateTimeOffset From, DateTimeOffset To, IReadOnlyList<ReportRun> Runs,
    string? Error = null);

public sealed record DailyRunReport(DateOnly Date, DateTimeOffset From, DateTimeOffset To,
    DateTimeOffset ScheduledAt, DateTimeOffset PublishedAt, int Completed, int Failed, int Cancelled,
    int Interrupted, long Calls, long Errors, IReadOnlyList<ReportRun> Runs);

public sealed record ReportTrace(Guid Id, string Operation, DateTimeOffset StartedAt, DateTimeOffset FinishedAt,
    Guid? CollectionId, DateOnly? ReportDate, string? ProtocolVersion, JsonElement? Discovery,
    IReadOnlyList<ReportToolCall> Calls, string? Error);

public sealed record ReportDashboard(ReportSettings Settings, DateTimeOffset? NextCollectionAt,
    DateTimeOffset? NextReportAt, DateOnly? PendingReportDate, DateTimeOffset? LastSuccessfulCollectionAt,
    string? CollectionError, string? ReportError, IReadOnlyList<ReportCollection> Collections,
    IReadOnlyList<DailyRunReport> Reports, IReadOnlyList<ReportTrace> Traces);

public static class ReportPeriods
{
    private static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");

    public static DateTimeOffset ToMoscow(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, Moscow);

    public static DateOnly DateInMoscow(DateTimeOffset time) => DateOnly.FromDateTime(ToMoscow(time).DateTime);

    public static DateTimeOffset Midnight(DateOnly date) => AtLocalTime(date, TimeOnly.MinValue);

    public static DateTimeOffset ReleaseTime(DateOnly date, TimeOnly time) => AtLocalTime(date.AddDays(1), time);

    private static DateTimeOffset AtLocalTime(DateOnly date, TimeOnly time)
    {
        DateTime local = date.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, Moscow.GetUtcOffset(local)).ToUniversalTime();
    }
}
