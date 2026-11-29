using System.Net;
using System.Text;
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

internal static class Day16Checks
{
    public static async Task RunAsync(string root)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "day16")).FullName;
        await using var blocked = Services(Path.Combine(directory, "unavailable"),
            Path.Combine(directory, "missing-entry.js"), new ModelHandler());
        var unavailable = await RunAsync(blocked);
        Check(unavailable.Run.Status == RunStatus.Failed && unavailable.Run.CompletedCalls == 0 &&
            unavailable.Report is { Completed: false, Error.Length: > 0 } &&
            unavailable.Report.Stages is [ { Status: Day16McpBenchmark.StageStatus.Failed }, { Status: Day16McpBenchmark.StageStatus.Skipped, Error.Length: > 0 } ],
            "Day16: при недоступном MCP оба этапа доступны в записи, причина пропуска сохранена, модель не вызвана");

        string? entry = Environment.GetEnvironmentVariable("UNIVERSALAI_MCP_FILESYSTEM_SERVER_ENTRY");
        string transport = "сторонний filesystem";
        if (string.IsNullOrWhiteSpace(entry))
        {
            entry = Path.Combine(directory, "tools-test-server.mjs");
            await File.WriteAllTextAsync(entry, TestServer);
            transport = "контрольный stdio-сервер";
        }

        using var missingNodeModel = new ModelHandler();
        string executable = OperatingSystem.IsWindows() ? "node.exe" : "node";
        string missingNode = Path.Combine(directory, "absent-runtime", executable);
        await using var noNodeServices = Services(Path.Combine(directory, "missing-node"), entry, missingNodeModel, missingNode);
        var noNode = await RunAsync(noNodeServices);
        Check(noNode.Run.Status == RunStatus.Failed && noNode.Run.CompletedCalls == 0 && missingNodeModel.Bodies.Count == 0 &&
            noNode.Report is { Completed: false } && IsNodeMissing(noNode.Report.Error) &&
            noNode.Report.Stages is
            [
                { Status: Day16McpBenchmark.StageStatus.Failed, Error: var firstError },
                { Status: Day16McpBenchmark.StageStatus.Skipped, Error: var secondError }
            ] &&
            noNode.Report.Error == firstError && firstError == secondError,
            "Day16: отсутствующий настроенный Node.js даёт понятную причину в обоих этапах без запросов к модели");

        string? node = FindNode();
        bool localRuntime = await CheckWithoutPathAsync(directory, entry);
        if (node == null && !localRuntime)
        {
            Console.WriteLine("Day16: интеграция stdio пропущена, Node.js не найден.");
            return;
        }

        using var model = new ModelHandler();
        await using var services = Services(Path.Combine(directory, "connected"), entry, model, node);
        var checkedRun = await RunAsync(services);
        var report = checkedRun.Report;
        Check(checkedRun.Run.Status == RunStatus.Completed && checkedRun.Run.CompletedCalls == 5 &&
            report.Completed && report.Stages[0].Checks.Count == 4 && report.Stages[1].Checks.Count == 6 &&
            report.Stages.SelectMany(s => s.Checks).All(c => c.Passed),
            $"Day16: {transport}, пять запросов к fake LLM через production HTTP, все 10 проверок пройдены");
        Check(report.Connections.Count == 2 && report.Connections.All(c => c.Probe.Connected && c.Probe.ListResponses.Count > 0 &&
            c.Probe.Tools.Single(t => t.Enabled).Name == "read_text_file"),
            "Day16: живое MCP-соединение обнаруживает каталог, агенту разрешено только read_text_file");
        Check(report.Stages[0].CallNumbers.SequenceEqual([1, 2]) && report.Stages[1].CallNumbers.SequenceEqual([3, 4, 5]) &&
            report.Stages[1].ToolCalls.Select(t => t.Name).SequenceEqual(["read_text_file", "calculate"]) &&
            report.Stages[1].ToolCalls.Select(t => t.ToolCallId).SequenceEqual(["read-id", "calc-id"]),
            "Day16: независимые этапы, правильный порядок инструментов и сохранённые идентификаторы");
        var store = services.GetRequiredService<FileRunStore>();
        var httpBodies = (await File.ReadAllLinesAsync(await store.ArtifactPathAsync(checkedRun.Run.Id, "http-requests.jsonl")))
            .Select(line => JsonSerializer.Deserialize<BenchmarkHttpRequest>(line, FileRunStore.Json)!).ToList();
        Check(httpBodies.Select(x => x.Number).SequenceEqual([1, 2, 3, 4, 5]) &&
            httpBodies.Select(x => x.Body).SequenceEqual(model.Bodies) &&
            httpBodies.All(x => !x.Body.Contains("max_tokens") && !x.Body.Contains("max_completion_tokens")),
            "Day16: сохранённые HTTP-тела дословно совпадают с телами запросов транспорта, лимитов ответа нет");

        var artifacts = await store.ArtifactsAsync(checkedRun.Run.Id);
        var view = await ExperimentViewData.LoadAsync(store, checkedRun.Run, artifacts, default);
        var docs = await ExperimentDocuments.LoadAsync(store, checkedRun.Run,
            services.GetRequiredService<BenchmarkRegistry>().Get("day16").Definition, artifacts, view, default);
        Check(view.Steps.Select(s => s.Id).SequenceEqual(["external-read", "mixed-tools"]) && docs.ReportComplete == true &&
            docs.Outcomes.Select(o => o.Passed).SequenceEqual([4, 6]) &&
            docs.Materials.Assignment == CourseAssignments.Find("day16")!.Text,
            "Day16: веб читает запись обоих этапов, сохранённые оценки и полное задание");

        model.FailFirst = true;
        var degraded = await RunAsync(services);
        Check(degraded.Run.Status == RunStatus.Failed && degraded.Run.CompletedCalls == 4 &&
            degraded.Report.Stages[0] is { Status: Day16McpBenchmark.StageStatus.Failed, Error.Length: > 0 } &&
            degraded.Report.Stages[1] is { Status: Day16McpBenchmark.StageStatus.Completed } &&
            degraded.Report.Stages[1].Checks.All(c => c.Passed),
            "Day16: ошибка API на первом этапе сохраняется, доступный MCP выполняет второй этап");

        model.FailFirst = false;
        model.AnswerWithoutReading = true;
        var unsupported = await RunAsync(services);
        Check(unsupported.Run.Status == RunStatus.Completed && unsupported.Report.Completed &&
            unsupported.Report.Stages[0].ToolCalls.Count == 0 &&
            unsupported.Report.Stages[0].Checks.Any(c => !c.Passed) &&
            unsupported.Report.Stages[1].Checks.All(c => c.Passed),
            "Day16: правдоподобный ответ без чтения не проходит проверку, второй этап выполняется");
        Console.WriteLine($"Day16 offline RunId: {checkedRun.Run.Id}; {store.GetDirectory(checkedRun.Run.Id)}");
    }

    private static ServiceProvider Services(string directory, string entry, ModelHandler model, string? node = null)
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["DataDir"] = directory })
            .Build();
        // AppPaths honors the environment variable before the local settings file.
        string? previous = Environment.GetEnvironmentVariable("UNIVERSALAI_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("UNIVERSALAI_DATA_DIR", directory);
            var services = new ServiceCollection().AddLogging().AddUniversalAI(config).AddUniversalAIBenchmarks();
            services.AddSingleton(new FileSystemMcpServer(Path.Combine(directory, "chat-files"), entry, node));
            services.AddSingleton<IProviderFactory>(new ModelFactory(model));
            return services.BuildServiceProvider();
        }
        finally { Environment.SetEnvironmentVariable("UNIVERSALAI_DATA_DIR", previous); }
    }

    private static async Task<(BenchmarkRun Run, Day16McpBenchmark.Report Report)> RunAsync(ServiceProvider services)
    {
        var runner = services.GetRequiredService<BenchmarkRunner>();
        var run = await runner.ExecuteAsync(await runner.CreateAsync("day16", new() { ProviderId = "ollama", Model = "fake-local" }));
        var store = services.GetRequiredService<FileRunStore>();
        string body = await File.ReadAllTextAsync(await store.ArtifactPathAsync(run.Id, "report.json"));
        return (run, JsonSerializer.Deserialize<Day16McpBenchmark.Report>(body, FileRunStore.Json)!);
    }

    private static string? FindNode() => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(directory => Path.Combine(directory.Trim('"'), OperatingSystem.IsWindows() ? "node.exe" : "node"))
        .FirstOrDefault(File.Exists);

    private static async Task<bool> CheckWithoutPathAsync(string directory, string entry)
    {
        string? original = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", null);
            var server = new FileSystemMcpServer(Path.Combine(directory, "without-path"), entry);
            await using var session = await server.OpenAsync();
            var probe = session.Probe;
            bool localNodeExists = OperatingSystem.IsWindows() &&
                File.Exists(Path.Combine(Environment.CurrentDirectory, ".local", "mcp-runtime", "node.exe"));
            Check(probe.Connected
                    ? probe.Tools.Any(tool => tool is { Name: "read_text_file", Enabled: true })
                    : !localNodeExists && IsNodeMissing(probe.Error),
                "Day16: без PATH MCP использует доступный Node.js или сообщает, как указать путь к нему");
            return probe.Connected;
        }
        finally { Environment.SetEnvironmentVariable("PATH", original); }
    }

    private static bool IsNodeMissing(string? error) =>
        error?.Contains("Node.js", StringComparison.OrdinalIgnoreCase) == true &&
        error.Contains("Mcp:Filesystem:Node", StringComparison.OrdinalIgnoreCase) &&
        !error.Contains("stderr tail", StringComparison.OrdinalIgnoreCase) &&
        !error.Contains('\uFFFD');

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine($"OK: {message}");
    }

    private sealed class ModelFactory(ModelHandler model) : IProviderFactory
    {
        public IAIProvider Create(ProviderProfile profile) => new OpenAICompatibleProvider(
            new HttpClient(model, disposeHandler: false), new OpenAICompatibleOptions
            {
                Name = "Ollama",
                BaseUrl = "http://localhost/v1",
                DefaultModel = "fake-local",
                ModelCapabilities = profile.ModelCapabilities,
                RequireApiKey = false
            });
    }

    private sealed class ModelHandler : HttpMessageHandler
    {
        public bool FailFirst { get; set; }
        public bool AnswerWithoutReading { get; set; }
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            using var document = JsonDocument.Parse(body);
            var messages = document.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            string? question = messages.Single(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString();
            bool mixed = question == Day16McpBenchmark.MixedQuestion;
            if (!mixed && FailFirst)
                return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("контрольный сбой API") };
            var toolOutputs = messages.Where(m => m.GetProperty("role").GetString() == "tool").ToArray();
            object message;
            string finish = "stop";
            if (!mixed && AnswerWithoutReading)
            {
                message = new { role = "assistant", content = "Всего: 12\nС ошибкой: 3" };
            }
            else if (toolOutputs.Length == 0)
            {
                finish = "tool_calls";
                message = Tool("read-id", "read_text_file", "{\"path\":\"statistics.json\"}");
            }
            else if (mixed && toolOutputs.Length == 1)
            {
                finish = "tool_calls";
                string payload = toolOutputs[0].GetProperty("content").GetString()!;
                using var toolContent = JsonDocument.Parse(payload);
                string file = toolContent.RootElement.GetProperty("content")[0].GetProperty("text").GetString()!;
                using var stats = JsonDocument.Parse(file);
                int total = stats.RootElement.GetProperty("model_calls").GetInt32();
                int errors = stats.RootElement.GetProperty("failed_model_calls").GetInt32();
                message = Tool("calc-id", "calculate", JsonSerializer.Serialize(new { expression = $"{errors} / {total} * 100" }));
            }
            else
            {
                message = new { role = "assistant", content = mixed ? "25 %" : "Всего: 12\nС ошибкой: 3" };
            }
            string response = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message, finish_reason = finish } },
                usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }

        private static object Tool(string id, string name, string arguments) =>
            new { role = "assistant", content = "", tool_calls = new[] { new { id, type = "function", function = new { name, arguments } } } };
    }

    private const string TestServer = """
        import { readFile } from 'node:fs/promises';
        import { createInterface } from 'node:readline';
        const messages = createInterface({ input: process.stdin });
        for await (const line of messages) {
            const request = JSON.parse(line);
            if (request.id === undefined) continue;
            let result;
            switch (request.method) {
                case 'initialize':
                    result = {
                        protocolVersion: request.params.protocolVersion,
                        capabilities: { tools: {} },
                        serverInfo: { name: 'UniversalAI MCP fixture', version: '1' }
                    };
                    break;
                case 'tools/list':
                    result = { tools: [
                        { name: 'read_text_file', description: 'Read the statistics file.',
                          inputSchema: { type: 'object', properties: { path: { type: 'string' } }, required: ['path'] } },
                        { name: 'list_directory', inputSchema: { type: 'object' } }
                    ] };
                    break;
                case 'tools/call': {
                    if (request.params.name !== 'read_text_file' || request.params.arguments.path !== 'statistics.json')
                        throw new Error('Unexpected test tool or path.');
                    const text = await readFile('statistics.json', 'utf8');
                    result = { content: [{ type: 'text', text }], structuredContent: { content: text } };
                    break;
                }
            }
            console.log(JSON.stringify({ jsonrpc: '2.0', id: request.id, result }));
        }
        """;
}
