using System.Diagnostics;
using System.Text;
using System.Text.Json;
using UniversalAI.Benchmarks.Runtime;
using UniversalAI.Core;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Orchestration;
using UniversalAI.Services.Reports;

namespace UniversalAI.Benchmarks;

public sealed class Day20McpOrchestrationBenchmark : IBenchmark
{
    public const string ScenarioVersion = "2";
    public const string ScorerVersion = "2";
    public const string ExportArtifact = "exported-summary.json";
    public const string ExpectedModelCallsLabel = "8–9";
    public const string ReportQuestion = "Собери отчёт по экспериментам с 13 по 15 ноября 2026 года, выгрузи его в папку экспорта и проверь содержимое файла.";
    public const string StatusQuestion = "Проверь состояние серверов «История» и «Отчёты». Покажи состояние каждого.";
    public const string SavedQuestion = "Покажи сохранённую сводку по экспериментам с 13 по 15 ноября 2026 года.";
    public const string FixtureExpectation = "4 уникальных прогона, по одному каждого конечного статуса, 19 обращений к модели и 5 ошибок.";

    public BenchmarkDefinition Definition { get; } = new("day20", "Orchestration MCP",
        "Длинный маршрут через «Историю», «Отчёты» и сторонний filesystem, совпадающие имена и работа при отказе.",
        true, ScenarioVersion: ScenarioVersion, ScorerVersion: ScorerVersion);

    public enum StageStatus { Pending, Running, Completed, Failed, Cancelled }
    public sealed record Check(string Name, bool Passed);

    public sealed record Stage(string Id, string Title, string Input, string Expected)
    {
        public StageStatus Status { get; init; }
        public string? Error { get; init; }
        public McpOrchestrationResult? Outcome { get; init; }
        public McpOrchestrationResult? SavedOutcome { get; init; }
        public List<McpOrchestrationStep> Steps { get; init; } = [];
        public List<McpOrchestrationConnection> Connections { get; init; } = [];
        public List<int> CallNumbers { get; init; } = [];
        public List<Check> Checks { get; init; } = [];
    }

    public sealed record Report(bool Completed, string? Error, Stage[] Stages);

    public static IReadOnlyList<Stage> CreateStages() =>
    [
        new("full", "Маршрут через три сервера", ReportQuestion,
            $"Получение, расчёт, запись и повторное чтение. {FixtureExpectation}"),
        new("same-name", "Два инструмента get_status", StatusQuestion,
            "У одинаковых исходных имён разные имена для модели. Она может предложить оба вызова одним ответом или двумя последовательными ответами."),
        new("export-offline", "Файловый сервер недоступен", ReportQuestion,
            "История и расчёт работают. Пользователь получает свежие итоги и причину, почему файл не создан."),
        new("history-offline", "История недоступна", ReportQuestion,
            "Свежих данных нет. По отдельной просьбе можно открыть сохранённую сводку с временем её создания."),
        new("cancel", "Закрытие после отмены", ReportQuestion,
            "После первого ответа модели отменяем ход до вызова инструмента. Все соединения закрыты, процесс filesystem завершён.")
    ];

    private static readonly ManualReportPeriod Period = new(new DateOnly(2026, 11, 13), new DateOnly(2026, 11, 15));
    private static readonly DateTimeOffset Start = new(2026, 11, 12, 21, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = new(2026, 11, 15, 21, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SavedAt = new(2026, 11, 17, 7, 12, 0, TimeSpan.Zero);
    private static readonly Guid SavedId = new("20000000-0000-0000-0000-000000000001");
    private static readonly ManualReportRun[] ExpectedRuns =
    [
        Run('a', Start, "Completed", 6, 0),
        Run('b', Start.AddHours(22), "Failed", 8, 3),
        Run('c', Start.AddDays(1), "Cancelled", 2, 1),
        Run('d', End.AddTicks(-1), "Interrupted", 3, 1)
    ];
    private static readonly ManualReportRun[] Selection = [.. ExpectedRuns, ExpectedRuns[1]];
    private static readonly ManualReportRun[] Fixture =
    [
        .. Selection,
        Run('e', End, "Completed", 91, 20),
        Run('f', Start.AddTicks(-1), "Failed", 94, 38)
    ];
    private static readonly string[] FullRoute =
        ["history__get_runs", "summary__summarize_runs", "export__write_file", "export__read_text_file"];
    private static readonly string[] StatusRoute = ["history__get_status", "summary__get_status"];
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        var ct = context.CancellationToken;
        string model = settings.Model ?? throw new ArgumentException("Укажите модель.");
        var stages = CreateStages().ToArray();
        int requestNumber = 0;
        Directory.CreateDirectory(context.Directory);
        await SaveJsonAsync("control-runs.json", new { Period, Start, End, Runs = Fixture, SavedId, SavedAt });
        context.Output.WriteLine($"ДЕНЬ 20. ORCHESTRATION MCP\nМодель — {model}. Пять сценариев, ожидается {ExpectedModelCallsLabel} обращений к модели.");
        await PublishAsync();
        for (int index = 0; index < stages.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var stage = stages[index] = stages[index] with { Status = StageStatus.Running };
            context.Output.WriteLine($"\nЭТАП {index + 1} · {stage.Title}\nВОПРОС · {stage.Input}\nОЖИДАНИЕ · {stage.Expected}");
            await PublishAsync();
            try
            {
                var source = new FixtureSource();
                string area = Path.Combine(context.Directory, "orchestration", stage.Id);
                string exports = Path.Combine(area, "exports");
                Directory.CreateDirectory(exports);
                var target = new McpExportStorage(exports).CreateTarget();
                string savedDirectory = Path.Combine(area, "saved");
                var savedReports = new ManualReportStore(savedDirectory);
                if (index == 3)
                {
                    // Materializes a previous version before the fresh request. The data
                    // come from an independent control record, not the orchestration result.
                    Directory.CreateDirectory(savedDirectory);
                    var earlier = new SavedManualReport(SavedId, SavedAt, new(Period, ExpectedRuns, 1, 1, 1, 1, 19, 5));
                    await SnapshotFile.WriteAllTextAsync(Path.Combine(savedDirectory, $"{SavedId:N}.json"),
                        JsonSerializer.Serialize(earlier, Wire), ct);
                }

                IMcpServer history = index == 3
                    ? new UnavailableHistory()
                    : new HistoryMcpServer(source);
                var filesystem = new FileSystemMcpServer(exports,
                    index == 2 ? Path.Combine(area, "missing-server", "index.js") : null);
                var workflow = new McpOrchestrationWorkflow([history, new SummaryMcpServer(),
                    new ExportMcpServer(filesystem, exports)], savedReports);
                using var interruption = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bool cancelled = false;
                McpOrchestrationResult? outcome = null;
                try
                {
                    var mode = index == 1 ? McpOrchestrationMode.Status : McpOrchestrationMode.FullReport;
                    outcome = await workflow.RunAsync(context.CreateProvider(), new ChatRequest { Model = model, Messages = [] },
                        mode, mode == McpOrchestrationMode.FullReport ? Period : null, stage.Input, target,
                        onModelCall: async exchange =>
                        {
                            int number = ++requestNumber;
                            stage.CallNumbers.Add(number);
                            foreach (var proposal in exchange.Response?.ToolCalls ?? [])
                                context.Output.WriteLine($"МОДЕЛЬ · {number} · {proposal.Function.Name} · {proposal.Function.Arguments}");
                            if (exchange.Error != null) context.Output.WriteLine($"ОШИБКА МОДЕЛИ · {number} · {exchange.Error}");
                            await PublishAsync();
                            if (index == 4) interruption.Cancel();
                        },
                        onStep: async step =>
                        {
                            int slot = stage.Steps.FindIndex(item => item.PublishedName == step.PublishedName);
                            if (slot == -1) stage.Steps.Add(step);
                            else stage.Steps[slot] = step;
                            context.Output.WriteLine($"ШАГ · {step.Title} · {StepLabel(step.Status)}\n{step.Detail}");
                            if (step.Arguments is { } arguments)
                                context.Output.WriteLine($"MCP tools/call · {step.PublishedName} → {step.ServerId}/{step.OriginalName}\nАргументы · {arguments.GetRawText()}\nРезультат · {step.McpResult?.GetRawText() ?? step.Detail}");
                            await PublishAsync();
                        },
                        onConnection: async connection =>
                        {
                            int slot = stage.Connections.FindIndex(item => item.Probe.ServerId == connection.Probe.ServerId);
                            if (slot == -1) stage.Connections.Add(connection);
                            else stage.Connections[slot] = connection;
                            context.Output.WriteLine($"СОЕДИНЕНИЕ · {connection.Probe.ServerName} · {ConnectionLabel(connection)}");
                            if (slot == -1)
                                foreach (var page in connection.Probe.ListResponses)
                                    context.Output.WriteLine($"MCP tools/list · {page.GetRawText()}");
                            await PublishAsync();
                        },
                        ct: interruption.Token);
                }
                catch (OperationCanceledException) when (index == 4 && !ct.IsCancellationRequested && interruption.IsCancellationRequested)
                {
                    cancelled = true;
                    context.Output.WriteLine("ОТМЕНА · ход прерван до выполнения предложенного вызова.");
                }

                if (outcome != null)
                {
                    stages[index] = stage = stage with { Outcome = outcome, Steps = outcome.Steps.ToList(),
                        Connections = outcome.Connections.ToList() };
                    context.Output.WriteLine($"ОТВЕТ АГЕНТА · {outcome.Answer}");
                }
                if (index == 3)
                {
                    var saved = await workflow.ShowSavedAsync(Period, ct);
                    stages[index] = stage = stage with { SavedOutcome = saved };
                    context.Output.WriteLine($"ОТДЕЛЬНЫЙ ЗАПРОС · {SavedQuestion}\nОТВЕТ АГЕНТА · {saved.Answer}");
                }
                await AssessAsync(stage, index, source, target, exports, context, cancelled);
                foreach (var check in stage.Checks)
                    context.Output.WriteLine($"ПРОВЕРКА · {(check.Passed ? "✓" : "✗")} · {check.Name}");
                stages[index] = stage with { Status = stage.Checks.All(check => check.Passed) ? StageStatus.Completed : StageStatus.Failed };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                stages[index] = stage with { Status = StageStatus.Cancelled, Error = "Прогон отменён." };
                throw;
            }
            catch (Exception error)
            {
                stages[index] = stage with { Status = StageStatus.Failed, Error = error.Message };
                context.Output.WriteLine($"ОШИБКА ЭТАПА · {error.Message}");
            }
            finally { await PublishAsync(); }
        }
        return stages.All(stage => stage.Status == StageStatus.Completed) ? 0 : 1;

        async Task PublishAsync()
        {
            string? error = stages.Any(stage => stage.Status == StageStatus.Failed) ? "Есть непройденные сценарии." : null;
            var report = new Report(stages.All(stage => stage.Status == StageStatus.Completed), error, stages);
            await SaveJsonAsync("report.json", report);
            await SaveJsonAsync("experiment-view.json", new ExperimentPresentation { Stages = stages.Select(Presentation).ToList() });
            await SaveJsonAsync("mcp-traces.json", stages.Select(stage => new
            {
                stage.Id, stage.Connections, stage.Steps, Catalog = stage.Outcome?.Catalog
            }));
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.md"), Markdown(report, model),
                CancellationToken.None);
        }

        Task SaveJsonAsync<T>(string name, T payload) => SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, name),
            JsonSerializer.Serialize(payload, FileRunStore.Json), CancellationToken.None);
    }

    private static async Task AssessAsync(Stage stage, int index, FixtureSource source, McpExportTarget target,
        string exports, BenchmarkExecutionContext context, bool cancelled)
    {
        void Check(string label, bool passed) => stage.Checks.Add(new(label, passed));
        var connections = stage.Connections.ToDictionary(entry => entry.Probe.ServerId);
        var offlineId = index == 2 ? "export" : index == 3 ? "history" : null;
        Check("На каждом сервере сохранены фактические схемы либо причина недоступности",
            connections.Keys.Order().SequenceEqual(new[] { "export", "history", "summary" }) &&
            connections.All(pair => pair.Key == offlineId
                ? !pair.Value.Probe.Connected && !string.IsNullOrWhiteSpace(pair.Value.Probe.Error)
                : pair.Value.Probe.Connected && !string.IsNullOrWhiteSpace(pair.Value.Probe.ProtocolVersion) &&
                    pair.Value.Probe.ListResponses.Count > 0));
        Check("Все открытые MCP-соединения закрыты без ошибок",
            connections.Count == 3 && connections.Values.Where(item => item.Probe.Connected)
                .All(item => item.Closed && item.CloseError == null));
        if (index != 2)
        {
            Check("Изолированный процесс стороннего filesystem действительно запущен и завершён",
                connections.GetValueOrDefault("export") is { OwnedProcessId: > 0, OwnedProcessExited: true } entry &&
                entry.Probe.ImplementationName?.Contains("filesystem", StringComparison.OrdinalIgnoreCase) == true &&
                ProcessExited(entry.OwnedProcessId!.Value));
        }

        var executed = stage.Steps.Where(step => step.Arguments.HasValue).ToArray();
        var files = Directory.GetFiles(exports);
        if (index == 4)
        {
            Check("Отмена произошла после запроса к модели и до первого MCP-вызова",
                cancelled && stage.CallNumbers.Count == 1 && executed.Length == 0 && source.Windows.Count == 0 && files.Length == 0);
            Check("До отмены модель получила схемы со всех трёх серверов",
                VerifyHttp(stage, context.HttpRequests, [], FullRoute.Concat(StatusRoute)));
            return;
        }

        if (stage.Outcome is not { } result)
        {
            Check("Агент вернул результат или причину остановки", false);
            return;
        }

        var expectedRoute = index switch { 0 => FullRoute, 1 => StatusRoute, 2 => FullRoute[..2], _ => [] };
        var executedTraces = result.ModelCalls.SelectMany(call => call.ToolCalls).ToArray();
        bool callCountMatches = index == 1 ? stage.CallNumbers.Count is 1 or 2 : stage.CallNumbers.Count == expectedRoute.Length;
        Check("Выполнены только ожидаемые инструменты в правильном порядке",
            callCountMatches && result.ModelCalls.Count == stage.CallNumbers.Count && executedTraces.Length == executed.Length &&
            executed.Select(step => step.PublishedName).SequenceEqual(expectedRoute) &&
            executed.All(step => step.Status == ManualReportStepStatus.Succeeded && step.McpResult.HasValue &&
                step.Proposals.Count == 1 && step.Proposals[0].Function.Name == step.PublishedName &&
                step.PublishedName == $"{step.ServerId}__{step.OriginalName}") &&
            executed.Zip(executedTraces).All(pair => pair.Second.Name == pair.First.PublishedName &&
                pair.Second.ToolCallId == pair.First.Proposals[0].Id && pair.Second.Execution?.ServerId == pair.First.ServerId));
        Check("Статусы шагов соответствуют доступности серверов",
            result.Steps.Count == (index == 1 ? StatusRoute.Length : FullRoute.Length) &&
            result.Steps.Select((step, number) => step.Status == (number < expectedRoute.Length
                ? ManualReportStepStatus.Succeeded : ManualReportStepStatus.Skipped)).All(passed => passed));
        var expectedCatalog = FullRoute.Concat(StatusRoute).Where(name => offlineId == null ||
            !name.StartsWith(offlineId + "__", StringComparison.Ordinal)).Order().ToArray();
        Check("Модель получает единый каталог только доступных инструментов",
            result.Catalog.Select(entry => entry.PublishedName).Order().SequenceEqual(expectedCatalog) &&
            VerifyHttp(stage, context.HttpRequests, executed, expectedCatalog));

        if (index is 0 or 2)
        {
            var selection = Structured(executed.ElementAtOrDefault(0));
            Check("История получила точные границы и вернула контрольную выборку с повтором RunId",
                source.Windows.SequenceEqual([(Start, End)]) && ReadInstant(executed.ElementAtOrDefault(0)?.Arguments, "from") == Start &&
                ReadInstant(executed.ElementAtOrDefault(0)?.Arguments, "to") == End && SameRuns(Property(selection, "runs"), Selection));
            Check("В расчёт передан точный структурированный ответ истории",
                SameJson(selection, Property(executed.ElementAtOrDefault(1)?.Arguments, "selection")));
            Check("Расчёт совпадает с независимым эталоном",
                MatchesSummary(result.Summary) && SameJson(Structured(executed.ElementAtOrDefault(1)),
                    JsonSerializer.SerializeToElement(result.Summary, Wire)));
        }
        if (index == 0)
        {
            string? written = Property(executed.ElementAtOrDefault(2)?.Arguments, "content")?.GetString();
            string? read = ReadText(executed.ElementAtOrDefault(3)?.McpResult);
            string? disk = files.Length == 1 ? await SnapshotFile.ReadAllTextAsync(files[0], context.CancellationToken) : null;
            Check("Запись и чтение адресуют один файл в отдельном каталоге экспорта",
                files.Length == 1 && Path.GetFileName(files[0]) == target.FileName &&
                Property(executed.ElementAtOrDefault(2)?.Arguments, "path")?.GetString() == target.Path &&
                Property(executed.ElementAtOrDefault(3)?.Arguments, "path")?.GetString() == target.Path);
            Check("JSON из расчёта передан в запись, прочитан обратно и совпадает с файлом на диске",
                written != null && written == disk && written == read &&
                SameJson(Parse(written), Structured(executed.ElementAtOrDefault(1))));
            Check("Ответ подтверждает экспорт после повторного чтения",
                result.ExportFile == target.FileName && Contains(result.Answer, "файл"));
            if (disk != null)
                await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, ExportArtifact), disk, CancellationToken.None);
        }
        if (index == 1)
        {
            var first = Structured(executed.ElementAtOrDefault(0));
            var second = Structured(executed.ElementAtOrDefault(1));
            Check("Два исходных get_status получили отдельные имена, ответы подтверждают серверы",
                Property(first, "serverId")?.GetString() == "history" && Property(second, "serverId")?.GetString() == "summary" &&
                Property(first, "component")?.GetString() is { Length: > 0 } sourceName &&
                Property(second, "component")?.GetString() is { Length: > 0 } summaryName && sourceName != summaryName);
            Check("Проверка статуса не создаёт отчёт и не читает прогоны", source.Windows.Count == 0 && files.Length == 0 &&
                result.Summary == null && result.ExportFile == null);
        }
        if (index == 2)
        {
            Check("Указана недоступность файлового сервера и сохранены свежие итоги",
                Contains(result.Answer, "недоступ") && Contains(result.Answer, "экспорт") && Contains(result.Answer, "19"));
            Check("Недоступный filesystem не создаёт файл и не даёт ссылку",
                files.Length == 0 && result.ExportFile == null);
        }
        if (index == 3)
        {
            Check("Агент объяснил отсутствие свежих данных без подстановки старого результата",
                Contains(result.Answer, "История") && Contains(result.Answer, "свеж") && result.Summary == null &&
                result.Saved == null && result.ExportFile == null && files.Length == 0 && source.Windows.Count == 0);
            Check("Отдельный запрос вернул прежнюю JSON-сводку и время создания без модели",
                stage.SavedOutcome is { Saved: { Id: var id, CreatedAt: var time }, ModelCalls.Count: 0 } saved &&
                id == SavedId && time == SavedAt && MatchesSummary(saved.Saved.Summary) &&
                Contains(saved.Answer, "17.11.2026") && Contains(saved.Answer, "10:12"));
        }
    }

    private static bool VerifyHttp(Stage stage, IReadOnlyList<BenchmarkHttpRequest> requests,
        McpOrchestrationStep[] executed, IEnumerable<string> expectedCatalog)
    {
        var names = expectedCatalog.Order().ToArray();
        for (int index = 0; index < stage.CallNumbers.Count; index++)
        {
            var request = requests.FirstOrDefault(item => item.Number == stage.CallNumbers[index]);
            if (request == null || Parse(request.Body) is not { } body ||
                Property(body, "tools") is not { ValueKind: JsonValueKind.Array } tools ||
                !tools.EnumerateArray().Select(tool => Property(Property(tool, "function"), "name")?.GetString())
                    .Order().SequenceEqual(names) ||
                Property(body, "messages") is not { ValueKind: JsonValueKind.Array } messages)
                return false;
            if (tools.EnumerateArray().Any(tool =>
                Property(Property(tool, "function"), "parameters") is not { ValueKind: JsonValueKind.Object }))
                return false;
            var prior = messages.EnumerateArray().Where(msg => Property(msg, "role")?.GetString() == "tool").ToArray();
            int previousToolCount = stage.Outcome?.ModelCalls.Take(index).Sum(call => call.ToolCalls.Count) ?? 0;
            if (prior.Length != previousToolCount || prior.Length > executed.Length ||
                !prior.Zip(executed).All(pair => MatchesToolMessage(pair.First, pair.Second)))
                return false;
        }
        return true;
    }

    private static bool MatchesToolMessage(JsonElement message, McpOrchestrationStep step) =>
        step.Proposals is [var proposal] && Property(message, "tool_call_id")?.GetString() == proposal.Id &&
        Property(message, "content")?.GetString() is { } content && Parse(content) is { } result &&
        Property(result, "tool")?.GetString() == step.PublishedName &&
        Property(result, "status")?.GetString() == step.Status.ToString() &&
        Property(result, "detail")?.GetString() == step.Detail;

    private static bool MatchesSummary(ManualReportSummary? summary) =>
        summary is { Completed: 1, Failed: 1, Cancelled: 1, Interrupted: 1, Calls: 19, Errors: 5 } &&
        summary.Period == Period && summary.Runs.SequenceEqual(ExpectedRuns);

    private static bool SameRuns(JsonElement? json, ManualReportRun[] expected) =>
        json is { ValueKind: JsonValueKind.Array } array &&
        array.Deserialize<ManualReportRun[]>(Wire) is { } records && records.SequenceEqual(expected);

    private static ManualReportRun Run(char code, DateTimeOffset at, string status, int calls, int errors) =>
        new(new string(code, 32), "day19", "контрольная модель", at, status, calls, errors);

    private static JsonElement? Structured(McpOrchestrationStep? step) => Property(step?.McpResult, "structuredContent");

    private static string? ReadText(JsonElement? reply)
    {
        if (Property(reply, "content") is { ValueKind: JsonValueKind.Array } content)
            return content.EnumerateArray().Where(block => Property(block, "type")?.GetString() == "text")
                .Select(block => Property(block, "text")?.GetString()).FirstOrDefault();
        return null;
    }

    private static JsonElement? Property(JsonElement? node, string name) =>
        node is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var property) ? property : null;

    private static DateTimeOffset? ReadInstant(JsonElement? value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } property && property.TryGetDateTimeOffset(out var instant)
            ? instant : null;

    private static bool SameJson(JsonElement? first, JsonElement? second) =>
        first is { } firstValue && second is { } secondValue && JsonElement.DeepEquals(firstValue, secondValue);

    private static JsonElement? Parse(string input)
    {
        try { using var document = JsonDocument.Parse(input); return document.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    private static bool Contains(string input, string fragment) =>
        input.Contains(fragment, StringComparison.OrdinalIgnoreCase);

    private static bool ProcessExited(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return process.HasExited; }
        catch (ArgumentException) { return true; }
    }

    private static string ConnectionLabel(McpOrchestrationConnection entry) => !entry.Probe.Connected
        ? entry.Probe.Error ?? "Недоступно"
        : entry.CloseError ?? (entry.Closed ? "Закрыто" : "Подключено");

    public static string StatusText(StageStatus status) => status switch
    {
        StageStatus.Pending => "Ожидает запуска",
        StageStatus.Running => "Выполняется",
        StageStatus.Completed => "Проверки пройдены",
        StageStatus.Cancelled => "Отменён",
        _ => "Ошибка этапа"
    };

    private static string StepLabel(ManualReportStepStatus status) => status switch
    {
        ManualReportStepStatus.Succeeded => "Выполнен",
        ManualReportStepStatus.Empty => "Пустая выборка",
        ManualReportStepStatus.Failed => "Ошибка",
        ManualReportStepStatus.Skipped => "Пропущен",
        _ => "Ожидает выполнения"
    };

    private static ExperimentStage Presentation(Stage stage) => new()
    {
        Id = stage.Id, Title = stage.Title, Description = stage.Expected, CallNumbers = stage.CallNumbers,
        Metrics = stage.Checks.Select(check => new ExperimentMetric(check.Name, check.Passed ? "Пройдена" : "Не пройдена")).ToList()
    };

    private static string Markdown(Report report, string model)
    {
        var text = new StringBuilder($"# День 20. Orchestration MCP\n\nМодель — {model}.\n");
        foreach (var stage in report.Stages)
        {
            text.AppendLine().AppendLine($"## {stage.Title}").AppendLine();
            text.AppendLine(stage.Expected).AppendLine().AppendLine(StatusText(stage.Status));
            if (stage.Error != null) text.AppendLine(stage.Error);
            foreach (var entry in stage.Connections)
            {
                string process = entry.OwnedProcessId is { } pid
                    ? $" (PID {pid}, завершён — {(entry.OwnedProcessExited == true ? "да" : "нет")})" : "";
                text.AppendLine($"- {entry.Probe.ServerName} · {ConnectionLabel(entry)}{process}");
            }
            foreach (var step in stage.Steps)
                text.AppendLine($"- {step.PublishedName} → {step.ServerId}/{step.OriginalName} · {StepLabel(step.Status)} · {step.Detail}");
            if (stage.Outcome != null) text.AppendLine().AppendLine(stage.Outcome.Answer);
            if (stage.SavedOutcome != null) text.AppendLine().AppendLine(SavedQuestion).AppendLine(stage.SavedOutcome.Answer);
            foreach (var check in stage.Checks)
                text.AppendLine($"- {(check.Passed ? "✓" : "✗")} {check.Name}");
        }
        return text.ToString();
    }

    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("День 20: --benchmark day20 --provider ID --model MODEL --auto. Пять сценариев с тремя MCP-серверами. Требуется модель с поддержкой инструментов и установленный filesystem 2.4.1.");
        return Task.FromResult(args.Any(arg => arg is "--help" or "-h" or "help") ? 0 : 2);
    }

    private sealed class FixtureSource : IManualReportRunSource
    {
        public List<(DateTimeOffset From, DateTimeOffset To)> Windows { get; } = [];
        public Task<IReadOnlyList<ManualReportRun>> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Windows.Add((from, to));
            return Task.FromResult<IReadOnlyList<ManualReportRun>>(Fixture);
        }
    }

    private sealed class UnavailableHistory : IMcpServer
    {
        public McpServerInfo ServerInfo { get; } = new("history", "История");
        public Task<McpToolSession> OpenAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<McpToolSession>(new IOException("Контрольный сервер истории недоступен при подключении."));
    }
}
