using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using UniversalAI.Benchmarks.Runtime;
using UniversalAI.Configuration;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Reports;

namespace UniversalAI.Benchmarks.Reporting;

public static class OnDemandReportsRegistration
{
    public static IServiceCollection AddOnDemandReports(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IManualReportRunSource, RunSource>();
        services.TryAddSingleton(provider => new ManualReportStore(
            Path.Combine(provider.GetRequiredService<AppPaths>().Root, "reports", "on-demand")));
        services.TryAddSingleton<ManualReportsMcpServer>();
        services.AddSingleton<IMcpServer>(provider => provider.GetRequiredService<ManualReportsMcpServer>());
        services.TryAddSingleton<ManualReportWorkflow>();
        return services;
    }

    private sealed class RunSource(FileRunStore runs, RunMetricsReader metrics) : IManualReportRunSource
    {
        private readonly FileReportRunSource _source = new(runs, metrics);

        public async Task<IReadOnlyList<ManualReportRun>> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            (await _source.ReadAsync(from, to, ct)).Select(run => new ManualReportRun(run.RunId, run.BenchmarkId, run.Model,
                run.FinishedAt, run.Status.ToString(), run.Calls, run.Errors)).ToArray();
    }
}
