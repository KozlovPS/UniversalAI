using System.Diagnostics;
using System.Text.Json;
using UniversalAI.Benchmarks.Reporting;
using UniversalAI.Benchmarks.Runtime;

namespace UniversalAI.Web;

/// <summary>Starts an isolated instance of the ordinary reports service for the Day 18 measurement.</summary>
internal sealed record ReportBenchmarkHost(string Directory, DateTimeOffset ClockAnchorUtc,
    int CollectionIntervalMilliseconds, int PollIntervalMilliseconds)
{
    internal static ReportBenchmarkHost? Load(ref string[] args)
    {
        if (args.FirstOrDefault() != "--report-benchmark-host") return null;
        if (args.Length < 2 || !Path.IsPathFullyQualified(args[1]))
            throw new ArgumentException("Для измерения дня 18 требуется абсолютный путь к каталогу стенда.");

        string fixtureDirectory = Path.GetFullPath(args[1]);
        string json = File.ReadAllText(Path.Combine(fixtureDirectory, "report-benchmark.json"));
        var settings = JsonSerializer.Deserialize<TrialSettings>(json, FileRunStore.Json)
            ?? throw new ArgumentException("Отсутствуют параметры стенда дня 18.");
        if (settings.ClockAnchorUtc == default || settings.CollectionIntervalMilliseconds <= 0 ||
            settings.PollIntervalMilliseconds <= 0)
            throw new ArgumentException("Некорректные параметры времени стенда дня 18.");

        args = args[2..];
        Environment.SetEnvironmentVariable("UNIVERSALAI_DATA_DIR", Path.Combine(fixtureDirectory, "web-data"));
        return new(fixtureDirectory, settings.ClockAnchorUtc,
            settings.CollectionIntervalMilliseconds, settings.PollIntervalMilliseconds);
    }

    internal void Use(IServiceCollection services)
    {
        services.AddSingleton<TimeProvider>(new ElapsedClock(ClockAnchorUtc));
        services.AddSingleton(new ReportTiming(TimeSpan.FromMilliseconds(CollectionIntervalMilliseconds),
            TimeSpan.FromMilliseconds(PollIntervalMilliseconds)));
        services.AddSingleton<IReportRunSource>(new FixtureRunSource(Path.Combine(Directory, "source.json")));
    }

    private sealed record TrialSettings(DateTimeOffset ClockAnchorUtc,
        int CollectionIntervalMilliseconds, int PollIntervalMilliseconds);

    private sealed class ElapsedClock(DateTimeOffset anchor) : TimeProvider
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => anchor.ToUniversalTime() + Stopwatch.GetElapsedTime(_started);
    }

    private sealed class FixtureRunSource(string file) : IReportRunSource
    {
        public async Task<IReadOnlyList<ReportRun>> ReadAsync(DateTimeOffset from, DateTimeOffset to,
            CancellationToken cancellationToken)
        {
            string json = await SnapshotFile.ReadAllTextAsync(file, cancellationToken);
            return JsonSerializer.Deserialize<ReportRun[]>(json, FileRunStore.Json)
                ?? throw new InvalidDataException("Отсутствуют контрольные прогоны стенда.");
        }
    }
}
