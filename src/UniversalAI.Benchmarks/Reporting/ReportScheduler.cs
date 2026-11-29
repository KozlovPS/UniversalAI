using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UniversalAI.Benchmarks.Runtime;

namespace UniversalAI.Benchmarks.Reporting;

public sealed class ReportScheduler(ReportStore store, ReportsMcp mcp, TimeProvider clock,
    ReportTiming timing, ILogger<ReportScheduler> logger) : BackgroundService
{
    private DateTimeOffset? _retryReportAfter;

    public async Task UpdateSettingsAsync(ReportSettings settings, CancellationToken ct = default)
    {
        if (settings.IntervalMinutes < 1)
            throw new ArgumentException("Интервал сбора должен быть не меньше одной минуты.");

        var now = clock.GetUtcNow();
        await store.ChangeAsync(state =>
        {
            if (state.Settings == settings) return state;
            DateTimeOffset? nextCollection = settings.CollectionEnabled ? state.NextCollectionAt : null;
            if (settings.CollectionEnabled && !state.Settings.CollectionEnabled)
                nextCollection = now;
            else if (settings.CollectionEnabled && settings.IntervalMinutes != state.Settings.IntervalMinutes)
                nextCollection = now + CollectionInterval(settings);

            var nextReportDate = settings.ReportEnabled
                ? state.NextReportDate ?? ReportPeriods.DateInMoscow(now).AddDays(-1)
                : (DateOnly?)null;
            if (nextReportDate is { } day)
            {
                var published = state.Reports.Select(report => report.Date).ToHashSet();
                while (published.Contains(day)) day = day.AddDays(1);
                nextReportDate = day;
            }
            return state with
            {
                Settings = settings,
                NextCollectionAt = nextCollection,
                NextReportDate = nextReportDate,
                ReportError = !settings.ReportEnabled || !state.Settings.ReportEnabled ||
                    settings.ReportTime != state.Settings.ReportTime ? null : state.ReportError
            };
        }, ct);
    }

    public async Task<ReportDashboard> GetViewAsync(CancellationToken ct = default)
    {
        var state = await store.ReadAsync(ct);
        var due = state.NextReportDate is { } day ? ReportPeriods.ReleaseTime(day, state.Settings.ReportTime) : (DateTimeOffset?)null;
        return new(state.Settings, state.NextCollectionAt, due, due <= clock.GetUtcNow() ? state.NextReportDate : null,
            state.LastSuccessfulCollectionAt, state.CollectionError, state.ReportError,
            state.Collections.Reverse().ToArray(), state.Reports.OrderByDescending(report => report.Date).ToArray(),
            state.Traces.Reverse().ToArray());
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(timing.PollInterval ?? TimeSpan.FromSeconds(1), clock);
        bool starting = true;
        do
        {
            try
            {
                await TickAsync(starting, stoppingToken);
                starting = false;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogError(error, "Ошибка фонового планировщика отчётов");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task TickAsync(bool starting, CancellationToken ct)
    {
        var state = await store.ReadAsync(ct);
        var now = clock.GetUtcNow();
        if (state.Settings.CollectionEnabled && (starting || state.NextCollectionAt is null || state.NextCollectionAt <= now))
        {
            await CollectAsync(state, now, ct);
        }

        await PublishDueAsync(ct);
    }

    private TimeSpan CollectionInterval(ReportSettings settings) =>
        timing.CollectionIntervalOverride ?? TimeSpan.FromMinutes(settings.IntervalMinutes);

    private async Task CollectAsync(ReportSnapshot snapshot, DateTimeOffset started, CancellationToken ct)
    {
        bool reserved = false;
        await store.ChangeAsync(current =>
        {
            if (!current.Settings.CollectionEnabled || current.NextCollectionAt != snapshot.NextCollectionAt)
                return current;
            reserved = true;
            return current with { NextCollectionAt = started + CollectionInterval(current.Settings) };
        }, ct);
        if (!reserved) return;

        var from = snapshot.LastSuccessfulCollectionAt ?? ReportPeriods.Midnight(ReportPeriods.DateInMoscow(started).AddDays(-1));
        if (from > started) from = started;
        var scheduledAt = snapshot.NextCollectionAt is { } planned && planned <= started ? planned : started;
        // Windows are half-open; the next successful attempt reuses this timestamp.
        var collection = new ReportCollection(Guid.NewGuid(), scheduledAt, started, started, from, started, []);
        ReportsMcpSession? session = null;
        string? errorText = null;
        try
        {
            session = await mcp.OpenAsync(ct);
            var runs = await session.GetRunsAsync(from, started, ct);
            collection = collection with { FinishedAt = clock.GetUtcNow(), Runs = runs };
            await session.SaveCollectionAsync(collection, ct);
            _retryReportAfter = null;
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            errorText = error.Message;
            await store.SaveCollectionAsync(collection with { FinishedAt = clock.GetUtcNow(), Error = errorText }, ct);
            logger.LogWarning(error, "Сбор данных для отчётов не выполнен");
        }
        finally
        {
            if (session != null) await session.DisposeAsync();
        }

        await store.SaveTraceAsync(new(Guid.NewGuid(), "collection", started, clock.GetUtcNow(), collection.Id, null,
            session?.ProtocolVersion, session?.Discovery, session?.Calls.ToArray() ?? [], errorText), ct);
    }

    private async Task PublishDueAsync(CancellationToken ct)
    {
        while (true)
        {
            var state = await store.ReadAsync(ct);
            if (!state.Settings.ReportEnabled || state.NextReportDate is not { } date) return;
            var now = clock.GetUtcNow();
            var due = ReportPeriods.ReleaseTime(date, state.Settings.ReportTime);
            if (due > now || _retryReportAfter > now) return;
            var from = ReportPeriods.Midnight(date);
            var to = ReportPeriods.Midnight(date.AddDays(1));
            if (state.CollectionError != null || state.LastSuccessfulCollectionAt is not { } until || until < to)
                return;

            if (!await PublishAsync(date, due, from, to, now, state.Settings, ct)) return;
        }
    }

    private async Task<bool> PublishAsync(DateOnly date, DateTimeOffset due, DateTimeOffset from,
        DateTimeOffset to, DateTimeOffset started, ReportSettings settings, CancellationToken ct)
    {
        ReportsMcpSession? session = null;
        DailyRunReport? report = null;
        string? errorText = null;
        try
        {
            session = await mcp.OpenAsync(ct);
            var accumulated = await session.ReadRunsAsync(from, to, ct);
            var runs = accumulated.Where(run => run.FinishedAt >= from && run.FinishedAt < to)
                .DistinctBy(run => run.RunId, StringComparer.OrdinalIgnoreCase).ToArray();
            report = new(date, from, to, due, clock.GetUtcNow(),
                runs.Count(run => run.Status == RunStatus.Completed),
                runs.Count(run => run.Status == RunStatus.Failed),
                runs.Count(run => run.Status == RunStatus.Cancelled),
                runs.Count(run => run.Status == RunStatus.Interrupted),
                runs.Sum(run => (long)run.Calls), runs.Sum(run => (long)run.Errors), runs);
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            errorText = error.Message;
            _retryReportAfter = clock.GetUtcNow() + CollectionInterval(settings);
            logger.LogWarning(error, "Не удалось выпустить отчёт за {Date}", date);
        }
        finally
        {
            if (session != null) await session.DisposeAsync();
        }

        var trace = new ReportTrace(Guid.NewGuid(), "report", started, clock.GetUtcNow(), null, date,
            session?.ProtocolVersion, session?.Discovery, session?.Calls.ToArray() ?? [], errorText);
        await store.ChangeAsync(state =>
        {
            var next = state with { Traces = [.. state.Traces, trace] };
            if (!state.Settings.ReportEnabled || state.NextReportDate != date || state.Settings.ReportTime != settings.ReportTime)
                return next;
            if (report == null) return next with { ReportError = errorText };
            return next with
            {
                Reports = state.Reports.Any(item => item.Date == date) ? state.Reports : [.. state.Reports, report],
                NextReportDate = date.AddDays(1),
                ReportError = null
            };
        }, ct);
        return report != null;
    }
}
