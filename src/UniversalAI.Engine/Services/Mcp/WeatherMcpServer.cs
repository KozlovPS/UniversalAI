using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using ModelContextProtocol.Client;

namespace UniversalAI.Services.Mcp;

/// <summary>Starts the local .NET MCP server for the Open-Meteo tool.</summary>
public sealed class WeatherMcpServer(string? serverAssembly = null, string? dotnetExecutable = null) : IMcpServer
{
    public const string Id = "weather";
    public const string Name = "Погода";
    public const string ToolName = "get_weather_history";
    public static McpServerInfo Info { get; } = new(Id, Name);
    McpServerInfo IMcpServer.ServerInfo => Info;

    private const string AgentInstructions = """
        Для исторической погоды используй get_weather_history. Инструменту нужны город и одна прошедшая дата в формате yyyy-MM-dd.
        Если пользователь ещё не указал дату запроса, спроси дату и пока не вызывай get_weather_history.
        При status=ambiguous покажи варианты с регионами и странами из результата и попроси уточнить город.
        Дождись новой реплики пользователя. При уточнении города используй исходную дату из предыдущих сообщений
        или результата инструмента, если пользователь не изменил её. Передай указанные регион и страну в отдельных параметрах.
        При status=ok сообщи город, дату, максимальную температуру и количество осадков с единицами из результата.
        Укажи источник ссылкой [Open-Meteo](URL из sourceUrl). Если API или данные недоступны, сообщи фактическую причину.
        Не выдумывай погодные данные и не подменяй запрошенную дату.
        """;

    private string? TraceFile { get; init; }
    private string? FixtureFile { get; init; }

    public WeatherMcpServer ForTrace(string file) => new(serverAssembly, dotnetExecutable)
    {
        TraceFile = Path.GetFullPath(file), FixtureFile = FixtureFile
    };

    public WeatherMcpServer WithFixture(string file) => new(serverAssembly, dotnetExecutable)
    {
        TraceFile = TraceFile, FixtureFile = Path.GetFullPath(file)
    };

    public Task<McpToolSession> OpenAsync(CancellationToken cancellationToken = default) =>
        new McpToolSession(Info, ToolName, WithCurrentDate(), ConnectAsync, callTimeout: TimeSpan.FromSeconds(35))
            .OpenAsync(cancellationToken);

    private static string WithCurrentDate()
    {
        string todayUtc = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $"{AgentInstructions}\nТекущая дата по UTC — {todayUtc}. " +
            "Если город и прошедшая дата указаны, вызови get_weather_history: доступность архивных данных проверяет инструмент.";
    }

    private Task<McpClient> ConnectAsync(CancellationToken ct)
    {
        string assembly = Path.GetFullPath(serverAssembly ?? Path.Combine(AppContext.BaseDirectory, "UniversalAI.WeatherMcp.dll"));
        if (!File.Exists(assembly))
            throw new FileNotFoundException("Не найдена сборка MCP-сервера «Погода». Соберите UniversalAI.WeatherMcp или задайте путь в Mcp:Weather:ServerAssembly.");

        List<string> arguments = [assembly];
        if (TraceFile != null) arguments.AddRange(["--trace-file", TraceFile]);
        if (FixtureFile != null) arguments.AddRange(["--fixture-file", FixtureFile]);

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = Name,
            Command = ResolveDotnet(),
            Arguments = arguments,
            WorkingDirectory = Path.GetDirectoryName(assembly)!,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
            ShutdownTimeout = TimeSpan.FromSeconds(2)
        });
        return McpClient.CreateAsync(transport, cancellationToken: ct);
    }

    private string ResolveDotnet()
    {
        if (!string.IsNullOrWhiteSpace(dotnetExecutable))
        {
            string executable = Path.GetFullPath(dotnetExecutable);
            if (!File.Exists(executable))
                throw new FileNotFoundException("Исполняемый файл .NET не найден по настройке Mcp:Weather:Dotnet.");
            return executable;
        }

        string name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (Environment.ProcessPath is { } current &&
            string.Equals(Path.GetFileName(current), name, StringComparison.OrdinalIgnoreCase))
        {
            return current;
        }

        // The installed shared runtime lives under <dotnet>/shared/Microsoft.NETCore.App/<version>.
        string dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", name));
        if (File.Exists(dotnet)) return dotnet;
        throw new FileNotFoundException("Не найден исполняемый файл .NET для MCP-сервера «Погода». Укажите путь в Mcp:Weather:Dotnet.");
    }

    internal static bool IsAmbiguousResult(JsonElement? result) =>
        result is { ValueKind: JsonValueKind.Object } root &&
        root.TryGetProperty("structuredContent", out var structured) &&
        structured.ValueKind == JsonValueKind.Object &&
        structured.TryGetProperty("status", out var status) &&
        status.ValueKind == JsonValueKind.String && status.GetString() == "ambiguous";
}
