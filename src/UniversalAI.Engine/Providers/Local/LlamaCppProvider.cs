using UniversalAI.Core;
using UniversalAI.Core.Capabilities;
using UniversalAI.Providers.OpenAICompatible;
using UniversalAI.Services.Providers;

namespace UniversalAI.Providers.Local;

/// <summary>The saved profile needs no external daemon. Each request owns its local model process.</summary>
public sealed class LlamaCppProvider(ProviderProfile profile, SemaphoreSlim slot) : IAIProvider
{
    public const string ProviderType = "llama.cpp";
    public const int ContextWindow = 8192;
    public string ModelId => profile.DefaultModel;
    public string Name => profile.Name;
    public ProviderCapabilities Capabilities { get; } = new()
    {
        SupportsTemperature = true, SupportsTopP = true, SupportsMaxTokens = true,
        SupportsFrequencyPenalty = true, SupportsPresencePenalty = true, SupportsSeed = true,
        SupportsJsonSchema = true, SupportsStopSequence = true, SupportsFunctionCalling = profile.SupportsTools
    };

    public async Task<ChatResult> SendMessageAsync(ChatRequest request, CancellationToken cancellationToken = default)
    {
        profile.ResolveModel(string.IsNullOrWhiteSpace(request.Model) ? null : request.Model);
        await slot.WaitAsync(cancellationToken);
        try
        {
            var files = LlamaRuntimeFiles.Find();
            await using var runner = await LlamaServerProcess.StartAsync(files.Executable, files.Weights(ModelId), ContextWindow, cancellationToken, stopWithParent: true);
            var provider = ForServer(runner, Name, profile.SupportsTools, profile.ModelCapabilities);
            return await provider.SendMessageAsync(request, cancellationToken);
        }
        finally { slot.Release(); }
    }

    public static IAIProvider ForServer(LlamaServerProcess runner, string name, bool supportsTools = false, ModelCapabilities? capabilities = null) =>
        new OpenAICompatibleProvider(runner.Client, new OpenAICompatibleOptions
        {
            Name = name, BaseUrl = new Uri(runner.Client.BaseAddress!, "v1").AbsoluteUri, DefaultModel = runner.Model,
            SupportsTools = supportsTools, RequireApiKey = false, ApiKeyEnvironmentVariable = "",
            ModelCapabilities = capabilities ?? new ModelCapabilities()
        });

    public IAsyncEnumerable<string> StreamMessageAsync(ChatRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Потоковая выдача для {Name} отключена.");
}
