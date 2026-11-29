using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using UniversalAI.Services.Mcp;

namespace UniversalAI.Services.Reports;

public sealed class ManualReportsMcpServer(IManualReportRunSource source, ManualReportStore store,
    TimeProvider? timeProvider = null, Func<string, string?>? fault = null) : IMcpServer
{
    public const string Id = "reports";
    public const string GetRunsTool = "get_runs";
    public const string SummarizeTool = "summarize_runs";
    public const string SaveTool = "save_report";
    private static readonly string[] ToolNames = [GetRunsTool, SummarizeTool, SaveTool];

    public McpServerInfo ServerInfo { get; } = new(Id, "Отчёты");

    public Task<McpToolSession> OpenAsync(CancellationToken cancellationToken = default) =>
        LocalMcpSession.OpenAsync(ServerInfo, "UniversalAI.ManualReports", ToolNames,
            "Отчёты по завершённым экспериментам за заданный период.", () =>
            {
                var tools = new SessionTools(source, store, timeProvider ?? TimeProvider.System, fault);
                return new()
                {
                    LocalMcpSession.Tool(tools.GetRunsAsync, GetRunsTool, ManualReportStore.Json),
                    LocalMcpSession.Tool(tools.Summarize, SummarizeTool, ManualReportStore.Json),
                    LocalMcpSession.Tool(tools.SaveAsync, SaveTool, ManualReportStore.Json, readOnly: false)
                };
            }, cancellationToken);

    private sealed class SessionTools(IManualReportRunSource source, ManualReportStore store, TimeProvider timeProvider,
        Func<string, string?>? fault)
    {
        private ManualReportSelection? _selection;
        private ManualReportSummary? _summary;
        private bool _saved;

        [Description("Получить завершённые прогоны экспериментов по времени окончания. Даты определяют московские календарные сутки.")]
        public async Task<ManualReportSelection> GetRunsAsync(
            [Description("Начало периода включительно, в ISO 8601")] DateTimeOffset from,
            [Description("Конец периода исключительно, в ISO 8601")] DateTimeOffset to, CancellationToken ct)
        {
            if (_selection != null) throw new McpException("Выборка для этой цепочки уже получена.");
            var period = ManualReportData.MoscowPeriod(from, to);
            FailIfRequired(GetRunsTool);
            return _selection = await ManualReportData.ReadAsync(source, period, ct);
        }

        [Description("Рассчитать сводку по точной непустой выборке предыдущего вызова get_runs.")]
        public ManualReportSummary Summarize(
            [Description("Московский период и полный список прогонов, возвращённые get_runs")] ManualReportSelection selection)
        {
            if (_selection is not { Runs.Count: > 0 } || !SamePayload(selection, _selection) || _summary != null)
                throw new McpException("Для расчёта нужна непустая выборка предыдущего шага без изменений.");
            FailIfRequired(SummarizeTool);

            return _summary = ManualReportData.Summarize(_selection);
        }

        [Description("Сохранить рассчитанную сводку как отдельный JSON и вернуть её идентификатор.")]
        public async Task<SavedManualReport> SaveAsync(
            [Description("Полный результат предыдущего вызова summarize_runs")] ManualReportSummary summary, CancellationToken ct)
        {
            if (_summary is null || !SamePayload(summary, _summary) || _saved)
                throw new McpException("Для сохранения нужна сводка предыдущего шага без изменений.");
            FailIfRequired(SaveTool);

            var report = new SavedManualReport(Guid.NewGuid(), timeProvider.GetUtcNow(), _summary);
            try { await store.SaveAsync(report, ct); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                throw new McpException($"Не удалось сохранить файл сводки. {ex.Message}", ex);
            }
            _saved = true;
            return report;
        }

        private void FailIfRequired(string tool)
        {
            if (fault?.Invoke(tool) is { } reason) throw new McpException(reason);
        }

        private static bool SamePayload<T>(T actual, T expected) => JsonElement.DeepEquals(
            JsonSerializer.SerializeToElement(actual, ManualReportStore.Json),
            JsonSerializer.SerializeToElement(expected, ManualReportStore.Json));
    }

}
