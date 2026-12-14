using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalAI.Core;
using UniversalAI.Core.Capabilities;

namespace UniversalAI.Providers.Local;

internal sealed class LlamaContextFullException() : Exception("Превышено окно локальной модели.");

public sealed class LlamaStreamingProvider(LlamaServerProcess runner, string model, Func<string, Task> append,
    Action<string>? responseTrace, bool? cachePrompt = null) : IAIProvider
{
    public string Name => "llama.cpp";
    public ProviderCapabilities Capabilities { get; } = new() { SupportsTemperature = true, SupportsSeed = true, SupportsJsonSchema = true };
    public double? FirstContentMs { get; private set; }
    public JsonElement? Timings { get; private set; }
    public string? Fingerprint { get; private set; }
    private static readonly JsonSerializerOptions Wire = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    public async Task<ChatResult> SendMessageAsync(ChatRequest request, CancellationToken ct = default)
    {
        var text = new StringBuilder();
        int? inputTokens = null, outputTokens = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(runner.Client.Timeout);
        var token = timeout.Token;
        var body = new { model, messages = request.Messages.Select(m => new { role = m.Role, content = m.Content }),
            temperature = request.Temperature, seed = request.Seed, response_format = request.ResponseFormat,
            cache_prompt = cachePrompt, stream = true, stream_options = new { include_usage = true } };
        string json = JsonSerializer.Serialize(body, Wire);
        request.ObserveHttpBody?.Invoke(json);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions")
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        FirstContentMs = null;
        Timings = null;
        Fingerprint = null;
        var clock = Stopwatch.StartNew();
        using var reply = await runner.Client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, token);
        if (!reply.IsSuccessStatusCode)
        {
            string error = await reply.Content.ReadAsStringAsync(token);
            responseTrace?.Invoke(error);
            if (error.Contains("exceed_context_size_error", StringComparison.Ordinal))
                throw new LlamaContextFullException();
            throw new HttpRequestException($"llama.cpp HTTP {(int)reply.StatusCode}.");
        }
        using var reader = new StreamReader(await reply.Content.ReadAsStreamAsync(token));
        string? finish = null;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].TrimStart();
            double arrivedMs = clock.Elapsed.TotalMilliseconds;
            responseTrace?.Invoke(data);
            if (data == "[DONE]")
            {
                if (finish != "stop" || text.Length == 0) break;
                if (inputTokens is not int input || outputTokens is not int generated)
                    throw new InvalidDataException("llama.cpp завершил поток без запрошенной статистики usage.");
                return new ChatResult { Content = text.ToString(), FinishReason = finish, PromptTokens = input,
                    CompletionTokens = generated, TotalTokens = input + generated };
            }
            using var packet = JsonDocument.Parse(data);
            var root = packet.RootElement;
            if (root.TryGetProperty("timings", out var timings) && timings.ValueKind == JsonValueKind.Object)
                Timings = timings.Clone();
            if (Fingerprint == null && root.TryGetProperty("system_fingerprint", out var fingerprint))
                Fingerprint = fingerprint.GetString();
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                inputTokens = usage.GetProperty("prompt_tokens").GetInt32();
                outputTokens = usage.GetProperty("completion_tokens").GetInt32();
            }
            if (root.GetProperty("choices").GetArrayLength() == 0) continue;
            var choice = root.GetProperty("choices")[0];
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                finish = reason.GetString();
            if (choice.TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.String && content.GetString() is { Length: > 0 } chunk)
            {
                FirstContentMs ??= arrivedMs;
                text.Append(chunk);
                await append(chunk);
            }
        }
        throw new EndOfStreamException($"Поток остановлен до завершения ответа ({finish ?? "обрыв связи"}).");
    }

    public IAsyncEnumerable<string> StreamMessageAsync(ChatRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Фрагменты передаются обработчику текущего запроса.");
}
