using System.IO.Pipelines;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UniversalAI.Services.Mcp;

internal static class LocalMcpSession
{
    public static Task<McpToolSession> OpenAsync(McpServerInfo server, string implementation, IReadOnlyCollection<string> toolNames,
        string instructions, Func<McpServerPrimitiveCollection<McpServerTool>> createTools, CancellationToken ct)
    {
        LocalConnection? connection = null;
        return new McpToolSession(server, toolNames, instructions, token =>
        {
            var options = new McpServerOptions
            {
                ServerInfo = new Implementation { Name = implementation, Version = "1.0.0" },
                ToolCollection = createTools()
            };
            connection = new LocalConnection(options);
            return connection.ConnectAsync(token);
        }, disposeResource: async () =>
        {
            if (connection is not { } opened) return;
            connection = null;
            await opened.DisposeAsync();
        }).OpenAsync(ct);
    }

    public static McpServerTool Tool(Delegate method, string name, JsonSerializerOptions json, bool readOnly = true) =>
        McpServerTool.Create(method, new()
        {
            Name = name,
            ReadOnly = readOnly,
            Destructive = false,
            Idempotent = readOnly,
            OpenWorld = false,
            UseStructuredContent = true,
            SerializerOptions = json
        });

    private sealed class LocalConnection : IAsyncDisposable
    {
        private readonly Pipe _requests = new();
        private readonly Pipe _responses = new();
        private readonly CancellationTokenSource _shutdown = new();
        private readonly McpServer _server;
        private readonly Task _running;

        public LocalConnection(McpServerOptions options)
        {
            _server = McpServer.Create(new StreamServerTransport(_requests.Reader.AsStream(), _responses.Writer.AsStream(),
                options.ServerInfo!.Name), options);
            _running = _server.RunAsync(_shutdown.Token);
        }

        public Task<McpClient> ConnectAsync(CancellationToken ct) => McpClient.CreateAsync(
            new StreamClientTransport(_requests.Writer.AsStream(), _responses.Reader.AsStream()), cancellationToken: ct);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _shutdown.CancelAsync();
                await _server.DisposeAsync();
                await _running;
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
            finally { _shutdown.Dispose(); }
        }
    }
}
