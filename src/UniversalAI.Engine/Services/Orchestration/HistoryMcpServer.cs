using System.ComponentModel;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Reports;

namespace UniversalAI.Services.Orchestration;

public sealed class HistoryMcpServer(IManualReportRunSource source) : IMcpServer
{
    public const string Id = "history";
    public const string GetRunsTool = "get_runs";
    public const string StatusTool = "get_status";

    public McpServerInfo ServerInfo { get; } = new(Id, "История");

    public Task<McpToolSession> OpenAsync(CancellationToken cancellationToken = default) =>
        LocalMcpSession.OpenAsync(ServerInfo, "UniversalAI.History", [GetRunsTool, StatusTool],
            "Завершённые прогоны и метрики экспериментов.", () => new()
            {
                LocalMcpSession.Tool(GetRunsAsync, GetRunsTool, ManualReportStore.Json),
                LocalMcpSession.Tool(GetStatus, StatusTool, ManualReportStore.Json)
            }, cancellationToken);

    [Description("Получить завершённые прогоны экспериментов и их метрики за московские календарные сутки.")]
    private Task<ManualReportSelection> GetRunsAsync(
        [Description("Начало периода включительно, ISO 8601")] DateTimeOffset from,
        [Description("Конец периода исключительно, ISO 8601")] DateTimeOffset to, CancellationToken ct) =>
        ManualReportData.ReadAsync(source, ManualReportData.MoscowPeriod(from, to), ct);

    [Description("Проверить состояние MCP-сервера История.")]
    private static ServiceStatus GetStatus() => new(Id, "ready", "Источник прогонов и метрик");

    private sealed record ServiceStatus(string ServerId, string Status, string Component);
}
