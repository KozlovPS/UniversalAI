using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalAI.Core;
using UniversalAI.Services.Agents;
using UniversalAI.Services.Mcp;

namespace UniversalAI.Services.Reports;

public sealed record ManualReportPeriod(DateOnly From, DateOnly Through)
{
    private static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");

    [JsonIgnore] public DateTimeOffset Start => AtMidnight(From);
    [JsonIgnore] public DateTimeOffset End => AtMidnight(Through.AddDays(1));

    public static DateOnly Today(TimeProvider? timeProvider = null) =>
        DateInMoscow((timeProvider ?? TimeProvider.System).GetUtcNow());

    public static DateOnly DateInMoscow(DateTimeOffset time) => DateOnly.FromDateTime(InMoscow(time).DateTime);

    public static DateTimeOffset InMoscow(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, Moscow);

    public override string ToString() => From == Through
        ? From.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)
        : FormattableString.Invariant($"{From:dd.MM.yyyy}–{Through:dd.MM.yyyy}");

    internal void Validate()
    {
        if (From > Through || From <= DateOnly.MinValue || Through >= DateOnly.MaxValue)
            throw new ArgumentException("Укажите действительные даты начала и конца периода.");
    }

    private static DateTimeOffset AtMidnight(DateOnly date)
    {
        DateTime midnight = date.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(midnight, Moscow.GetUtcOffset(midnight)).ToUniversalTime();
    }
}

public sealed record ManualReportRun(string RunId, string BenchmarkId, string Model, DateTimeOffset FinishedAt,
    string Status, int Calls, int Errors);

public interface IManualReportRunSource
{
    Task<IReadOnlyList<ManualReportRun>> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

public sealed record ManualReportSummary(ManualReportPeriod Period, IReadOnlyList<ManualReportRun> Runs,
    int Completed, int Failed, int Cancelled, int Interrupted, long Calls, long Errors);

public sealed record SavedManualReport(Guid Id, DateTimeOffset CreatedAt, ManualReportSummary Summary)
{
    [JsonIgnore] public string Url => Link(Id);

    public static string Link(Guid id) => $"/experiments/reports/on-demand/{id:N}";
}

public enum ManualReportStepStatus { Pending, Succeeded, Empty, Failed, Skipped }

public sealed record ManualReportStep(string Tool, string Title, ManualReportStepStatus Status, string Detail,
    IReadOnlyList<ChatToolCall> Proposals, JsonElement? Arguments = null, JsonElement? McpResult = null);

public sealed record ManualReportTurn(string Answer, ManualReportPeriod Period, IReadOnlyList<ManualReportStep> Steps,
    McpServerProbe Probe, IReadOnlyList<AgentModelCallTrace> ModelCalls, ManualReportSummary? Summary, SavedManualReport? Saved);

public sealed record ManualReportModelExchange(int Number, ChatRequest Request, ChatResult? Response, string? Error);

internal sealed record ManualReportSelection(ManualReportPeriod Period, IReadOnlyList<ManualReportRun> Runs);
