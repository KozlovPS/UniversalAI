using System.Text;
using System.Text.Json;
using UniversalAI.Benchmarks.Runtime;
using UniversalAI.Core;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Reports;

namespace UniversalAI.Benchmarks;

public sealed class Day19McpCompositionBenchmark : IBenchmark
{
    public const string ScenarioVersion = "1";
    public const string ScorerVersion = "1";
    public const string SavedArtifact = "saved-summary.json";
    public const string Question = "Собери и сохрани сводку по экспериментам с 10 по 12 ноября 2026 года.";
    public const string FixtureExpectation = "Четыре уникальных прогона, по одному каждого статуса. 16 обращений к модели, 4 ошибки. Повтор RunId учитывается один раз.";
    public const string BoundaryExpectation = "10.11.2026 00:00 включительно → 13.11.2026 00:00 исключительно, по Москве.";

    public BenchmarkDefinition Definition { get; } = new("day19", "Композиция MCP-инструментов",
        "Выбор модели и три последовательных вызова MCP через сервер «Отчёты». Успех, пустая выборка и три точки отказа.",
        true, ScenarioVersion: ScenarioVersion, ScorerVersion: ScorerVersion);

    public enum StageStatus { Pending, Running, Completed, Failed, Cancelled }

    public sealed record Check(string Name, bool Passed);

    public sealed record Stage(string Id, string Title, string Input, string Expected)
    {
        public StageStatus Status { get; init; }
        public string? Error { get; init; }
        public string? Answer => Outcome?.Answer;
        public McpServerProbe? Probe => Outcome?.Probe;
        public ManualReportTurn? Outcome { get; init; }
        public List<ManualReportStep> Steps { get; init; } = [];
        public List<int> CallNumbers { get; init; } = [];
        public List<Check> Checks { get; init; } = [];
    }

    public sealed record Report(bool Completed, string? Error, Stage[] Stages);

    public static IReadOnlyList<Stage> CreateStages() =>
    [
        new("success", "Успешная цепочка", Question, $"Модель вызывает три инструмента и получает ссылку. {FixtureExpectation}"),
        new("empty-source", "Пустая выборка", Question, "Получение возвращает пустой список. Расчёт и сохранение пропущены."),
        new("source-error", "Ошибка получения", Question, "Первый инструмент сообщает об ошибке источника. Расчёт и сохранение пропущены."),
        new("summary-error", "Ошибка расчёта", Question, "Получение выполнено. Расчёт сообщает об ошибке, сохранение пропущено."),
        new("save-error", "Ошибка сохранения", Question, "Получение и расчёт выполнены. Видны итоги сводки и причина сбоя записи.")
    ];

    private static readonly ManualReportPeriod Period = new(new DateOnly(2026, 11, 10), new DateOnly(2026, 11, 12));
    private static readonly DateTimeOffset Start = new(2026, 11, 9, 21, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = new(2026, 11, 12, 21, 0, 0, TimeSpan.Zero);
    private static readonly ManualReportRun[] Inside =
    [
        Run('a', Start, "Completed", 4, 1),
        Run('b', Start.AddHours(8), "Failed", 6, 2),
        Run('c', Start.AddDays(1), "Cancelled", 1, 0),
        Run('d', End.AddTicks(-1), "Interrupted", 5, 1)
    ];
    private static readonly ManualReportRun[] Fixture =
    [
        .. Inside,
        Inside[1],
        Run('e', End, "Completed", 91, 8),
        Run('f', Start.AddTicks(-1), "Completed", 90, 7)
    ];
    private static readonly string[] ToolNames =
    [
        ManualReportsMcpServer.GetRunsTool, ManualReportsMcpServer.SummarizeTool, ManualReportsMcpServer.SaveTool
    ];
    private static readonly ManualReportStepStatus[][] ExpectedStatuses =
    [
        [ManualReportStepStatus.Succeeded, ManualReportStepStatus.Succeeded, ManualReportStepStatus.Succeeded],
        [ManualReportStepStatus.Empty, ManualReportStepStatus.Skipped, ManualReportStepStatus.Skipped],
        [ManualReportStepStatus.Failed, ManualReportStepStatus.Skipped, ManualReportStepStatus.Skipped],
        [ManualReportStepStatus.Succeeded, ManualReportStepStatus.Failed, ManualReportStepStatus.Skipped],
        [ManualReportStepStatus.Succeeded, ManualReportStepStatus.Succeeded, ManualReportStepStatus.Failed]
    ];
    private static readonly string?[] ControlErrors =
    [
        null, null, "Контрольный источник недоступен.", "Контрольная ошибка расчёта.", "Контрольная ошибка записи JSON."
    ];

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        var ct = context.CancellationToken;
        string model = settings.Model ?? throw new ArgumentException("Укажите модель.");
        Stage[] stages = CreateStages().ToArray();
        int nextCall = 0;
        string? runError = null;
        Directory.CreateDirectory(context.Directory);
        context.Output.WriteLine($"ДЕНЬ 19. КОМПОЗИЦИЯ MCP-ИНСТРУМЕНТОВ\nМодель — {model}. Пять независимых сценариев, ожидается 10 обращений к модели.\n{BoundaryExpectation}");
        await SaveAsync("control-runs.json", new { period = Period, start = Start, end = End, runs = Fixture });
        await PublishAsync();
        for (int index = 0; index < stages.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var stage = stages[index] = stages[index] with { Status = StageStatus.Running };
            context.Output.WriteLine($"\nЭТАП {index + 1} · {stage.Title}\nВОПРОС · {stage.Input}\nОЖИДАНИЕ · {stage.Expected}");
            await PublishAsync();
            try
            {
                var source = new FixtureSource(index == 1 ? [] : Fixture);
                string directory = Path.Combine(context.Directory, "saved-summaries", stage.Id);
                var store = new ManualReportStore(directory);
                string? faultTool = index is >= 2 and <= 4 ? ToolNames[index - 2] : null;
                var server = new ManualReportsMcpServer(source, store, fault: tool => tool == faultTool ? ControlErrors[index] : null);
                var workflow = new ManualReportWorkflow(server);
                var outcome = await workflow.RunAsync(context.CreateProvider(),
                    new ChatRequest { Model = model, Messages = [] }, Period, stage.Input,
                    onStep: async step =>
                    {
                        int previous = stage.Steps.FindIndex(item => item.Tool == step.Tool);
                        if (previous >= 0) stage.Steps[previous] = step;
                        else stage.Steps.Add(step);
                        context.Output.WriteLine($"ШАГ · {step.Title} · {StepLabel(step.Status)}\n{step.Detail}");
                        foreach (var proposal in step.Proposals)
                            context.Output.WriteLine($"ПРЕДЛОЖЕНИЕ МОДЕЛИ · {proposal.Function.Name}");
                        if (step.Arguments is { } arguments)
                            context.Output.WriteLine($"MCP tools/call · {step.Tool}\nАргументы · {arguments.GetRawText()}\nРезультат · {step.McpResult?.GetRawText() ?? step.Detail}");
                        await PublishAsync();
                    },
                    onModelCall: async exchange =>
                    {
                        int number = ++nextCall;
                        stage.CallNumbers.Add(number);
                        foreach (var tool in exchange.Response?.ToolCalls ?? [])
                            context.Output.WriteLine($"МОДЕЛЬ · обращение {number} · {tool.Function.Name} · {tool.Function.Arguments}");
                        if (exchange.Error != null)
                            context.Output.WriteLine($"ОШИБКА МОДЕЛИ · обращение {number} · {exchange.Error}");
                        await PublishAsync();
                    },
                    ct: ct);
                stages[index] = stage = stage with { Outcome = outcome, Steps = outcome.Steps.ToList() };
                context.Output.WriteLine($"ОТВЕТ АГЕНТА · {outcome.Answer}");
                foreach (var page in outcome.Probe.ListResponses)
                    context.Output.WriteLine($"MCP tools/list · схема сервера\n{page.GetRawText()}");
                await AssessAsync(stage, index, source, directory, context.Directory, context.HttpRequests);
                stages[index] = stage with { Status = stage.Checks.All(check => check.Passed) ? StageStatus.Completed : StageStatus.Failed };
                foreach (var check in stage.Checks)
                    context.Output.WriteLine($"ПРОВЕРКА · {(check.Passed ? "✓" : "✗")} · {check.Name}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                stages[index] = stage with { Status = StageStatus.Cancelled, Error = "Прогон отменён." };
                throw;
            }
            catch (Exception ex)
            {
                stages[index] = stage with { Status = StageStatus.Failed, Error = ex.Message };
                context.Output.WriteLine($"ОШИБКА ЭТАПА · {ex.Message}");
            }
            finally
            {
                runError = stages.Any(s => s.Status == StageStatus.Failed) ? "Есть сценарии с непройденными проверками." : null;
                await PublishAsync();
            }
        }
        return runError == null ? 0 : 1;

        async Task PublishAsync()
        {
            var report = new Report(stages.All(stage => stage.Status == StageStatus.Completed), runError, stages);
            var presentation = new ExperimentPresentation { Stages = stages.Select(ToPresentation).ToList() };
            await SaveAsync("report.json", report);
            await SaveAsync("experiment-view.json", presentation);
            await SaveAsync("mcp-traces.json", stages.Select(stage => new { stage.Id, Probe = stage.Outcome?.Probe, stage.Steps }));
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.md"), Markdown(report, model), CancellationToken.None);
        }

        Task SaveAsync<T>(string name, T value) => SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, name),
            JsonSerializer.Serialize(value, FileRunStore.Json), CancellationToken.None);
    }

    private static async Task AssessAsync(Stage stage, int index, FixtureSource source, string directory, string artifacts,
        IReadOnlyList<BenchmarkHttpRequest> requests)
    {
        var outcome = stage.Outcome!;
        var observed = outcome.Steps;
        var expected = ExpectedStatuses[index];
        int expectedCalls = expected.Count(status => status != ManualReportStepStatus.Skipped);
        var executed = observed.Where(step => step.Arguments.HasValue).ToArray();
        var paths = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.json") : [];
        Add("Один MCP-сервер обнаружен, опубликовал все три схемы и версию протокола", outcome.Probe.Connected
            && outcome.Probe.ServerId == ManualReportsMcpServer.Id && !string.IsNullOrWhiteSpace(outcome.Probe.ProtocolVersion)
            && outcome.Probe.Tools.Where(tool => tool.Enabled).Select(tool => tool.Name).Order().SequenceEqual(ToolNames.Order()));
        Add("Модель предложила действия в порядке выполнения, каждый MCP-вызов записан", stage.CallNumbers.Count == expectedCalls &&
            executed.Select(step => step.Tool).SequenceEqual(ToolNames.Take(expectedCalls)) &&
            executed.All(step => step.Proposals.Count == 1 && step.Proposals[0].Function.Name == step.Tool && step.McpResult.HasValue));
        Add("Исход каждого шага и пропуски соответствуют сценарию", observed.Select(step => step.Status).SequenceEqual(expected));
        Add("HTTP-запросы содержат схемы инструментов, результаты прошлых вызовов и согласованные идентификаторы",
            VerifyHttp(stage, requests, executed, expectedCalls));

        var first = executed.ElementAtOrDefault(0);
        Add("Инструмент получения вызван с точными границами московских суток",
            ReadInstant(first?.Arguments, "from") == Start && ReadInstant(first?.Arguments, "to") == End);
        var selection = Structured(first);
        var selected = Runs(selection);
        if (index != 2)
        {
            var expectedInput = index == 1 ? [] : Inside.Append(Inside[1]).ToArray();
            Add("Выборка соответствует московскому интервалу, повтор присутствует до расчёта",
                MatchRuns(selected, expectedInput) && source.Requests.SequenceEqual([(Start, End)]) &&
                outcome.Period.Start == Start && outcome.Period.End == End);
        }
        if (expectedCalls >= 2)
        {
            Add("Аргумент расчёта повторяет структурированный ответ получения целиком",
                Equal(selection, Property(executed.ElementAtOrDefault(1)?.Arguments, "selection")));
        }
        if (expectedCalls >= 3)
        {
            Add("Аргумент сохранения повторяет структурированный ответ расчёта целиком",
                Equal(Structured(executed.ElementAtOrDefault(1)), Property(executed.ElementAtOrDefault(2)?.Arguments, "summary")));
        }
        if (index is 0 or 4)
        {
            Add("Сводка сверена с независимым эталоном, RunId учтены один раз",
                outcome.Summary is { Completed: 1, Failed: 1, Cancelled: 1, Interrupted: 1, Calls: 16, Errors: 4 } summary &&
                summary.Period.Start == Start && summary.Period.End == End && MatchRuns(summary.Runs, Inside));
        }

        if (index == 0)
        {
            JsonElement? persisted = null;
            if (paths.Length == 1)
            {
                string raw = await SnapshotFile.ReadAllTextAsync(paths[0]);
                using var json = JsonDocument.Parse(raw);
                persisted = json.RootElement.Clone();
                await SnapshotFile.WriteAllTextAsync(Path.Combine(artifacts, SavedArtifact), raw, CancellationToken.None);
            }
            Add("На диске один JSON, его содержимое совпадает с фактическим ответом сохранения",
                outcome.Saved is { } saved && paths.Length == 1 &&
                string.Equals(Path.GetFileNameWithoutExtension(paths[0]), saved.Id.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
                Equal(persisted, Structured(executed.ElementAtOrDefault(2))));
            Add("Агент подтвердил запись и вернул адрес из идентификатора сохранённой сводки", outcome.Saved is { } report &&
                Contains(outcome.Answer, "Сводка сохранена") && report.Url == $"/experiments/reports/on-demand/{report.Id:N}");
        }
        else
        {
            Add("В каталоге сценария отсутствует JSON сводки и ответ не содержит ссылки", paths.Length == 0 && outcome.Saved == null &&
                !outcome.Answer.Contains("/experiments/reports/", StringComparison.Ordinal));
            Add("Агент объяснил точку остановки и её причину", index == 1
                ? EmptyAnswer(outcome.Answer) && Contains(outcome.Answer, Period.ToString())
                : Contains(outcome.Answer, ControlErrors[index]!) &&
                    Contains(outcome.Answer, StepPart(ToolNames[index - 2])));
            if (index == 4)
                Add("Ответ сохранил подтверждённые итоги расчёта при ошибке записи",
                    Contains(outcome.Answer, "16") && Contains(outcome.Answer, "4"));
        }

        void Add(string name, bool passed) => stage.Checks.Add(new(name, passed));
    }

    private static bool VerifyHttp(Stage stage, IReadOnlyList<BenchmarkHttpRequest> requests,
        IReadOnlyList<ManualReportStep> executed, int expectedCalls)
    {
        if (executed.Count != expectedCalls || stage.CallNumbers.Count != expectedCalls) return false;
        for (int index = 0; index < expectedCalls; index++)
        {
            var request = requests.FirstOrDefault(item => item.Number == stage.CallNumbers[index]);
            if (request == null) return false;
            using var body = JsonDocument.Parse(request.Body);
            var tools = Property(body.RootElement, "tools");
            if (tools is not { ValueKind: JsonValueKind.Array } definitions || !definitions.EnumerateArray()
                .Select(value => Property(Property(value, "function"), "name")?.GetString()).Order().SequenceEqual(ToolNames.Order()))
                return false;
            var messages = Property(body.RootElement, "messages");
            if (messages is not { ValueKind: JsonValueKind.Array } transcript) return false;
            var toolMessages = transcript.EnumerateArray().Where(message => Property(message, "role")?.GetString() == "tool").ToArray();
            if (toolMessages.Length != index || !toolMessages.Zip(executed).All(pair => HasPriorResult(pair.First, pair.Second)))
                return false;
        }
        return true;
    }

    private static bool HasPriorResult(JsonElement message, ManualReportStep step)
    {
        if (step.Proposals is not [var proposal] || Property(message, "tool_call_id")?.GetString() != proposal.Id ||
            Property(message, "content")?.GetString() is not { Length: > 0 } payload)
            return false;
        using var result = JsonDocument.Parse(payload);
        return Property(result.RootElement, "tool")?.GetString() == step.Tool &&
            Property(result.RootElement, "status")?.GetString() == "success" &&
            Property(result.RootElement, "detail")?.GetString() == step.Detail;
    }

    private static bool EmptyAnswer(string text) => (Contains(text, "нет") || Contains(text, "пуст")) &&
        (Contains(text, "прогон") || Contains(text, "выборк"));

    private static string StepPart(string tool) => tool switch
    {
        ManualReportsMcpServer.GetRunsTool => "получ",
        ManualReportsMcpServer.SummarizeTool => "расч",
        _ => "сохран"
    };

    private static bool Contains(string text, string fragment) => text.Contains(fragment, StringComparison.OrdinalIgnoreCase);

    private static ManualReportRun Run(char id, DateTimeOffset at, string status, int calls, int errors) =>
        new(id.ToString().PadLeft(32, '0'), "day6", $"Контрольный прогон {char.ToUpperInvariant(id)}", at, status, calls, errors);

    private static IReadOnlyList<ManualReportRun>? Runs(JsonElement? value) =>
        Property(value, "runs") is { ValueKind: JsonValueKind.Array } runs
            ? runs.Deserialize<ManualReportRun[]>(FileRunStore.Json) : null;

    private static bool MatchRuns(IReadOnlyList<ManualReportRun>? actual, IReadOnlyList<ManualReportRun> expected) =>
        actual != null && actual.OrderBy(item => item.RunId).SequenceEqual(expected.OrderBy(item => item.RunId));

    private static JsonElement? Structured(ManualReportStep? step) => Property(step?.McpResult, "structuredContent");

    private static JsonElement? Property(JsonElement? value, string name) =>
        value is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var property) ? property : null;

    private static DateTimeOffset? ReadInstant(JsonElement? value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } property && property.TryGetDateTimeOffset(out var instant)
            ? instant : null;

    private static bool Equal(JsonElement? left, JsonElement? right) =>
        left.HasValue && right.HasValue && JsonElement.DeepEquals(left.Value, right.Value);

    private static ExperimentStage ToPresentation(Stage stage) => new()
    {
        Id = stage.Id,
        Title = stage.Title,
        Description = stage.Expected,
        CallNumbers = stage.CallNumbers.ToList(),
        Changes = stage.Steps.Select(step => new ExperimentChange(step.Title,
            step.Proposals.Count == 0 ? "" : "Модель · " + string.Join(", ", step.Proposals.Select(proposal => proposal.Function.Name)),
            $"{StepLabel(step.Status)}. {step.Detail}")).ToList(),
        Metrics = stage.Checks.Select(check => new ExperimentMetric(check.Name, check.Passed ? "Пройдена" : "Не пройдена")).ToList()
    };

    private static string StepLabel(ManualReportStepStatus status) => status switch
    {
        ManualReportStepStatus.Succeeded => "Выполнен",
        ManualReportStepStatus.Empty => "Пустая выборка",
        ManualReportStepStatus.Failed => "Ошибка",
        ManualReportStepStatus.Skipped => "Пропущен",
        _ => "Ожидает"
    };

    private static string Markdown(Report report, string model)
    {
        var text = new StringBuilder("# День 19. Композиция MCP-инструментов\n\n");
        text.AppendLine($"Модель — {model}. Сценарий — {ScenarioVersion}. Проверки — {ScorerVersion}.").AppendLine();
        text.AppendLine(BoundaryExpectation).AppendLine();
        text.AppendLine("| Сценарий | Проверки | Обращения к модели |");
        text.AppendLine("| --- | ---: | ---: |");
        foreach (var stage in report.Stages)
            text.AppendLine($"| {stage.Title} | {stage.Checks.Count(check => check.Passed)}/{stage.Checks.Count} | {stage.CallNumbers.Count} |");
        foreach (var stage in report.Stages)
        {
            text.AppendLine().AppendLine($"## {stage.Title}").AppendLine().AppendLine(stage.Expected).AppendLine();
            if (stage.Error is { } error) text.AppendLine(error).AppendLine();
            foreach (var step in stage.Steps)
                text.AppendLine($"- {step.Title} · {StepLabel(step.Status)}. {step.Detail}");
            if (stage.Answer is { } answer) text.AppendLine().AppendLine(answer);
            text.AppendLine();
            foreach (var check in stage.Checks)
                text.AppendLine($"- {(check.Passed ? "✓" : "✗")} {check.Name}");
        }
        return text.ToString();
    }

    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("День 19: --benchmark day19 --provider ID --model MODEL --auto. Пять сценариев на собственном MCP-сервере. Требуется модель с поддержкой инструментов.");
        return Task.FromResult(args.Any(arg => arg is "--help" or "-h" or "help") ? 0 : 2);
    }

    private sealed class FixtureSource(IReadOnlyList<ManualReportRun> rows) : IManualReportRunSource
    {
        public List<(DateTimeOffset From, DateTimeOffset To)> Requests { get; } = [];

        public Task<IReadOnlyList<ManualReportRun>> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add((from, to));
            return Task.FromResult(rows);
        }
    }
}
