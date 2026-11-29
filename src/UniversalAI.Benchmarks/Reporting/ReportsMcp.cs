using System.ComponentModel;
using System.IO.Pipelines;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using UniversalAI.Benchmarks.Runtime;

namespace UniversalAI.Benchmarks.Reporting;

public interface IReportRunSource
{
    Task<IReadOnlyList<ReportRun>> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

public sealed class FileReportRunSource(FileRunStore store, RunMetricsReader metrics) : IReportRunSource
{
    public async Task<IReadOnlyList<ReportRun>> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var runs = await store.ListAsync(ct);
        List<ReportRun> result = [];
        foreach (var run in runs)
        {
            if (run.Status is not (RunStatus.Completed or RunStatus.Failed or RunStatus.Cancelled or RunStatus.Interrupted) ||
                run.FinishedAt is not { } finished || finished < from || finished >= to)
                continue;

            var usage = await metrics.ReadAsync(run.Id, ct);
            if (usage.Calls < run.CompletedCalls)
                throw new InvalidDataException($"Журнал обращений прогона {run.Id} неполный.");
            result.Add(new(run.Id, run.BenchmarkId, run.Model, finished, run.Status, usage.Calls, usage.Errors));
        }
        return result;
    }
}

public sealed record ReportToolCall(string Tool, JsonElement Arguments, JsonElement? Result, string? Error);

/// <summary>Serves the scheduler's MCP tools over paired local streams.</summary>
public sealed class ReportsMcp(IReportRunSource source, ReportStore store)
{
    internal const string GetRunsTool = "get_runs";
    internal const string SaveCollectionTool = "save_collection";
    internal const string ReadRunsTool = "read_runs";
    private static readonly JsonSerializerOptions ToolJson = new(FileRunStore.Json)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public async Task<ReportsMcpSession> OpenAsync(CancellationToken ct = default)
    {
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "UniversalAI.Reports", Version = "1.0.0" },
            ToolCollection = new McpServerPrimitiveCollection<McpServerTool>
            {
                Tool(GetRunsAsync, GetRunsTool, readOnly: true),
                Tool(SaveCollectionAsync, SaveCollectionTool, readOnly: false),
                Tool(ReadRunsAsync, ReadRunsTool, readOnly: true)
            }
        };
        var requests = new Pipe();
        var responses = new Pipe();
        var server = McpServer.Create(new StreamServerTransport(requests.Reader.AsStream(), responses.Writer.AsStream(),
            options.ServerInfo.Name), options);
        var shutdown = new CancellationTokenSource();
        Task running = server.RunAsync(shutdown.Token);
        McpClient? client = null;
        try
        {
            client = await McpClient.CreateAsync(new StreamClientTransport(requests.Writer.AsStream(), responses.Reader.AsStream()),
                cancellationToken: ct);
            var discovery = await ReportsMcpSession.SendAsync(client, RequestMethods.ToolsList, null, ct);
            return new(client, server, shutdown, running, discovery);
        }
        catch
        {
            await ReportsMcpSession.CloseAsync(client, server, shutdown, running);
            throw;
        }
    }

    private static McpServerTool Tool(Delegate method, string name, bool readOnly) => McpServerTool.Create(method, new()
    {
        Name = name,
        ReadOnly = readOnly,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true,
        SerializerOptions = ToolJson
    });

    [Description("Прочитать завершённые прогоны и счётчики их обращений к модели за указанный интервал.")]
    private async Task<ReportRunSlice> GetRunsAsync([Description("Начало включительно")] DateTimeOffset from,
        [Description("Конец исключительно")] DateTimeOffset to, CancellationToken ct)
    {
        ValidatePeriod(from, to);
        try { return new(await source.ReadAsync(from, to, ct)); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or KeyNotFoundException)
        {
            throw new McpException($"Не удалось прочитать прогоны. {ex.Message}", ex);
        }
    }

    [Description("Сохранить успешный сбор вместе с его окном и наблюдениями.")]
    private async Task<CollectionSaved> SaveCollectionAsync([Description("Результат сбора")] ReportCollection collection,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ValidatePeriod(collection.From, collection.To);
        try { await store.SaveCollectionAsync(collection, ct); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new McpException($"Не удалось сохранить сбор. {ex.Message}", ex);
        }
        return new(collection.Id, collection.Runs.Count);
    }

    [Description("Прочитать сохранённые прогоны за период по времени окончания без повторного учёта RunId.")]
    private async Task<ReportRunSlice> ReadRunsAsync([Description("Начало включительно")] DateTimeOffset from,
        [Description("Конец исключительно")] DateTimeOffset to, CancellationToken ct)
    {
        ValidatePeriod(from, to);
        try { return new(await store.ReadRunsAsync(from, to, ct)); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new McpException($"Не удалось прочитать накопленные данные. {ex.Message}", ex);
        }
    }

    private static void ValidatePeriod(DateTimeOffset from, DateTimeOffset to)
    {
        if (from > to)
            throw new McpException("Начало интервала позже его конца.");
    }

    private sealed record CollectionSaved(Guid CollectionId, int Runs);
}

internal sealed record ReportRunSlice(IReadOnlyList<ReportRun> Runs);

public sealed class ReportsMcpSession : IAsyncDisposable
{
    private readonly McpClient _client;
    private readonly McpServer _server;
    private readonly CancellationTokenSource _shutdown;
    private readonly Task _running;
    private readonly List<ReportToolCall> _calls = [];
    private bool _disposed;

    internal ReportsMcpSession(McpClient client, McpServer server, CancellationTokenSource shutdown,
        Task running, JsonElement discovery)
    {
        _client = client;
        _server = server;
        _shutdown = shutdown;
        _running = running;
        Discovery = discovery;
    }

    public string? ProtocolVersion => _client.NegotiatedProtocolVersion;
    public JsonElement Discovery { get; }
    public IReadOnlyList<ReportToolCall> Calls => _calls;

    public async Task<IReadOnlyList<ReportRun>> GetRunsAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct = default) => (await CallAsync<ReportRunSlice>(ReportsMcp.GetRunsTool, new { from, to }, ct)).Runs;

    public async Task SaveCollectionAsync(ReportCollection collection, CancellationToken ct = default) =>
        _ = await CallAsync<JsonElement>(ReportsMcp.SaveCollectionTool, new { collection }, ct);

    public async Task<IReadOnlyList<ReportRun>> ReadRunsAsync(DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct = default) => (await CallAsync<ReportRunSlice>(ReportsMcp.ReadRunsTool, new { from, to }, ct)).Runs;

    private async Task<TResult> CallAsync<TResult>(string tool, object args, CancellationToken ct)
    {
        var arguments = JsonSerializer.SerializeToElement(args, FileRunStore.Json);
        JsonElement? result = null;
        string? error = null;
        try
        {
            result = await SendAsync(_client, RequestMethods.ToolsCall, new JsonObject
            {
                ["name"] = tool,
                ["arguments"] = JsonNode.Parse(arguments.GetRawText())
            }, ct);
            var reply = result.Value.Deserialize<CallToolResult>(McpJsonUtilities.DefaultOptions);
            if (reply?.IsError == true)
                throw new McpException(reply.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? $"Ошибка MCP {tool}.");
            if (reply?.StructuredContent is not { } payload)
                throw new JsonException($"MCP {tool} не вернул структурированный результат.");
            return payload.Deserialize<TResult>(FileRunStore.Json)
                ?? throw new JsonException($"MCP {tool} вернул пустые данные.");
        }
        catch (Exception ex)
        {
            error = ex.Message;
            throw;
        }
        finally
        {
            _calls.Add(new(tool, arguments, result, error));
        }
    }

    internal static async Task<JsonElement> SendAsync(McpClient client, string method, JsonObject? parameters, CancellationToken ct)
    {
        var request = new JsonRpcRequest { Id = new RequestId(Guid.NewGuid().ToString("N")), Method = method, Params = parameters };
        var reply = await client.SendRequestAsync(request, ct);
        return reply.Result is { } value ? JsonSerializer.SerializeToElement(value)
            : throw new JsonException($"MCP {method} не вернул result.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await CloseAsync(_client, _server, _shutdown, _running);
    }

    internal static async Task CloseAsync(McpClient? client, McpServer server, CancellationTokenSource shutdown, Task running)
    {
        try
        {
            shutdown.Cancel();
            if (client != null) await client.DisposeAsync();
        }
        finally
        {
            try
            {
                await server.DisposeAsync();
                await running;
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            finally { shutdown.Dispose(); }
        }
    }
}
