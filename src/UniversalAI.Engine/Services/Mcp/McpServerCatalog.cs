using System.Text.Json;

namespace UniversalAI.Services.Mcp;

public sealed record McpServerInfo(string Id, string Name);

public sealed record McpToolInfo(string Name, string Description, JsonElement InputSchema, bool Enabled);

public sealed record McpServerProbe(string ServerId, string ServerName, bool Connected, string? Error,
    IReadOnlyList<McpToolInfo> Tools)
{
    public string? ProtocolVersion { get; init; }
    public string? ImplementationName { get; init; }
    public string? ImplementationVersion { get; init; }
    public IReadOnlyList<JsonElement> ListResponses { get; init; } = [];
    public IReadOnlyList<McpServerProbe> Servers { get; init; } = [];
}

public interface IMcpServer
{
    McpServerInfo ServerInfo { get; }
    Task<McpToolSession> OpenAsync(CancellationToken cancellationToken = default);
}

/// <summary>Preconfigured MCP servers visible in conversation settings.</summary>
public sealed class McpServerCatalog(IEnumerable<IMcpServer> servers)
{
    private readonly Dictionary<string, IMcpServer> _servers = servers.ToDictionary(
        server => server.ServerInfo.Id, StringComparer.Ordinal);

    public IReadOnlyList<McpServerInfo> List() => _servers.Values.Select(server => server.ServerInfo).ToList();

    public IMcpServer? Find(string? id) => id is null ? null : _servers.GetValueOrDefault(id);
}
