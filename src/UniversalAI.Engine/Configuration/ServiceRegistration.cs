using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using UniversalAI.Data;
using UniversalAI.Services;
using UniversalAI.Services.Agents;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Providers;

namespace UniversalAI.Configuration;

public static class ServiceRegistration
{
    public static IServiceCollection AddUniversalAI(this IServiceCollection services, IConfiguration configuration)
    {
        var paths = new AppPaths(configuration);
        paths.EnsureCreated();
        services.AddSingleton(paths);
        services.AddSingleton(new ProviderCatalog(configuration));
        services.AddHttpClient("ai", client => client.Timeout = TimeSpan.FromSeconds(configuration.GetValue("Providers:TimeoutSeconds", 180)));
        services.AddSingleton<IProviderFactory, ProviderFactory>();
        services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(new SqliteConnectionStringBuilder
        {
            DataSource = paths.Database, ForeignKeys = true, DefaultTimeout = 30
        }.ToString()));
        services.AddScoped<ConversationService>();
        services.AddScoped<IContextMemoryStore>(sp => sp.GetRequiredService<ConversationService>());
        services.AddScoped<ProviderConnectionService>();
        services.AddScoped<ProviderManager>();
        services.AddScoped<IProviderResolver>(sp => sp.GetRequiredService<ProviderManager>());
        services.AddScoped<ContextCompressionService>();
        services.AddSingleton<AgentToolRegistry>();
        services.AddSingleton(new FileSystemMcpServer(configuration["Mcp:Filesystem:Root"] ?? Path.Combine(paths.Root, "mcp", "filesystem"),
            configuration["Mcp:Filesystem:ServerEntry"], configuration["Mcp:Filesystem:Node"]));
        services.AddSingleton(new WeatherMcpServer(configuration["Mcp:Weather:ServerAssembly"], configuration["Mcp:Weather:Dotnet"]));
        services.AddSingleton<IMcpServer>(sp => sp.GetRequiredService<FileSystemMcpServer>());
        services.AddSingleton<IMcpServer>(sp => sp.GetRequiredService<WeatherMcpServer>());
        services.AddSingleton<McpServerCatalog>();
        services.AddScoped<IAgent, ToolCallingAgent>();
        services.AddScoped<IAgent, DirectChatAgent>();
        services.AddScoped<TaskWorkflowAgent>();
        services.AddScoped<InvariantAgent>();
        services.AddScoped<EvolvingMemoryAgent>();
        services.AddScoped<IAgent>(sp => sp.GetRequiredService<EvolvingMemoryAgent>());
        services.AddScoped<IAgent>(sp => sp.GetRequiredService<InvariantAgent>());
        services.AddScoped<IAgent>(sp => sp.GetRequiredService<TaskWorkflowAgent>());
        services.AddScoped<ChatService>();
        services.AddScoped<AgentRegistry>();
        services.AddSingleton<ConversationGate>();
        services.AddSingleton<WorkspaceService>();
        services.AddSingleton<IWorkspaceClient>(sp => sp.GetRequiredService<WorkspaceService>());
        return services;
    }

    public static async Task InitializeUniversalAIAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await DatabaseInitializer.InitializeAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
    }
}
