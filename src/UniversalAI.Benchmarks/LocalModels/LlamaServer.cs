using System.Diagnostics;
using System.Text;
using System.Text.Json;
using UniversalAI.Core;
using UniversalAI.Core.Capabilities;
using UniversalAI.Providers;
using UniversalAI.Providers.Local;

namespace UniversalAI.Benchmarks.LocalModels;

/// <summary>Collects native llama.cpp timings and samples the runner's working set for day 26.</summary>
internal sealed class LlamaServer(LlamaServerProcess process) : IAIProvider, IAsyncDisposable
{
    public string Name => "llama.cpp";
    public string Model => process.Model;
    public long ModelBytes => process.ModelBytes;
    public int Window => process.Window;
    public ProviderCapabilities Capabilities { get; } = new() { SupportsTemperature = true };
    public double StartupMs => process.StartupMs;
    public double RequestMs { get; private set; }
    public long PeakRamBytes { get; private set; }
    public string RawResponse { get; private set; } = "";
    public int HttpStatus { get; private set; }

    public static async Task<LlamaServer> StartAsync(string executable, FileInfo weights, int window, CancellationToken ct) =>
        new(await LlamaServerProcess.StartAsync(executable, weights, window, ct));

    public async Task<ChatResult> SendMessageAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        string body = JsonSerializer.Serialize(new { model = request.Model, messages = request.Messages,
            temperature = request.Temperature, cache_prompt = false, stream = false });
        request.ObserveHttpBody?.Invoke(body);
        RawResponse = "";
        HttpStatus = 0;
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        PeakRamBytes = 0;
        var clock = Stopwatch.StartNew();
        var pending = process.Client.PostAsync("v1/chat/completions", content, cancellationToken);
        try
        {
            do
            {
                PeakRamBytes = Math.Max(PeakRamBytes, process.WorkingSetBytes);
                if (!pending.IsCompleted) await Task.WhenAny(pending, Task.Delay(20));
            } while (!pending.IsCompleted);
        }
        finally { RequestMs = clock.Elapsed.TotalMilliseconds; }
        using var response = await pending;
        HttpStatus = (int)response.StatusCode;
        RawResponse = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {HttpStatus}: {RawResponse}", null, response.StatusCode);
        using var json = JsonDocument.Parse(RawResponse);
        var choice = json.RootElement.GetProperty("choices")[0];
        var usage = json.RootElement.GetProperty("usage");
        return new()
        {
            Content = choice.GetProperty("message").GetProperty("content").GetString() ?? "",
            FinishReason = choice.GetProperty("finish_reason").GetString() ?? "unknown",
            PromptTokens = usage.GetProperty("prompt_tokens").GetInt32(),
            CompletionTokens = usage.GetProperty("completion_tokens").GetInt32(),
            TotalTokens = usage.GetProperty("total_tokens").GetInt32()
        };
    }

    public IAsyncEnumerable<string> StreamMessageAsync(ChatRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public ValueTask DisposeAsync() => process.DisposeAsync();
}
