using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UniversalAI.Services.Telegram;

public sealed class TelegramApiException(int code, string method, string description) : Exception($"{method}: HTTP {code}. {description}")
{
    public int Code => code;
}

public sealed class TelegramApi(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    public async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                using var body = new StringContent(JsonSerializer.Serialize(parameters, Json), Encoding.UTF8, "application/json");
                using var response = await http.PostAsync(method, body, ct);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
                var root = json.RootElement;
                if (root.GetProperty("ok").GetBoolean()) return root.GetProperty("result").Clone();
                int code = root.GetProperty("error_code").GetInt32();
                if (code == 429 && root.TryGetProperty("parameters", out var args)
                    && args.TryGetProperty("retry_after", out var delay))
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, delay.GetInt32())), ct);
                    continue;
                }
                if (method == "editMessageText" && code == 400 && root.GetProperty("description").GetString()!
                    .Contains("message is not modified", StringComparison.OrdinalIgnoreCase)) return default;
                throw new TelegramApiException(code, method, root.GetProperty("description").GetString() ?? "");
            }
            catch (HttpRequestException) { throw new IOException("Не удалось соединиться с Telegram Bot API."); }
            catch (JsonException) { throw new IOException("Telegram Bot API вернул нечитаемый ответ."); }
        }
    }

    public async Task<int> SendAsync(long chat, string text, object? buttons, CancellationToken ct)
    {
        var sent = await CallAsync("sendMessage", new { chat_id = chat, text, reply_markup = buttons }, ct);
        return sent.GetProperty("message_id").GetInt32();
    }

    public Task EditAsync(long chat, int message, string text, object? buttons, CancellationToken ct) =>
        CallAsync("editMessageText", new { chat_id = chat, message_id = message, text,
            reply_markup = buttons ?? new { inline_keyboard = Array.Empty<object>() } }, ct);
}
