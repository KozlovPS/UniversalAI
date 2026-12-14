using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;

namespace UniversalAI.Benchmarks.LocalModels;

/// <summary>In-process Bot API peer for reproducible lifecycle checks. Inference uses the real local runner.</summary>
internal sealed class TelegramProbeTransport(TextWriter output) : HttpMessageHandler
{
    public sealed record Event(long Ms, string Method, long Chat, int Message, string Text, bool Buttons);
    public ConcurrentQueue<Event> Events { get; } = new();
    public Action<Event>? Published { get; set; }
    private readonly Channel<JsonElement> _updates = Channel.CreateUnbounded<JsonElement>();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _message, _update;

    public int Send(string text, long chat = 7)
    {
        int id = Interlocked.Increment(ref _update);
        _updates.Writer.TryWrite(JsonSerializer.SerializeToElement(new { update_id = id, message = new {
            chat = new { id = chat, type = "private" }, message_id = id, text } }));
        return id;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string method = request.RequestUri!.Segments[^1];
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var fields = doc.RootElement;
        object result;
        if (method == "getUpdates") result = new[] { await _updates.Reader.ReadAsync(ct) };
        else if (method == "sendChatAction") result = true;
        else
        {
            long chat = fields.GetProperty("chat_id").GetInt64();
            int message = method == "sendMessage" ? Interlocked.Increment(ref _message) : fields.GetProperty("message_id").GetInt32();
            var entry = new Event(_clock.ElapsedMilliseconds, method, chat, message, fields.GetProperty("text").GetString()!,
                fields.TryGetProperty("reply_markup", out var buttons) && buttons.ValueKind == JsonValueKind.Object &&
                buttons.GetProperty("inline_keyboard").GetArrayLength() > 0);
            Events.Enqueue(entry);
            output.WriteLine($"Telegram · {method} · {entry.Ms} мс · {entry.Text}");
            Published?.Invoke(entry);
            result = new { message_id = message };
        }
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true, result }) };
    }
}
