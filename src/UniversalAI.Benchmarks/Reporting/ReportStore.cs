using System.Text.Json;
using UniversalAI.Benchmarks.Runtime;
using UniversalAI.Configuration;

namespace UniversalAI.Benchmarks.Reporting;

/// <summary>Commits observations and their collection cursor together.</summary>
public sealed class ReportStore(AppPaths paths)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _file = Path.Combine(paths.Root, "reports", "state.json");
    private ReportSnapshot? _snapshot;

    internal async Task<ReportSnapshot> ReadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await GetSnapshotAsync(ct); }
        finally { _gate.Release(); }
    }

    internal async Task ChangeAsync(Func<ReportSnapshot, ReportSnapshot> change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var current = await GetSnapshotAsync(ct);
            var next = change(current);
            if (ReferenceEquals(current, next)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            await SnapshotFile.WriteAllTextAsync(_file, JsonSerializer.Serialize(next, FileRunStore.Json), ct);
            _snapshot = next;
        }
        finally { _gate.Release(); }
    }

    public Task SaveCollectionAsync(ReportCollection value, CancellationToken ct = default) =>
        ChangeAsync(state =>
        {
            if (state.Collections.Any(collection => collection.Id == value.Id)) return state;
            return state with
            {
                Collections = [.. state.Collections, value],
                CollectionError = value.Error,
                LastSuccessfulCollectionAt = value.Error == null &&
                    (state.LastSuccessfulCollectionAt == null || value.To > state.LastSuccessfulCollectionAt)
                    ? value.To : state.LastSuccessfulCollectionAt
            };
        }, ct);

    public async Task<IReadOnlyList<ReportRun>> ReadRunsAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct = default)
    {
        if (to <= from) throw new ArgumentException("Конец периода должен быть позже начала.");
        var state = await ReadAsync(ct);
        return state.Collections.Reverse().Where(collection => collection.Error == null)
            .SelectMany(collection => collection.Runs)
            .DistinctBy(run => run.RunId, StringComparer.OrdinalIgnoreCase)
            .Where(run => run.FinishedAt >= from && run.FinishedAt < to)
            .OrderBy(run => run.FinishedAt).ThenBy(run => run.RunId, StringComparer.Ordinal)
            .ToArray();
    }

    internal Task SaveTraceAsync(ReportTrace trace, CancellationToken ct) =>
        ChangeAsync(state => state with { Traces = [.. state.Traces, trace] }, ct);

    private async Task<ReportSnapshot> GetSnapshotAsync(CancellationToken ct)
    {
        if (_snapshot != null) return _snapshot;
        if (!File.Exists(_file)) return _snapshot = new();
        var text = await SnapshotFile.ReadAllTextAsync(_file, ct);
        return _snapshot = JsonSerializer.Deserialize<ReportSnapshot>(text, FileRunStore.Json)
            ?? throw new InvalidDataException("Хранилище отчётов не содержит состояния.");
    }
}

internal sealed record ReportSnapshot
{
    public ReportSettings Settings { get; init; } = new();
    public DateTimeOffset? NextCollectionAt { get; init; }
    public DateOnly? NextReportDate { get; init; }
    public DateTimeOffset? LastSuccessfulCollectionAt { get; init; }
    public string? CollectionError { get; init; }
    public string? ReportError { get; init; }
    public IReadOnlyList<ReportCollection> Collections { get; init; } = [];
    public IReadOnlyList<DailyRunReport> Reports { get; init; } = [];
    public IReadOnlyList<ReportTrace> Traces { get; init; } = [];
}
