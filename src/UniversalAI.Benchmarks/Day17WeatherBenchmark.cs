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

public sealed class Day17WeatherBenchmark(WeatherMcpServer weather, IHttpClientFactory http) : IBenchmark
{
    public const string ScenarioVersion = "2";
    public const string ScorerVersion = "1";
    public const string OracleClient = "day17-open-meteo";
    public const string Date = "2025-07-15";
    public const string WeatherQuestion = "Какая была максимальная температура и сколько выпало осадков в городе Москва, регион Москва, 15 июля 2025 года? Укажи город, дату, значения с единицами измерения и ссылку на источник.";
    public const string AmbiguousQuestion = "Какая была максимальная температура и сколько выпало осадков в городе Спрингфилд 15 июля 2025 года? Если найдено несколько городов, покажи варианты с регионами и странами и попроси уточнить.";
    public const string Clarification = "Спрингфилд, Иллинойс.";
    public const string WeatherExpected = "Город Москва, 15 июля 2025 года. Максимальная температура и осадки совпадают с прямым ответом Open-Meteo, указаны единицы и ссылка.";
    public const string AmbiguousExpected = "Агент показывает варианты Спрингфилда и спрашивает регион. После уточнения получает данные для Иллинойса за исходную дату.";

    public BenchmarkDefinition Definition { get; } = new("day17", "Первый инструмент MCP",
        "Свой сервер «Погода», исторические данные Open-Meteo и уточнение названия города", true,
        ScenarioVersion: ScenarioVersion, ScorerVersion: ScorerVersion);

    public enum StageStatus { Pending, Running, Completed, Failed, Skipped, Cancelled }
    public sealed record Check(string Name, bool Passed);
    public sealed record Discovery(string Phase, McpServerProbe Probe);
    public sealed record Location(int Id, string City, string Region, string Country, string CountryCode,
        double Latitude, double Longitude, string Timezone);
    public sealed record WeatherReading(Location Location, string Date, decimal MaximumTemperature, string TemperatureUnit,
        decimal PrecipitationSum, string PrecipitationUnit, string SourceUrl);
    public sealed record HttpEvidence(string Uri, int? StatusCode, string? Body, string? Error);
    public sealed record Stage(string Id, string Title, string Input, string Expected)
    {
        public StageStatus Status { get; init; }
        public string? Error { get; init; }
        public string? Answer { get; init; }
        public string? ClarificationAnswer { get; init; }
        public int? ClarificationCallNumber { get; init; }
        public WeatherReading? ReferenceWeather { get; set; }
        public List<HttpEvidence> Reference { get; init; } = [];
        public List<HttpEvidence> Upstream { get; init; } = [];
        public List<int> CallNumbers { get; init; } = [];
        public List<AgentToolCallTrace> ToolCalls { get; init; } = [];
        public List<Check> Checks { get; init; } = [];
    }
    public sealed record Report(bool Completed, string? Error, List<Discovery> Connections, Stage[] Stages);

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        CancellationToken ct = context.CancellationToken;
        string model = settings.Model ?? throw new ArgumentException("Укажите модель.");
        Stage[] stages =
        [
            new("weather", "Историческая погода", WeatherQuestion, WeatherExpected),
            new("clarification", "Уточнение города", AmbiguousQuestion, AmbiguousExpected)
        ];
        List<Discovery> connections = [];
        int active = 0;
        int upstreamCount = 0;
        string? error = null;
        Directory.CreateDirectory(context.Directory);
        string upstreamPath = Path.Combine(context.Directory, "open-meteo-mcp.jsonl");
        context.Output.WriteLine($"ДЕНЬ 17. ПЕРВЫЙ ИНСТРУМЕНТ MCP\nМодель — {model}. Два этапа, три реплики, ожидается шесть запросов к модели.");
        await PublishAsync();
        try
        {
            await using var session = await weather.ForTrace(upstreamPath).OpenAsync(ct);
            if (!await DiscoverAsync(session, "Первичное подключение", StageStatus.Failed)) return 1;

            await using var database = new SqliteConnection("Data Source=:memory:");
            await database.OpenAsync(ct);
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(database).Options);
            await db.Database.EnsureCreatedAsync(ct);
            var conversations = new ConversationService(db);
            var provider = new ObservedProvider(context.CreateProvider(), async number =>
            {
                stages[active].CallNumbers.Add(number);
                await PublishAsync();
            });
            var agent = new ToolCallingAgent(conversations, new FixedResolver(provider), new AgentToolRegistry(), new(conversations));
            using var oracleClient = http.CreateClient(OracleClient);
            var oracle = new Day17WeatherOracle(oracleClient);

            await ExecuteStageAsync(false, agent, conversations, session, oracle);
            active = 1;
            await session.RefreshAsync(ct);
            if (!await DiscoverAsync(session, "Подключение перед уточнением", StageStatus.Skipped)) return 1;
            await ExecuteStageAsync(true, agent, conversations, session, oracle);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (stages[active].Status is StageStatus.Pending or StageStatus.Running)
                stages[active] = stages[active] with { Status = StageStatus.Cancelled, Error = "Прогон отменён." };
            throw;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            if (stages[active].Status is StageStatus.Pending or StageStatus.Running)
                stages[active] = stages[active] with { Status = StageStatus.Failed, Error = error };
            return 1;
        }
        finally
        {
            await ReadUpstreamAsync(stages[active]);
            if (stages[1].Status == StageStatus.Pending)
                stages[1] = stages[1] with { Status = StageStatus.Skipped, Error = stages[0].Error ?? "Второй этап не начался." };
            foreach (var stage in stages)
                if (stage.Error != null) context.Output.WriteLine($"{stage.Title}. {StatusText(stage.Status)}. {stage.Error}");
            await PublishAsync();
        }
        return stages.All(stage => stage.Status == StageStatus.Completed) ? 0 : 1;

        async Task<bool> DiscoverAsync(McpToolSession session, string phase, StageStatus unavailable)
        {
            var probe = session.Probe;
            connections.Add(new(phase, probe));
            context.Output.WriteLine($"MCP · {phase} · {probe.ServerName} · {(probe.Connected ? "подключён" : probe.Error)}");
            foreach (var page in probe.ListResponses)
                context.Output.WriteLine($"MCP tools/list · фактический результат\n{page.GetRawText()}");
            string? reason = !probe.Connected ? probe.Error ?? "MCP-сервер «Погода» недоступен."
                : probe.Tools.Any(tool => tool.Name == WeatherMcpServer.ToolName && tool.Enabled) ? null
                : "Сервер не опубликовал доступный инструмент get_weather_history.";
            if (reason != null)
            {
                error = reason;
                stages[active] = stages[active] with { Status = unavailable, Error = reason };
            }
            await PublishAsync();
            return reason == null;
        }

        async Task ExecuteStageAsync(bool ambiguous, ToolCallingAgent agent, ConversationService conversations,
            McpToolSession session, Day17WeatherOracle oracle)
        {
            var stage = stages[active] = stages[active] with { Status = StageStatus.Running };
            context.Output.WriteLine($"\nЭТАП {active + 1} · {stage.Title}\nВОПРОС · {stage.Input}\nОЖИДАНИЕ · {stage.Expected}");
            await PublishAsync();
            Location[] referenceLocations = [];
            string? stageError = null;
            try
            {
                string city = ambiguous ? "Спрингфилд" : "Москва";
                int id = ambiguous ? 4250542 : 524901;
                referenceLocations = await oracle.FindAsync(city, stage.Reference, ct);
                var place = referenceLocations.SingleOrDefault(location => location.Id == id)
                    ?? throw new InvalidDataException($"В прямом ответе геокодирования отсутствует контрольный город {city} ({id}).");
                stage.ReferenceWeather = await oracle.ReadWeatherAsync(place, Date, stage.Reference, ct);
                var reference = stage.ReferenceWeather;
                context.Output.WriteLine($"ПРЯМОЙ ЭТАЛОН · {reference.Location.City}, {reference.Location.Region}, {reference.Date} · " +
                    $"{reference.MaximumTemperature} {reference.TemperatureUnit}, {reference.PrecipitationSum} {reference.PrecipitationUnit}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                stageError = $"Прямой ответ Open-Meteo не подтверждён. {ex.Message}";
            }
            foreach (var reply in stage.Reference)
                context.Output.WriteLine($"OPEN-METEO · прямой запрос · {reply.Uri} · HTTP {reply.StatusCode?.ToString() ?? "Н/д"}\n{reply.Body ?? reply.Error}");

            int idForConversation = await conversations.CreateConversationAsync(ct);
            var conversation = (await conversations.GetConversationAsync(idForConversation))!;
            conversation.Model = model;
            conversation.SystemPrompt = "Отвечай по-русски. Указывай фактический город, дату, оба значения с единицами и ссылку на Open-Meteo.";
            conversation.CompressionEnabled = false;
            await PublishAsync();
            try
            {
                string answer = await RunTurnAsync(stage.Input);
                if (ambiguous)
                {
                    stages[active] = stage = stage with { ClarificationAnswer = answer, ClarificationCallNumber = stage.CallNumbers.LastOrDefault() };
                    AssessClarification(stage, referenceLocations, context.HttpRequests);
                    await PublishAsync();
                    context.Output.WriteLine($"УТОЧНЕНИЕ ПОЛЬЗОВАТЕЛЯ · {Clarification}");
                    answer = await RunTurnAsync(Clarification);
                }
                stages[active] = stage = stage with { Answer = answer };
                AssessWeather(stage, context.HttpRequests, ambiguous);
                var schema = session.Probe.Tools.SingleOrDefault(tool => tool.Name == WeatherMcpServer.ToolName);
                stage.Checks.Add(new("В модельном HTTP-запросе передана обнаруженная схема get_weather_history",
                    schema != null && context.HttpRequests.FirstOrDefault(request => request.Number == stage.CallNumbers.FirstOrDefault())
                        is { } firstRequest && SentToolSchema(firstRequest.Body, schema.InputSchema)));
                var last = stage.ToolCalls.LastOrDefault();
                if (last?.Execution?.IsError == true)
                    stageError ??= $"Инструмент не получил данные Open-Meteo. {PropertyText(Structured(last), "message")}";
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                stageError ??= ex.Message;
            }
            error ??= stageError;
            stages[active] = stage = stage with { Status = stageError == null ? StageStatus.Completed : StageStatus.Failed, Error = stageError };
            foreach (var check in stage.Checks)
                context.Output.WriteLine($"ПРОВЕРКА · {(check.Passed ? "✓" : "✗")} {check.Name}");
            await PublishAsync();

            async Task<string> RunTurnAsync(string message)
            {
                var turn = await agent.RunWithToolsAsync(idForConversation, message, session, [], trace =>
                {
                    stage.ToolCalls.Add(trace);
                    context.Output.WriteLine($"MCP tools/call · {trace.Name} · {trace.ToolCallId}\nАргументы: {trace.Arguments}\nРезультат: {trace.McpResult?.GetRawText() ?? trace.Result}");
                }, ct);
                await ReadUpstreamAsync(stage);
                context.Output.WriteLine($"ОТВЕТ · {turn.Response.Content}");
                return turn.Response.Content;
            }
        }

        async Task ReadUpstreamAsync(Stage stage)
        {
            if (!File.Exists(upstreamPath)) return;
            string[] lines = (await SnapshotFile.ReadAllTextAsync(upstreamPath)).Split('\n');
            foreach (string line in lines.Skip(upstreamCount))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (JsonSerializer.Deserialize<HttpEvidence>(line, FileRunStore.Json) is not { } reply) continue;
                stage.Upstream.Add(reply);
                context.Output.WriteLine($"OPEN-METEO · запрос MCP-сервера · {reply.Uri} · HTTP {reply.StatusCode?.ToString() ?? "Н/д"}\n{reply.Body ?? reply.Error}");
            }
            upstreamCount = lines.Length - 1;
        }

        async Task PublishAsync()
        {
            var report = new Report(stages.All(stage => stage.Status == StageStatus.Completed), error, connections, stages);
            var presentation = new ExperimentPresentation { Stages = stages.Select(ToPresentation).ToList() };
            await SaveAsync("report.json", JsonSerializer.Serialize(report, FileRunStore.Json));
            await SaveAsync("experiment-view.json", JsonSerializer.Serialize(presentation, FileRunStore.Json));
            await SaveAsync("mcp-discovery.json", JsonSerializer.Serialize(connections, FileRunStore.Json));
            await SaveAsync("open-meteo-reference.json", JsonSerializer.Serialize(stages.Select(stage => new
            {
                stage.Id, stage.ReferenceWeather, stage.Reference
            }), FileRunStore.Json));
            await SaveAsync("report.md", BuildReport(report, model));
        }

        Task SaveAsync(string name, string content) =>
            SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, name), content, CancellationToken.None);
    }

    private static void AssessClarification(Stage stage, Location[] reference, IReadOnlyList<BenchmarkHttpRequest> requests)
    {
        var call = stage.ToolCalls.Count == 1 ? stage.ToolCalls[0] : null;
        var result = Structured(call);
        var candidates = Property(result, "candidates").ValueKind == JsonValueKind.Array
            ? Property(result, "candidates").EnumerateArray().Select(ParseLocation).OfType<Location>().ToArray() : [];
        string answer = stage.ClarificationAnswer ?? "";
        var referenceIds = reference.Select(location => location.Id).ToHashSet();
        stage.Checks.Add(new("MCP вернул неоднозначность и варианты из прямого ответа геокодирования", IsWeatherCall(call)
            && PropertyText(result, "status") == "ambiguous" && candidates.Length >= 2
            && candidates.Any(location => location.Id == 4250542)
            && candidates.All(location => referenceIds.Contains(location.Id))));
        stage.Checks.Add(new("Модель получила варианты с идентификатором вызова до уточнения",
            call != null && ReturnedToModel(call, requests.Where(request => request.Number <= stage.ClarificationCallNumber))));
        stage.Checks.Add(new("До уточнения MCP выполнил геокодирование, архив погоды не запрашивался",
            stage.Upstream.Count > 0 && stage.Upstream.All(reply => IsEndpoint(reply, "geocoding-api.open-meteo.com", "/v1/search"))
            && !MetricPattern.IsMatch(answer)));
        stage.Checks.Add(new("Агент показал несколько регионов и стран и попросил уточнить",
            candidates.Where(location => MentionsPlace(answer, location)).Select(location => location.Region).Distinct().Count() >= 2
            && (answer.Contains('?') || answer.Contains("уточн", StringComparison.OrdinalIgnoreCase))));
    }

    private static void AssessWeather(Stage stage, IReadOnlyList<BenchmarkHttpRequest> requests, bool ambiguous)
    {
        var call = stage.ToolCalls.Count == (ambiguous ? 2 : 1) ? stage.ToolCalls[^1] : null;
        var result = Structured(call);
        var place = ParseLocation(Property(result, "location"));
        var reference = stage.ReferenceWeather;
        stage.Checks.Add(new(ambiguous ? "После уточнения сделан MCP-вызов для Иллинойса с исходной датой"
            : "Модель выбрала инструмент MCP, город Москва и исходную дату",
            IsWeatherCall(call) && place?.Id == (ambiguous ? 4250542 : 524901)
            && PropertyText(result, "status") == "ok" && PropertyText(result, "date") == Date
            && (!ambiguous || requests.Any(request => request.Number > stage.ClarificationCallNumber
                && SentWithClarification(request.Body)))));
        stage.Checks.Add(new("Результат MCP с исходным идентификатором передан модели",
            call != null && ReturnedToModel(call, requests.Where(request => stage.CallNumbers.Contains(request.Number)))));
        stage.Checks.Add(new("В трассе сервера зафиксированы фактические ответы геокодирования и архива",
            stage.Upstream.Any(reply => IsEndpoint(reply, "geocoding-api.open-meteo.com", "/v1/search") && reply.StatusCode == 200)
            && stage.Upstream.Count(reply => IsEndpoint(reply, "archive-api.open-meteo.com", "/v1/archive") && reply.StatusCode == 200) == 1));
        stage.Checks.Add(new("Температура и осадки MCP совпадают с прямым ответом Open-Meteo",
            reference != null && ReadDecimal(result, "maximumTemperature") == reference.MaximumTemperature
            && ReadDecimal(result, "precipitationSum") == reference.PrecipitationSum
            && PropertyText(result, "temperatureUnit") == reference.TemperatureUnit
            && PropertyText(result, "precipitationUnit") == reference.PrecipitationUnit
            && PropertyText(result, "sourceUrl") == reference.SourceUrl));
        stage.Checks.Add(new("Финальный ответ содержит город, дату, оба значения с единицами и ссылку Open-Meteo",
            reference != null && AnswerMatches(stage.Answer ?? "", reference)));
    }

    private static readonly Regex MetricPattern = new(@"(?<number>[+−-]?\d+(?:[.,]\d+)?)\s*(?<unit>°\s*[CС]|мм|mm)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool AnswerMatches(string answer, WeatherReading reference)
    {
        string plain = answer.Replace("*", "").Replace("–", "-").Replace("−", "-");
        bool city = plain.Contains(reference.Location.City, StringComparison.OrdinalIgnoreCase)
            || (reference.Location.Id == 524901 && Regex.IsMatch(plain, @"\bМоскв[аеуы]\b", RegexOptions.IgnoreCase))
            || (reference.Location.Id == 4250542 && plain.Contains("Спрингфилд", StringComparison.OrdinalIgnoreCase));
        bool date = plain.Contains(Date, StringComparison.Ordinal)
            || Regex.IsMatch(plain, @"\b15(?:\s*\.\s*07\s*\.\s*2025|\s+июля\s+2025)\b", RegexOptions.IgnoreCase);
        var metrics = MetricPattern.Matches(plain).Select(match =>
        {
            string number = match.Groups["number"].Value.Replace(',', '.');
            string unit = match.Groups["unit"].Value;
            return (Value: decimal.Parse(number, CultureInfo.InvariantCulture), IsTemperature: unit.StartsWith('°'));
        }).ToArray();
        return city && date && plain.Contains(reference.SourceUrl, StringComparison.OrdinalIgnoreCase)
            && metrics.Contains((reference.MaximumTemperature, true)) && metrics.Contains((reference.PrecipitationSum, false));
    }

    private static bool MentionsPlace(string answer, Location place)
    {
        if (string.IsNullOrWhiteSpace(place.Region) || !answer.Contains(place.Region, StringComparison.OrdinalIgnoreCase)) return false;
        return !string.IsNullOrWhiteSpace(place.Country) && answer.Contains(place.Country, StringComparison.OrdinalIgnoreCase)
            || place.CountryCode == "US" && (answer.Contains("США", StringComparison.OrdinalIgnoreCase)
                || answer.Contains("Соединённые Штаты", StringComparison.OrdinalIgnoreCase)
                || answer.Contains("Соединенные Штаты", StringComparison.OrdinalIgnoreCase));
    }

    private static bool SentWithClarification(string body)
    {
        using var document = JsonDocument.Parse(body);
        var messages = Property(document.RootElement, "messages");
        if (messages.ValueKind != JsonValueKind.Array) return false;
        string[] users = messages.EnumerateArray().Where(message => PropertyText(message, "role") == "user")
            .Select(message => PropertyText(message, "content")).ToArray();
        return users.SequenceEqual([AmbiguousQuestion, Clarification]);
    }

    private static bool SentToolSchema(string body, JsonElement expected)
    {
        using var document = JsonDocument.Parse(body);
        var tools = Property(document.RootElement, "tools");
        if (tools.ValueKind != JsonValueKind.Array || tools.GetArrayLength() != 1) return false;
        var function = Property(tools[0], "function");
        return PropertyText(function, "name") == WeatherMcpServer.ToolName
            && JsonElement.DeepEquals(Property(function, "parameters"), expected);
    }

    private static bool ReturnedToModel(AgentToolCallTrace call, IEnumerable<BenchmarkHttpRequest> requests) =>
        requests.Any(request =>
        {
            using var json = JsonDocument.Parse(request.Body);
            var messages = Property(json.RootElement, "messages");
            return messages.ValueKind == JsonValueKind.Array && messages.EnumerateArray().Any(message =>
                PropertyText(message, "role") == "tool" && PropertyText(message, "tool_call_id") == call.ToolCallId
                && PropertyText(message, "content") == call.Result);
        });

    private static bool IsWeatherCall(AgentToolCallTrace? call)
    {
        if (call is not { Name: WeatherMcpServer.ToolName, Execution.IsError: false, ToolCallId.Length: > 0 }) return false;
        try
        {
            using var arguments = JsonDocument.Parse(call.Arguments);
            return PropertyText(arguments.RootElement, "date") == Date
                && PropertyText(arguments.RootElement, "city").Length > 0;
        }
        catch (JsonException) { return false; }
    }

    private static bool IsEndpoint(HttpEvidence reply, string host, string path) =>
        System.Uri.TryCreate(reply.Uri, UriKind.Absolute, out var url) && url.Scheme == "https"
        && url.Host == host && url.AbsolutePath == path;

    private static Location? ParseLocation(JsonElement value) =>
        Property(value, "id") is { ValueKind: JsonValueKind.Number } id && id.TryGetInt32(out int n)
        && ReadDecimal(value, "latitude") is { } latitude && ReadDecimal(value, "longitude") is { } longitude
        ? new(n, PropertyText(value, "city"), PropertyText(value, "region"), PropertyText(value, "country"),
            PropertyText(value, "countryCode"), (double)latitude, (double)longitude, PropertyText(value, "timezone"))
        : null;

    private static JsonElement Structured(AgentToolCallTrace? call) =>
        call?.McpResult is { } result ? Property(result, "structuredContent") : default;
    private static JsonElement Property(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;
    private static string PropertyText(JsonElement item, string name) =>
        Property(item, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() ?? "" : "";
    private static decimal? ReadDecimal(JsonElement item, string name) =>
        Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDecimal(out decimal result) ? result : null;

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

    private static ExperimentStage ToPresentation(Stage stage)
    {
        var view = new ExperimentStage
        {
            Id = stage.Id, Title = stage.Title, Description = stage.Error ?? stage.Expected,
            CallNumbers = stage.CallNumbers, Metrics = [new("Состояние этапа", StatusText(stage.Status))]
        };
        if (stage.ReferenceWeather is { } r)
            view.Metrics.Add(new("Прямой ответ Open-Meteo", $"{r.Location.City}, {r.Location.Region} · {r.Date} · " +
                $"{r.MaximumTemperature} {r.TemperatureUnit} · {r.PrecipitationSum} {r.PrecipitationUnit}"));
        if (stage.ClarificationAnswer != null) view.Changes.Add(new("Уточнение города", stage.ClarificationAnswer, Clarification));
        foreach (var call in stage.ToolCalls)
            view.Changes.Add(new($"MCP · {call.Name} · {call.ToolCallId}", call.Arguments, call.Result));
        foreach (var check in stage.Checks)
            view.Metrics.Add(new(check.Name, check.Passed ? "Пройдена" : "Не пройдена"));
        return view;
    }

    private static string BuildReport(Report report, string model)
    {
        var text = new StringBuilder($"# День 17. Первый инструмент MCP\n\nМодель — {model}. Версии сценария и оценки — {ScenarioVersion}/{ScorerVersion}.\n\n");
        text.AppendLine(report.Completed ? "Оба этапа выполнены. Результаты сверены с прямыми запросами Open-Meteo." : "Сохранены доступные результаты прогона.");
        foreach (var stage in report.Stages)
        {
            text.AppendLine($"\n## {stage.Title}\n\n{StatusText(stage.Status)}. {stage.Error}\n\n{stage.Input}");
            if (stage.ReferenceWeather is { } r)
                text.AppendLine($"\nПрямой ответ Open-Meteo — {r.Location.City}, {r.Location.Region}, {r.Date}. Максимум {r.MaximumTemperature} {r.TemperatureUnit}, осадки {r.PrecipitationSum} {r.PrecipitationUnit}.");
            if (stage.ClarificationAnswer != null)
                text.AppendLine($"\nОтвет до уточнения\n\n{stage.ClarificationAnswer}\n\nУточнение — {Clarification}");
            if (stage.Answer != null) text.AppendLine($"\nИтоговый ответ\n\n{stage.Answer}\n");
            foreach (var check in stage.Checks)
                text.AppendLine($"- {(check.Passed ? "✓" : "✗")} {check.Name}");
        }
        text.AppendLine("\nИсходные ответы сервера сохранены в open-meteo-mcp.jsonl, прямые контрольные запросы — в open-meteo-reference.json.");
        return text.ToString();
    }

    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("День 17: --provider ID --model MODEL --auto. Нужны доступ к Open-Meteo и модель с вызовом инструментов.");
        return Task.FromResult(args.Any(a => a is "--help" or "-h" or "help") ? 0 : 2);
    }

    private sealed class ObservedProvider(IAIProvider inner, Func<int, Task> onRequest) : IAIProvider
    {
        private int _request;
        public string Name => inner.Name;
        public ProviderCapabilities Capabilities => inner.Capabilities;

        public async Task<ChatResult> SendMessageAsync(ChatRequest request, CancellationToken ct = default)
        {
            await onRequest(++_request);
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
