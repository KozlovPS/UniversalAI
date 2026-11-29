using System.ComponentModel;
using ModelContextProtocol;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Reports;

namespace UniversalAI.Services.Orchestration;

public sealed class SummaryMcpServer : IMcpServer
{
    public const string Id = "summary";
    public const string SummarizeTool = "summarize_runs";
    public const string StatusTool = "get_status";

    public McpServerInfo ServerInfo { get; } = new(Id, "Отчёты");

    public Task<McpToolSession> OpenAsync(CancellationToken cancellationToken = default) =>
        LocalMcpSession.OpenAsync(ServerInfo, "UniversalAI.Summary", [SummarizeTool, StatusTool],
            "Расчёт сводок по фактической выборке завершённых прогонов.", () => new()
            {
                LocalMcpSession.Tool(Summarize, SummarizeTool, ManualReportStore.Json),
                LocalMcpSession.Tool(GetStatus, StatusTool, ManualReportStore.Json)
            }, cancellationToken);

    [Description("Рассчитать итог по непустой выборке, полученной от сервера История. Повторы идентификатора учитываются один раз.")]
    private static ManualReportSummary Summarize(
        [Description("Границы и полный список из ответа get_runs")] ManualReportSelection selection) =>
        selection is { Period: not null, Runs.Count: > 0 } ? ManualReportData.Summarize(selection)
            : throw new McpException("Для расчёта нужна непустая выборка с календарным периодом.");

    [Description("Проверить состояние MCP-сервера Отчёты.")]
    private static ServiceStatus GetStatus() => new(Id, "ready", "Расчёт сводок по прогонам");

    private sealed record ServiceStatus(string ServerId, string Status, string Component);
}
