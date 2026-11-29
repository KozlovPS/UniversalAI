using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using UniversalAI.Benchmarks;
using UniversalAI.Benchmarks.Runtime;
using UniversalAI.Configuration;
using UniversalAI.Providers;
using UniversalAI.Providers.OpenAICompatible;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Providers;
using UniversalAI.Web.Components;

internal static class Day17Checks
{
    private const string Source = "https://open-meteo.com/en/docs/historical-weather-api";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync(string root)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "day17")).FullName;
        string fixture = Path.Combine(directory, "open-meteo-fixture.json");
        Response[] responses = CreateResponses();
        await SnapshotFile.WriteAllTextAsync(fixture, JsonSerializer.Serialize(new { responses }, WebJson));
        var fake = new ModelHandler();
        var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build();
        var services = new ServiceCollection();
        string? previous = Environment.GetEnvironmentVariable("UNIVERSALAI_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("UNIVERSALAI_DATA_DIR", directory);
            services.AddLogging().AddUniversalAI(config).AddUniversalAIBenchmarks();
        }
        finally { Environment.SetEnvironmentVariable("UNIVERSALAI_DATA_DIR", previous); }
        services.AddSingleton(new WeatherMcpServer().WithFixture(fixture));
        services.AddSingleton<IProviderFactory>(new ModelFactory(fake));
        services.AddHttpClient(Day17WeatherBenchmark.OracleClient)
            .ConfigurePrimaryHttpMessageHandler(() => new ReferenceHandler(responses));

        await using var sp = services.BuildServiceProvider();
        var runner = sp.GetRequiredService<BenchmarkRunner>();
        var store = sp.GetRequiredService<FileRunStore>();
        var run = await runner.ExecuteAsync(await runner.CreateAsync("day17", new() { ProviderId = "ollama", Model = "fake-local" }));
        var report = JsonSerializer.Deserialize<Day17WeatherBenchmark.Report>(
            await SnapshotFile.ReadAllTextAsync(await store.ArtifactPathAsync(run.Id, "report.json")), FileRunStore.Json)!;
        Check(run.Status == RunStatus.Completed && run.CompletedCalls == 6 && report.Completed && report.Stages is
            [{ Status: Day17WeatherBenchmark.StageStatus.Completed }, { Status: Day17WeatherBenchmark.StageStatus.Completed }],
            $"Day17: один RunId, два этапа, шесть запросов к тестовой модели. {report.Error}");
        var first = report.Stages[0];
        var second = report.Stages[1];
        Check(first.ToolCalls.Count == 1 && first.Checks.Count > 0 && first.Checks.All(check => check.Passed),
            "Day17: Москва, значения и единицы совпадают с прямым ответом, ссылка сохранена. " +
            string.Join(" · ", first.Checks.Where(check => !check.Passed).Select(check => check.Name)));
        Check(second.ToolCalls.Count == 2 && second.Checks.Count > 0 && second.Checks.All(check => check.Passed)
            && second.ClarificationCallNumber == 4,
            "Day17: неоднозначность, варианты, отсутствие архивного вызова до уточнения, исходная дата сохранена. " +
            string.Join(" · ", second.Checks.Where(check => !check.Passed).Select(check => check.Name)));
        Check(report.Connections.Count == 2 && report.Connections.All(c => c.Probe.Connected &&
            c.Probe.Tools.Single(tool => tool.Enabled).Name == WeatherMcpServer.ToolName),
            "Day17: настоящая сессия stdio и схема собственного инструмента");
        Check(first.Upstream.Count == 2 && second.Upstream.Count == 3 && report.Stages.All(stage => stage.Reference.Count == 2),
            "Day17: ответы MCP и прямые эталоны хранятся отдельно");
        var artifacts = await store.ArtifactsAsync(run.Id);
        var view = await ExperimentViewData.LoadAsync(store, run, artifacts, default);
        var documents = await ExperimentDocuments.LoadAsync(store, run,
            sp.GetRequiredService<BenchmarkRegistry>().Get("day17").Definition, artifacts, view, default);
        Check(documents.ReportComplete == true && documents.Outcomes.Count == 2
            && documents.Outcomes.All(result => result.Passed == result.Total)
            && documents.Materials.Assignment == CourseAssignments.Find("day17")!.Text,
            "Day17: итоговые оценки и дословное задание доступны из сохранённого прогона");
        Console.WriteLine($"Day17 offline RunId: {run.Id}; {store.GetDirectory(run.Id)}");
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
        Console.WriteLine($"OK: {message}");
    }

    private static Response[] CreateResponses()
    {
        var moscow = Place(524901, "Москва", "Москва", "Россия", "RU", 55.75204, 37.61781, "Europe/Moscow");
        var illinois = Place(4250542, "Спрингфилд", "Иллинойс", "США", "US", 39.80172, -89.64371, "America/Chicago");
        var missouri = Place(4409896, "Спрингфилд", "Миссури", "США", "US", 37.21533, -93.29824, "America/Chicago");
        return
        [
            Search("Москва", moscow),
            Search("Москва, Москва", moscow),
            Search("Спрингфилд", illinois, missouri),
            Search("Спрингфилд, Иллинойс", illinois),
            Archive("55.75204", "37.61781", "Europe/Moscow", 26.9m, 9m),
            Archive("39.80172", "-89.64371", "America/Chicago", 30.9m, 1.9m)
        ];

        static object Place(int id, string name, string region, string country, string code,
            double latitude, double longitude, string timezone) =>
            new { id, name, admin1 = region, country, country_code = code, latitude, longitude, timezone, feature_code = "PPL" };

        static Response Search(string name, params object[] results) => new(
            $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(name)}&count=20&language=ru&format=json",
            200, new { results });

        static Response Archive(string latitude, string longitude, string timezone, decimal temperature, decimal precipitation) => new(
            $"https://archive-api.open-meteo.com/v1/archive?latitude={latitude}&longitude={longitude}&start_date={Day17WeatherBenchmark.Date}&end_date={Day17WeatherBenchmark.Date}&daily=temperature_2m_max,precipitation_sum&timezone={Uri.EscapeDataString(timezone)}",
            200, new
            {
                daily_units = new { temperature_2m_max = "°C", precipitation_sum = "mm" },
                daily = new { time = new[] { Day17WeatherBenchmark.Date }, temperature_2m_max = new[] { temperature }, precipitation_sum = new[] { precipitation } }
            });
    }

    private sealed record Response(string Uri, int StatusCode, object Body);

    private sealed class ReferenceHandler(Response[] responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = responses.Single(item => new Uri(item.Uri) == request.RequestUri);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)response.StatusCode) { Content = JsonContent.Create(response.Body) });
        }
    }

    private sealed class ModelFactory(ModelHandler handler) : IProviderFactory
    {
        public IAIProvider Create(ProviderProfile profile) => new OpenAICompatibleProvider(
            new HttpClient(handler, disposeHandler: false), new OpenAICompatibleOptions
            {
                Name = "Ollama", BaseUrl = "http://127.0.0.1/v1", DefaultModel = "fake-local",
                ModelCapabilities = profile.ModelCapabilities, RequireApiKey = false
            });
    }

    private sealed class ModelHandler : HttpMessageHandler
    {
        private int _index;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var wire = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Check(wire.RootElement.GetProperty("tools").EnumerateArray().Single().GetProperty("function")
                .GetProperty("name").GetString() == WeatherMcpServer.ToolName, "Day17: в запросе видна схема инструмента «Погода»");
            int index = ++_index;
            string? answer = index switch
            {
                2 => $"Москва, 15 июля 2025: максимум 26,9 °C; осадки 9 мм. [Open-Meteo]({Source})",
                4 => "Спрингфилд, Иллинойс, США; Спрингфилд, Миссури, США. Уточните, какой город нужен?",
                6 => $"Спрингфилд, Иллинойс, 15 июля 2025: максимум 30,9 °C; осадки 1,9 мм. [Open-Meteo]({Source})",
                _ => null
            };
            if (answer == null)
            {
                object arguments = index switch
                {
                    1 => new { city = "Москва", region = "Москва", date = Day17WeatherBenchmark.Date },
                    3 => new { city = "Спрингфилд", date = Day17WeatherBenchmark.Date },
                    5 => new { city = "Спрингфилд", region = "Иллинойс", date = Day17WeatherBenchmark.Date },
                    _ => throw new InvalidOperationException($"Неожиданный запрос модели №{index}.")
                };
                return Wrap(new
                {
                    role = "assistant", content = "",
                    tool_calls = new[] { new { id = $"weather-{index}", type = "function",
                        function = new { name = WeatherMcpServer.ToolName, arguments = JsonSerializer.Serialize(arguments) } } }
                }, "tool_calls");
            }
            return Wrap(new { role = "assistant", content = answer }, "stop");
        }

        private static HttpResponseMessage Wrap(object message, string finishReason) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                choices = new[] { new { message, finish_reason = finishReason } },
                usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 }
            })
        };
    }
}
