using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace UniversalAI.WeatherMcp;

internal static class WeatherServerProgram
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            var settings = ServerSettings.Parse(args);
            using var http = new HttpClient(settings.FixtureFile is { } fixture
                ? new FixtureWeatherHandler(fixture)
                : new SocketsHttpHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(8)
            };
            using var archive = new OpenMeteoClient(http, settings.TraceFile);
            var tool = new WeatherHistoryTool(archive);
            var options = new McpServerOptions
            {
                ServerInfo = new Implementation { Name = "UniversalAI.WeatherMcp", Version = "1.0.0" },
                ToolCollection = new McpServerPrimitiveCollection<McpServerTool> { tool }
            };
            await using var server = McpServer.Create(new StdioServerTransport(options), options);
            await server.RunAsync();
            return 0;
        }
        catch (Exception exception)
        {
            // stdout is reserved for MCP messages.
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }
}

internal sealed record ServerSettings(string? TraceFile, string? FixtureFile)
{
    public static ServerSettings Parse(string[] args)
    {
        string? trace = null;
        string? fixture = null;
        for (int index = 0; index < args.Length; index += 2)
        {
            if (index + 1 >= args.Length || !Path.IsPathFullyQualified(args[index + 1]))
                throw new ArgumentException("Для параметра MCP-сервера «Погода» требуется абсолютный путь.");

            string path = Path.GetFullPath(args[index + 1]);
            switch (args[index])
            {
                case "--trace-file" when trace == null:
                    trace = path;
                    break;
                case "--fixture-file" when fixture == null:
                    fixture = path;
                    break;
                default:
                    throw new ArgumentException($"Неизвестный или повторный параметр: {args[index]}.");
            }
        }
        return new(trace, fixture);
    }
}
