using Microsoft.Extensions.DependencyInjection;
using UniversalAI.Configuration;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Reports;

namespace UniversalAI.Services.Orchestration;

public sealed class McpOrchestrationServers(HistoryMcpServer history, SummaryMcpServer summary, ExportMcpServer export)
{
    public IReadOnlyList<IMcpServer> All { get; } = [history, summary, export];
}

public static class McpOrchestrationRegistration
{
    public static IServiceCollection AddMcpOrchestrationServers(this IServiceCollection services)
    {
        static string ExportRoot(IServiceProvider provider) =>
            Path.Combine(provider.GetRequiredService<AppPaths>().Root, "reports", "exports");

        return services.AddSingleton<HistoryMcpServer>()
            .AddSingleton<SummaryMcpServer>()
            .AddSingleton(provider => new ExportMcpServer(provider.GetRequiredService<FileSystemMcpServer>(), ExportRoot(provider)))
            .AddSingleton(provider => new McpExportStorage(ExportRoot(provider)))
            .AddSingleton<McpOrchestrationServers>()
            .AddSingleton(provider => new McpOrchestrationWorkflow(provider.GetRequiredService<McpOrchestrationServers>().All,
                provider.GetRequiredService<ManualReportStore>()));
    }
}
