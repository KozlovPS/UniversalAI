using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using UniversalAI.Services.Mcp;

namespace UniversalAI.Services.Orchestration;

internal sealed class McpOrchestrationSessions
{
    private readonly Connection[] _connections;

    public McpOrchestrationSessions(IEnumerable<IMcpServer> servers) =>
        _connections = servers.Select(server => new Connection(server)).ToArray();

    public IReadOnlyList<McpOrchestrationConnection> Evidence => _connections.Select(connection => connection.Snapshot).ToArray();

    public McpToolSession? FindSession(string id) => _connections.FirstOrDefault(connection => connection.Server.ServerInfo.Id == id)?.Session;

    public McpServerProbe? FindProbe(string id) => _connections.FirstOrDefault(connection => connection.Server.ServerInfo.Id == id)?.Snapshot.Probe;

    public async Task OpenAsync(Func<McpOrchestrationConnection, Task>? onConnection, CancellationToken ct)
    {
        await Task.WhenAll(_connections.Select(connection => connection.OpenAsync(ct)));
        ct.ThrowIfCancellationRequested();
        await NotifyAsync(onConnection);
    }

    public async Task CloseAsync(Func<McpOrchestrationConnection, Task>? onConnection)
    {
        await Task.WhenAll(_connections.Select(connection => connection.CloseAsync()));
        await NotifyAsync(onConnection);
    }

    private async Task NotifyAsync(Func<McpOrchestrationConnection, Task>? onConnection)
    {
        if (onConnection == null) return;
        foreach (var connection in _connections)
            await onConnection(connection.Snapshot);
    }

    private sealed class Connection(IMcpServer server)
    {
        private readonly McpServerInfo _serverInfo = server.ServerInfo;
        public IMcpServer Server => server;
        public McpToolSession? Session { get; private set; }
        public McpOrchestrationConnection Snapshot { get; private set; } = new(new(server.ServerInfo.Id,
            server.ServerInfo.Name, false, "Подключение ещё не установлено.", []));

        public async Task OpenAsync(CancellationToken ct)
        {
            try
            {
                Session = await server.OpenAsync(ct);
                Snapshot = new(Session.Probe, OwnedProcessId: Session.OwnedProcessId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Snapshot = new(Unavailable("Подключение отменено."));
                throw;
            }
            catch (Exception error) when (error is McpException or IOException or Win32Exception or
                UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException or OperationCanceledException)
            {
                Snapshot = new(Unavailable(error.Message));
            }
        }

        public async Task CloseAsync()
        {
            if (Session is not { } session) return;

            string? error = null;
            try { await session.DisposeAsync(); }
            catch (Exception exception) { error = exception.Message; }
            finally
            {
                Snapshot = Snapshot with
                {
                    Closed = error == null && session.IsClosed,
                    CloseError = error,
                    OwnedProcessId = session.OwnedProcessId,
                    OwnedProcessExited = session.OwnedProcessExited
                };
                Session = null;
            }
        }

        private McpServerProbe Unavailable(string reason) => new(_serverInfo.Id, _serverInfo.Name, false, reason, []);
    }
}
