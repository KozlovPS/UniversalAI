using System.Diagnostics;
using System.Text;
using UniversalAI.Providers.Local;

namespace UniversalAI.Services.Telegram;

/// <summary>Edits one visible message as tokens arrive, opening another page at Telegram's text limit.</summary>
internal sealed class TelegramReply(TelegramApi api, PendingReply pending)
{
    private readonly StringBuilder _page = new();
    private int? _message = pending.Message;
    private long _lastEdit;
    private const int PageSize = 4096;

    public static object Buttons(long update) => new { inline_keyboard = new[] { new[] {
        new { text = "Остановить", callback_data = $"stop:{update}" },
        new { text = "Я здесь · ещё 2 мин", callback_data = $"here:{update}" } } } };

    public async Task AppendAsync(string chunk, CancellationToken ct)
    {
        _page.Append(chunk);
        while (_page.Length > PageSize)
        {
            int end = char.IsHighSurrogate(_page[PageSize - 1]) ? PageSize - 1 : PageSize;
            await ShowAsync(_page.ToString(0, end), null, ct);
            _page.Remove(0, end);
            _message = null;
        }
        if (_lastEdit == 0 || Stopwatch.GetElapsedTime(_lastEdit) >= TimeSpan.FromSeconds(1.2))
        {
            string text = _page.ToString();
            if (!string.IsNullOrWhiteSpace(text)) await ShowAsync(text, Buttons(pending.Update), ct);
        }
    }

    private async Task ShowAsync(string text, object? buttons, CancellationToken ct)
    {
        if (_message is int id) await api.EditAsync(pending.Chat, id, text, buttons, ct);
        else _message = await api.SendAsync(pending.Chat, text, buttons, ct);
        _lastEdit = Stopwatch.GetTimestamp();
    }

    public async Task FinishAsync(LocalTurn turn, string cancellation, CancellationToken ct)
    {
        string? note = turn.Status switch
        {
            LocalTurnStatus.Completed => null,
            LocalTurnStatus.Cancelled => cancellation,
            LocalTurnStatus.ContextFull => "История превысила окно модели. Начните новый диалог командой /new.",
            LocalTurnStatus.LoadFailed => $"Не удалось загрузить локальную модель. {turn.Detail}",
            LocalTurnStatus.Busy => "Модель занята. Повторите запрос после текущего ответа.",
            _ => "Генерация прервалась. Можно отправить запрос повторно."
        };
        string tail = _page.ToString();
        if (!string.IsNullOrWhiteSpace(tail)) await ShowAsync(tail, null, ct);
        if (note != null)
        {
            if (string.IsNullOrWhiteSpace(tail)) await ShowAsync(note, null, ct);
            else await api.SendAsync(pending.Chat, note, null, ct);
        }
    }
}
