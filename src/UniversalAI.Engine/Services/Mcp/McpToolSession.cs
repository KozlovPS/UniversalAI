using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace UniversalAI.Services.Mcp;

/// <summary>Lives for a probe or agent operation, preserving the source MCP results.</summary>
public sealed class McpToolSession : IAsyncDisposable
{
    private static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(12);
    private readonly McpServerInfo _server;
    private readonly IReadOnlyCollection<string> _toolNames;
    private readonly Func<CancellationToken, Task<McpClient>> _connect;
    private readonly Action<string, string?>? _validateToolPath;
    private readonly Func<ValueTask>? _disposeResource;
    private readonly TimeSpan _callTimeout;
    private McpClient? _client;

    internal McpToolSession(McpServerInfo server, string toolName, string agentInstructions,
        Func<CancellationToken, Task<McpClient>> connect, Action<string?>? validateFilePath = null,
        TimeSpan? callTimeout = null) : this(server, [toolName], agentInstructions, connect, callTimeout,
            validateToolPath: validateFilePath == null ? null : (_, path) => validateFilePath(path))
    {
    }

    internal McpToolSession(McpServerInfo server, IReadOnlyCollection<string> toolNames, string agentInstructions,
        Func<CancellationToken, Task<McpClient>> connect, TimeSpan? callTimeout = null, Func<ValueTask>? disposeResource = null,
        Action<string, string?>? validateToolPath = null)
    {
        _server = server;
        _toolNames = toolNames;
        _connect = connect;
        _validateToolPath = validateToolPath;
        _disposeResource = disposeResource;
        _callTimeout = callTimeout ?? DiscoveryTimeout;
        AgentInstructions = agentInstructions;
        Probe = new(server.Id, server.Name, false, null, []);
    }

    public McpServerProbe Probe { get; private set; }
    public bool IsClosed { get; private set; }
    public int? OwnedProcessId { get; private set; }
    public bool? OwnedProcessExited { get; private set; }
    internal string AgentInstructions { get; }
    internal bool Handles(string name) => _toolNames.Contains(name, StringComparer.Ordinal);

    internal async Task<McpToolSession> OpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RefreshAsync(cancellationToken);
            return this;
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task<McpServerProbe> RefreshAsync(CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(DiscoveryTimeout);
        try
        {
            IsClosed = false;
            OwnedProcessId = null;
            OwnedProcessExited = null;
            _client ??= await _connect(deadline.Token);
            List<JsonElement> pages = [];
            List<McpToolInfo> tools = [];
            HashSet<string> cursors = new(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                JsonElement page = await SendAsync(RequestMethods.ToolsList,
                    cursor == null ? null : new JsonObject { ["cursor"] = cursor }, deadline.Token);
                pages.Add(page);
                var result = page.Deserialize<ListToolsResult>(McpJsonUtilities.DefaultOptions)
                    ?? throw new JsonException("MCP-сервер вернул пустой список инструментов.");
                foreach (Tool tool in result.Tools)
                {
                    tools.Add(new(tool.Name, tool.Description ?? string.Empty, tool.InputSchema, Handles(tool.Name)));
                }
                cursor = result.NextCursor;
                if (cursor != null && !cursors.Add(cursor))
                    throw new McpException("MCP-сервер повторил курсор списка инструментов.");
            } while (cursor != null);

            Probe = new(_server.Id, _server.Name, true, null, tools)
            {
                ProtocolVersion = _client.NegotiatedProtocolVersion,
                ImplementationName = _client.ServerInfo?.Name,
                ImplementationVersion = _client.ServerInfo?.Version,
                ListResponses = pages
            };
        }
        catch (Exception e) when (IsMcpFailure(e, cancellationToken))
        {
            if (e is ClientTransportClosedException closed) RecordTransportCompletion(closed.Details);
            Probe = Unavailable(e);
            await DisposeAsync();
        }
        return Probe;
    }

    internal async Task<McpToolResult> CallAsync(string name, string argumentJson, CancellationToken ct)
    {
        if (!Probe.Connected)
            return McpToolResult.Failed(Probe.Error ?? $"Подключение к серверу «{_server.Name}» отсутствует.");
        if (!Probe.Tools.Any(tool => tool.Enabled && tool.Name == name))
            return McpToolResult.Failed($"Сервер «{_server.Name}» не предоставляет инструмент {name} агенту.");

        string? relativePath = null;
        JsonObject arguments;
        try
        {
            arguments = JsonNode.Parse(argumentJson) as JsonObject ?? throw new JsonException("Требуется JSON-объект.");
            if (_validateToolPath != null)
            {
                relativePath = arguments["path"]?.GetValue<string>();
                _validateToolPath(name, relativePath);
            }
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return McpToolResult.Failed(e.Message, relativePath);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_callTimeout);
        try
        {
            JsonElement raw = await SendAsync(RequestMethods.ToolsCall, new JsonObject
            {
                ["name"] = name,
                ["arguments"] = arguments
            }, deadline.Token);
            var result = raw.Deserialize<CallToolResult>(McpJsonUtilities.DefaultOptions)
                ?? throw new JsonException("MCP-сервер вернул пустой результат вызова.");
            return new(raw.GetRawText(), relativePath, result.IsError == true, raw);
        }
        catch (McpProtocolException e)
        {
            return McpToolResult.Failed(e.Message, relativePath);
        }
        catch (Exception e) when (IsMcpFailure(e, ct))
        {
            Probe = Unavailable(e);
            await DisposeAsync();
            return McpToolResult.Failed(Probe.Error!, relativePath);
        }
    }

    private async Task<JsonElement> SendAsync(string method, JsonObject? parameters, CancellationToken ct)
    {
        var request = new JsonRpcRequest { Id = new RequestId(Guid.NewGuid().ToString("N")), Method = method, Params = parameters };
        JsonRpcResponse response = await _client!.SendRequestAsync(request, ct);
        return response.Result is { } result ? JsonSerializer.SerializeToElement(result)
            : throw new JsonException($"В ответе MCP на {method} отсутствует result.");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_client is { } client)
            {
                _client = null;
                await client.DisposeAsync();
                RecordTransportCompletion(await client.Completion);
            }
        }
        finally
        {
            if (_disposeResource is not null) await _disposeResource();
        }
        IsClosed = true;
    }

    private void RecordTransportCompletion(ClientCompletionDetails details)
    {
        if (details is not StdioClientCompletionDetails { ProcessId: { } processId } stdio) return;
        OwnedProcessId = processId;
        OwnedProcessExited = stdio.ExitCode.HasValue;
    }

    private static bool IsMcpFailure(Exception error, CancellationToken caller) => !caller.IsCancellationRequested &&
        error is McpException or IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or JsonException or OperationCanceledException;

    private McpServerProbe Unavailable(Exception error) => new(_server.Id, _server.Name, false,
        error is OperationCanceledException ? $"Истекло время ожидания MCP-сервера «{_server.Name}»." : error.Message, []);
}

internal sealed record McpToolResult(string Content, string? Path, bool IsError, JsonElement? Raw)
{
    public static McpToolResult Failed(string error, string? path = null) => new(JsonSerializer.Serialize(new { error }), path, true, null);
}
