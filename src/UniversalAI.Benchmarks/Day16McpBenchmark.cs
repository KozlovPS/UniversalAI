using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using UniversalAI.Benchmarks.Runtime;
using UniversalAI.Core;
using UniversalAI.Core.Capabilities;
using UniversalAI.Data;
using UniversalAI.Providers;
using UniversalAI.Services;
using UniversalAI.Services.Agents;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Providers;

namespace UniversalAI.Benchmarks;

public sealed class Day16McpBenchmark(FileSystemMcpServer fileSystem) : IBenchmark
{
    public const string ScenarioVersion = "2";
    public const string ScorerVersion = "1";
    public const string FileName = "statistics.json";
    public const string FileContents = "{\n  \"model_calls\": 12,\n  \"failed_model_calls\": 3\n}\n";
    public const string ReadQuestion = "Прочитай инструментом чтения файл с относительным путём «statistics.json» в корне настроенной папки. Сколько всего было обращений к модели и сколько завершилось ошибкой? Ответь двумя строками: «Всего: число» и «С ошибкой: число».";
    public const string MixedQuestion = "Прочитай инструментом чтения файл с относительным путём «statistics.json» в корне настроенной папки. Затем используй калькулятор, чтобы вычислить по числам из файла процент обращений к модели, завершившихся ошибкой. Укажи процент в ответе.";
    public const string ReadExpected = "Из файла получены 12 обращений и 3 ошибки. Модель сообщает оба числа.";
    public const string MixedExpected = "Чтение файла → локальный calculate → ответ 25 %.";

    private const string ReadTool = FileSystemMcpServer.ReadTool;
    private const string Calculator = "calculate";
    private const string SystemPrompt = "Ты полезный ассистент. Выбирай инструменты и их аргументы сам. " +
        "Для зависимых вычислений сначала получи данные, затем используй их в следующем вызове. " +
        "Используй относительные имена файлов. Не выдумывай данные и результаты.";

    public BenchmarkDefinition Definition { get; } = new("day16", "Подключение MCP",
        "Сторонний filesystem-сервер и смешанная цепочка чтения и локального вычисления", true,
        ScenarioVersion: ScenarioVersion, ScorerVersion: ScorerVersion);

    public enum StageStatus { Pending, Running, Completed, Failed, Skipped, Cancelled }
    public sealed record Check(string Name, bool Passed);
    public sealed record Stage(string Id, string Title, string Input, string Expected)
    {
        public StageStatus Status { get; init; }
        public string? Error { get; init; }
        public string? Answer { get; init; }
        public List<int> CallNumbers { get; init; } = [];
        public List<AgentToolCallTrace> ToolCalls { get; init; } = [];
        public List<Check> Checks { get; init; } = [];
    }
    public sealed record Discovery(string Phase, McpServerProbe Probe);
    public sealed record Report(bool Completed, string? Error, List<Discovery> Connections, Stage[] Stages);

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        var ct = context.CancellationToken;
        string model = settings.Model ?? throw new ArgumentException("Укажите модель.");
        Stage[] stages =
        [
            new("external-read", "Чтение через MCP", ReadQuestion, ReadExpected),
            new("mixed-tools", "Чтение через MCP и локальное вычисление", MixedQuestion, MixedExpected)
        ];
        List<Discovery> connections = [];
        string? error = null;
        int active = 0;
        Directory.CreateDirectory(context.Directory);
        context.Output.WriteLine($"ДЕНЬ 16. ПОДКЛЮЧЕНИЕ MCP\nМодель: {model}. Два независимых диалога. Ожидается 2 + 3 модельных запроса; фактическое число зависит от выбора модели.");
        await PublishAsync();
        try
        {
            string files = Path.Combine(context.Directory, "mcp-files");
            Directory.CreateDirectory(files);
            await SnapshotFile.WriteAllTextAsync(Path.Combine(files, FileName), FileContents, ct);
            await SaveAsync(FileName, FileContents);
            context.Output.WriteLine($"КОНТРОЛЬНЫЙ ФАЙЛ {FileName}\n{FileContents}");

            await using var session = await fileSystem.ForDirectory(files).OpenAsync(ct);
            await RecordDiscoveryAsync("Первичное подключение", session.Probe);
            if (MissingReadTool(session.Probe) is { } unavailable)
            {
                error = unavailable;
                stages[0] = stages[0] with { Status = StageStatus.Failed, Error = unavailable };
                return 1;
            }

            await using var database = new SqliteConnection("Data Source=:memory:");
            await database.OpenAsync(ct);
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(database).Options);
            await db.Database.EnsureCreatedAsync(ct);
            var conversations = new ConversationService(db);
            var localTools = new AgentToolRegistry();
            var provider = new ObservedProvider(context.CreateProvider(), async number =>
            {
                stages[active].CallNumbers.Add(number);
                await PublishAsync();
            });
            var agent = new ToolCallingAgent(conversations, new FixedResolver(provider), localTools, new(conversations));

            await ExecuteStageAsync(agent, conversations, provider, session, localTools, mixed: false);
            active = 1;
            await session.RefreshAsync(ct);
            await RecordDiscoveryAsync("Проверка перед смешанным этапом", session.Probe);
            if (MissingReadTool(session.Probe) is { } unavailableForMixed)
            {
                error = unavailableForMixed;
                stages[1] = stages[1] with { Status = StageStatus.Skipped, Error = unavailableForMixed };
                return 1;
            }

            await ExecuteStageAsync(agent, conversations, provider, session, localTools, mixed: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (stages[active].Status is StageStatus.Pending or StageStatus.Running)
                stages[active] = stages[active] with { Status = StageStatus.Cancelled, Error = "Прогон отменён." };
            throw;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            if (stages[active].Status is StageStatus.Pending or StageStatus.Running)
                stages[active] = stages[active] with { Status = StageStatus.Failed, Error = error };
            return 1;
        }
        finally
        {
            if (stages[1].Status == StageStatus.Pending)
                stages[1] = stages[1] with { Status = StageStatus.Skipped, Error = stages[0].Error ?? "Прогон остановлен до начала второго этапа." };
            foreach (var stage in stages)
                if (stage.Error != null) context.Output.WriteLine($"{stage.Title}. {StatusText(stage.Status)}. {stage.Error}");
            await PublishAsync();
        }
        return stages.All(stage => stage.Status == StageStatus.Completed) ? 0 : 1;

        async Task ExecuteStageAsync(ToolCallingAgent agent, ConversationService conversations, ObservedProvider provider,
            McpToolSession session, AgentToolRegistry localTools, bool mixed)
        {
            var stage = stages[active] = stages[active] with { Status = StageStatus.Running };
            context.Output.WriteLine($"\nЭТАП {active + 1} · {stage.Title}\nВОПРОС · {stage.Input}\nОЖИДАНИЕ · {stage.Expected}");
            await PublishAsync();
            int id = await conversations.CreateConversationAsync(ct);
            var conversation = (await conversations.GetConversationAsync(id))!;
            conversation.Model = model;
            conversation.SystemPrompt = SystemPrompt;
            conversation.CompressionEnabled = false;
            try
            {
                var turn = await agent.RunWithToolsAsync(id, stage.Input, session, mixed ? [Calculator] : [],
                    trace =>
                    {
                        stage.ToolCalls.Add(trace);
                        string? server = trace.Execution?.ServerName;
                        context.Output.WriteLine($"\n{(server != null ? $"MCP tools/call · {server}" : "ЛОКАЛЬНЫЙ ВЫЗОВ")} · {trace.Name} · {trace.ToolCallId}\n" +
                            $"Аргументы: {trace.Arguments}\nРезультат: {trace.McpResult?.GetRawText() ?? trace.Result}");
                    }, ct);
                stages[active] = stage = stage with { Status = StageStatus.Completed, Answer = turn.Response.Content };
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                stages[active] = stage = stage with { Status = StageStatus.Failed, Error = exception.Message };
            }
            if (stage.CallNumbers.Count > 0)
            {
                int first = stage.CallNumbers[0];
                var readSchema = connections.Last().Probe.Tools.Single(t => t.Name == ReadTool).InputSchema;
                var definitions = new Dictionary<string, JsonElement> { [ReadTool] = readSchema };
                if (mixed) definitions[Calculator] = localTools.Definitions.Single(d => d.Name == Calculator).Parameters;
                string? firstBody = context.HttpRequests.FirstOrDefault(r => r.Number == first)?.Body;
                foreach (string name in definitions.Keys) context.Output.WriteLine($"СХЕМА ИНСТРУМЕНТА · {name}\n{definitions[name].GetRawText()}");
                if (firstBody != null) context.Output.WriteLine($"ФАКТИЧЕСКОЕ HTTP-ТЕЛО ЗАПРОСА #{first}\n{firstBody}");
                var requests = stage.CallNumbers.Select(number => provider.Requests[number - 1]).ToList();
                Assess(stage, requests, definitions, firstBody, mixed);
            }
            context.Output.WriteLine($"ОТВЕТ · {stage.Answer ?? "Отсутствует"}");
            foreach (var check in stage.Checks)
                context.Output.WriteLine($"ПРОВЕРКА · {(check.Passed ? "✓" : "✗")} {check.Name}");
            await PublishAsync();
        }

        async Task RecordDiscoveryAsync(string phase, McpServerProbe probe)
        {
            connections.Add(new(phase, probe));
            context.Output.WriteLine($"MCP · {phase} · {probe.ServerName} · {(probe.Connected ? "подключён" : probe.Error)}");
            foreach (var page in probe.ListResponses)
                context.Output.WriteLine($"MCP tools/list · фактический результат\n{page.GetRawText()}");
            await PublishAsync();
        }

        async Task PublishAsync()
        {
            var report = new Report(stages.All(stage => stage.Status == StageStatus.Completed), error, connections, stages);
            var presentation = new ExperimentPresentation { Stages = stages.Select(ToPresentationStage).ToList() };
            await SaveAsync("report.json", JsonSerializer.Serialize(report, FileRunStore.Json));
            await SaveAsync("experiment-view.json", JsonSerializer.Serialize(presentation, FileRunStore.Json));
            await SaveAsync("mcp-discovery.json", JsonSerializer.Serialize(connections, FileRunStore.Json));
            await SaveAsync("report.md", BuildReport(report, model));
        }

        Task SaveAsync(string name, string body) =>
            SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, name), body, CancellationToken.None);
    }

    private static string? MissingReadTool(McpServerProbe probe) =>
        !probe.Connected ? probe.Error ?? "MCP-сервер «Файлы» недоступен."
        : probe.Tools.Any(tool => tool.Name == ReadTool && tool.Enabled) ? null
        : "Сервер не опубликовал доступный инструмент read_text_file.";

    private static void Assess(Stage stage, IReadOnlyList<ChatRequest> requests,
        IReadOnlyDictionary<string, JsonElement> definitions, string? firstBody, bool mixed)
    {
        stage.Checks.Add(new("В фактическом HTTP-теле находятся только ожидаемые инструменты и их схемы", SentSchemasMatch(firstBody, definitions)));
        var read = stage.ToolCalls.FirstOrDefault();
        bool readFile = read is { Name: ReadTool, Execution.IsError: false } &&
            read.McpResult is { } result && ReadExpectedFile(result);
        stage.Checks.Add(new("Модель выбрала MCP-инструмент, сервер вернул содержимое контрольного файла", readFile));
        stage.Checks.Add(new("Результат MCP вернулся в следующий запрос модели с ID вызова",
            readFile && WasReturned(requests, read!)));
        if (mixed)
        {
            var calculate = stage.ToolCalls.Count == 2 ? stage.ToolCalls[1] : null;
            stage.Checks.Add(new("Локальный калькулятор вызван после чтения и получения данных моделью",
                readFile && calculate is { Name: Calculator, Execution.IsError: false, McpResult: null } &&
                requests.Any(request => request.Messages.Any(message => CarriesResult(message, read!)) &&
                    !request.Messages.Any(message => CarriesResult(message, calculate))) &&
                WasReturned(requests, calculate)));
            stage.Checks.Add(new("Аргументы калькулятора используют 3, 12 и 100, результат равен 25",
                calculate != null && TryParse(calculate.Arguments, out var args) &&
                TryParse(calculate.Result, out var calcResult) &&
                GetProperty(calcResult, "result") is { ValueKind: JsonValueKind.Number } number &&
                number.TryGetDouble(out double value) && value == 25 &&
                GetProperty(args, "expression") is { ValueKind: JsonValueKind.String } expression &&
                Numbers(expression.GetString()!).Order().SequenceEqual([3d, 12d, 100d])));
            stage.Checks.Add(new("Итоговый ответ модели содержит 25 %",
                Regex.IsMatch(stage.Answer ?? "", @"(?<![\d.,-])25(?:[.,]0+)?\s*%")));
        }
        else
        {
            stage.Checks.Add(new("Выполнено одно чтение, ответ модели сообщает 12 обращений и 3 ошибки",
                stage.ToolCalls.Count == 1 && Regex.IsMatch(stage.Answer ?? "", @"(?im)\bвсего\b[^\r\n\d]*12\b") &&
                Regex.IsMatch(stage.Answer ?? "", @"(?im)\bс ошибкой\b[^\r\n\d]*3\b")));
        }
    }

    private static bool SentSchemasMatch(string? body, IReadOnlyDictionary<string, JsonElement> definitions)
    {
        if (!TryParse(body, out var request)) return false;
        var tools = GetProperty(request, "tools");
        if (tools.ValueKind != JsonValueKind.Array) tools = GetProperty(request, "functions");
        if (tools.ValueKind != JsonValueKind.Array || tools.GetArrayLength() != definitions.Count) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools.EnumerateArray())
        {
            var function = GetProperty(tool, "function");
            if (function.ValueKind != JsonValueKind.Object) function = tool;
            var name = GetProperty(function, "name");
            var schema = GetProperty(function, "parameters");
            if (name.ValueKind != JsonValueKind.String || schema.ValueKind != JsonValueKind.Object ||
                !seen.Add(name.GetString()!) || !definitions.TryGetValue(name.GetString()!, out var expected) ||
                !JsonElement.DeepEquals(schema, expected)) return false;
        }
        return true;
    }

    private static bool ReadExpectedFile(JsonElement result)
    {
        var content = GetProperty(GetProperty(result, "structuredContent"), "content");
        if (content.ValueKind == JsonValueKind.String && content.GetString() == FileContents) return true;
        var blocks = GetProperty(result, "content");
        return blocks.ValueKind == JsonValueKind.Array && blocks.EnumerateArray().Any(block =>
            GetProperty(block, "text") is { ValueKind: JsonValueKind.String } text && text.GetString() == FileContents);
    }

    private static bool WasReturned(IEnumerable<ChatRequest> requests, AgentToolCallTrace trace) =>
        requests.Any(request => request.Messages.Any(message => CarriesResult(message, trace)));

    private static bool CarriesResult(ChatMessage message, AgentToolCallTrace trace) =>
        message.Role == "tool" && !string.IsNullOrWhiteSpace(trace.ToolCallId) &&
        message.ToolCallId == trace.ToolCallId && message.FunctionName == trace.Name && message.Content == trace.Result;

    private static IEnumerable<double> Numbers(string expression) =>
        Regex.Matches(expression, @"\d+(?:\.\d+)?").Select(number => double.Parse(number.Value, CultureInfo.InvariantCulture));

    private static JsonElement GetProperty(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static bool TryParse(string? text, out JsonElement value)
    {
        value = default;
        if (text == null) return false;
        try
        {
            using var document = JsonDocument.Parse(text);
            value = document.RootElement.Clone();
            return true;
        }
        catch (JsonException) { return false; }
    }

    public static string StatusText(StageStatus status) => status switch
    {
        StageStatus.Pending => "Ожидает запуска",
        StageStatus.Running => "Выполняется",
        StageStatus.Completed => "Протокол завершён",
        StageStatus.Failed => "Ошибка выполнения",
        StageStatus.Skipped => "Не запустился",
        StageStatus.Cancelled => "Отменён",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    private static ExperimentStage ToPresentationStage(Stage stage)
    {
        var step = new ExperimentStage
        {
            Id = stage.Id,
            Title = stage.Title,
            Description = stage.Error ?? stage.Input,
            CallNumbers = stage.CallNumbers,
            Metrics = [new("Состояние этапа", StatusText(stage.Status)), new("Ожидание", stage.Expected)]
        };
        if (stage.Error != null) step.Metrics.Add(new("Причина", stage.Error));
        foreach (var call in stage.ToolCalls)
            step.Changes.Add(new($"{call.Execution?.ServerName ?? "Локально"} · {call.Name} · {call.ToolCallId}", call.Arguments, call.Result));
        foreach (var check in stage.Checks)
            step.Metrics.Add(new(check.Name, check.Passed ? "Пройдена" : "Не пройдена"));
        return step;
    }

    private static string BuildReport(Report report, string model)
    {
        var text = new StringBuilder($"# День 16. Подключение MCP\n\nМодель — {model}. Версии сценария и оценки — {ScenarioVersion}/{ScorerVersion}.\n\n");
        text.AppendLine(report.Completed ? "Оба этапа выполнены. Результаты оценены независимо." : "Прогон выполнен частично. Сохранены доступные результаты.");
        if (report.Error != null) text.AppendLine($"\nОшибка — {report.Error}");
        foreach (var stage in report.Stages)
        {
            text.AppendLine($"\n## {stage.Title}\n\n{StatusText(stage.Status)}. {stage.Error}\n\n{stage.Input}\n\nОжидание — {stage.Expected}");
            if (stage.Answer != null) text.AppendLine($"\nОтвет модели\n\n{stage.Answer}");
            foreach (var check in stage.Checks)
                text.AppendLine($"- {(check.Passed ? "✓" : "✗")} {check.Name}");
        }
        text.AppendLine("""

            ## Ответы на вопросы задания

            **Как модель различает локальную функцию и MCP-инструмент?** Для модели оба имеют имя, описание и схему аргументов. В смешанном сценарии она выбирает `read_text_file` для чтения и `calculate` для вычисления. Источник каждого имени определяет приложение.

            **Что изменилось в коде?** Агент дня 6 сохранил цикл «модель → инструмент → модель». Приложение подключает MCP-клиент, получает каталог через `tools/list`, добавляет обнаруженную схему и отправляет внешний вызов через `tools/call`. Калькулятор работает через прежний локальный обработчик.

            **Зачем нужен MCP?** Он задаёт общий протокол обнаружения и вызова инструментов независимых серверов. Поэтому UniversalAI использует готовое чтение файлов и возвращает его фактический результат модели.
            """);
        return text.ToString();
    }

    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("День 16: --provider ID --model MODEL --auto. Нужны filesystem MCP и модель с поддержкой вызова инструментов. См. BENCHMARK-DAY-16.md.");
        return Task.FromResult(args.Any(a => a is "--help" or "-h" or "help") ? 0 : 2);
    }

    private sealed class ObservedProvider(IAIProvider inner, Func<int, Task> onRequest) : IAIProvider
    {
        public string Name => inner.Name;
        public ProviderCapabilities Capabilities => inner.Capabilities;
        public List<ChatRequest> Requests { get; } = [];

        public async Task<ChatResult> SendMessageAsync(ChatRequest request, CancellationToken ct = default)
        {
            Requests.Add(JsonSerializer.Deserialize<ChatRequest>(JsonSerializer.Serialize(request))!);
            await onRequest(Requests.Count);
            return await inner.SendMessageAsync(request, ct);
        }

        public IAsyncEnumerable<string> StreamMessageAsync(ChatRequest request, CancellationToken ct = default) =>
            inner.StreamMessageAsync(request, ct);
    }

    private sealed class FixedResolver(IAIProvider provider) : IProviderResolver
    {
        public Task<IAIProvider> GetProviderForConversationAsync(int id, CancellationToken ct = default) =>
            Task.FromResult(provider);
    }
}
