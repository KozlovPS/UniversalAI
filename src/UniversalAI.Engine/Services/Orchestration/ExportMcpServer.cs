using UniversalAI.Services.Mcp;

namespace UniversalAI.Services.Orchestration;

/// <summary>Uses the reference filesystem MCP server on a dedicated export root.</summary>
public sealed class ExportMcpServer(FileSystemMcpServer filesystem, string rootDirectory) : IMcpServer
{
    public const string Id = "export";
    public const string WriteTool = "write_file";
    public const string ReadTool = FileSystemMcpServer.ReadTool;

    private readonly McpExportStorage _storage = new(rootDirectory);

    public McpServerInfo ServerInfo { get; } = new(Id, "Экспорт файлов");

    public Task<McpToolSession> OpenAsync(CancellationToken cancellationToken = default) =>
        new McpToolSession(ServerInfo, [WriteTool, ReadTool], "Запись и проверочное чтение готовой сводки в папке экспорта.",
            ct => filesystem.ConnectAsync(_storage.PrepareDirectory(), ServerInfo.Name, false, ct),
            validateToolPath: ValidatePath).OpenAsync(cancellationToken);

    private void ValidatePath(string toolName, string? fileName)
    {
        string path = _storage.PathFor(fileName ?? string.Empty);
        if (toolName == WriteTool && (File.Exists(path) || Directory.Exists(path)))
            throw new ArgumentException("Файл экспорта уже существует. Для нового отчёта нужен отдельный файл.");
    }
}
