using System.Diagnostics;
using System.Text.Json;
using UniversalAI.Providers.Local;

namespace UniversalAI.Services.Telegram;

public sealed class TelegramChatBot(TelegramApi api, TelegramHistory history, LocalChatGeneration model)
{
    public TimeSpan PresenceTimeout { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan TypingInterval { get; init; } = TimeSpan.FromSeconds(4);
    private sealed class Active(PendingReply pending, CancellationToken host, TimeSpan timeout) : IDisposable
    {
        public PendingReply Pending { get; } = pending;
        public CancellationToken Host { get; } = host;
        public CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(host);
        public string Reason = "Генерация остановлена после двух минут без подтверждения.";
        public Task Work = Task.CompletedTask;
        public void Renew() => Stop.CancelAfter(timeout);
        public void Cancel(string reason) { Reason = reason; Stop.Cancel(); }
        public void Dispose() => Stop.Dispose();
    }
    private Active? _active;

    public async Task RunAsync(CancellationToken ct)
    {
        history.Initialize();
        if (history.Pending() is { } interrupted)
        {
            try { await api.SendAsync(interrupted.Chat, "Бот перезапустился во время ответа. Отправьте вопрос повторно.", null, ct); }
            catch (TelegramApiException e) when (e.Code is 400 or 403) { }
            history.Finish();
        }
        long offset = history.Cursor();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var batch = await api.CallAsync("getUpdates", new { offset, timeout = 20,
                        allowed_updates = new[] { "message", "callback_query", "my_chat_member" } }, ct);
                    foreach (var update in batch.EnumerateArray())
                    {
                        long id = update.GetProperty("update_id").GetInt64();
                        if (_active is { Work.IsCompleted: true } previous)
                        {
                            await previous.Work;
                            previous.Dispose();
                            _active = null;
                        }
                        try { await HandleAsync(update, id, ct); }
                        catch (TelegramApiException e) when (e.Code is 400 or 403)
                        { Console.Error.WriteLine($"Telegram отклонил доставку события {id}. {e.Message}"); }
                        history.Ack(id);
                        offset = id + 1;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && (ex is IOException or TaskCanceledException ||
                    ex is TelegramApiException { Code: >= 500 }))
                { Console.Error.WriteLine("Связь с Telegram прервалась. Повтор через 3 с."); await Task.Delay(3000, ct); }
            }
        }
        finally
        {
            if (_active is { } a)
            {
                a.Cancel("Бот завершает работу. Генерация остановлена.");
                await a.Work;
                a.Dispose();
            }
        }
    }

    private async Task HandleAsync(JsonElement update, long id, CancellationToken ct)
    {
        if (update.TryGetProperty("my_chat_member", out var member))
        {
            if (PrivateChat(member) == _active?.Pending.Chat && member.GetProperty("new_chat_member")
                .GetProperty("status").GetString() is "kicked" or "left") _active?.Cancel("Диалог закрыт.");
            return;
        }
        if (update.TryGetProperty("callback_query", out var callback))
        {
            string answer = "Этот ответ уже завершён.";
            if (callback.TryGetProperty("message", out var m) && _active is { Work.IsCompleted: false } a &&
                PrivateChat(m) == a.Pending.Chat && callback.GetProperty("from").GetProperty("id").GetInt64() == a.Pending.Chat)
            {
                string? data = callback.TryGetProperty("data", out var field) ? field.GetString() : null;
                if (data == $"stop:{a.Pending.Update}") { a.Cancel("Генерация остановлена."); answer = "Останавливаю."; }
                if (data == $"here:{a.Pending.Update}" && !a.Stop.IsCancellationRequested) { a.Renew(); answer = "Продолжаю ещё две минуты."; }
            }
            await api.CallAsync("answerCallbackQuery", new { callback_query_id = callback.GetProperty("id").GetString(), text = answer }, ct);
            return;
        }
        if (!update.TryGetProperty("message", out var message) || PrivateChat(message) is not long chat ||
            !message.TryGetProperty("text", out var body) || string.IsNullOrWhiteSpace(body.GetString())) return;
        string text = body.GetString()!.Trim();
        bool own = _active is { Work.IsCompleted: false } current && current.Pending.Chat == chat;
        if (text is "/start" or "/help")
            await api.SendAsync(chat, "Напишите вопрос для локальной Qwen3.5 9B. Ответ появится по частям. /stop — остановить, /new — очистить историю. Для ответов дольше двух минут нажмите «Я здесь».", null, ct);
        else if (text == "/stop")
        {
            if (own) _active!.Cancel("Генерация остановлена.");
            else await api.SendAsync(chat, "Сейчас нет активного ответа.", null, ct);
        }
        else if (text == "/new")
        {
            if (own) { _active!.Cancel("Начат новый диалог."); await _active.Work; }
            history.Reset(chat);
            await api.SendAsync(chat, "История очищена. Напишите новый вопрос.", null, ct);
        }
        else if (_active is { Work.IsCompleted: false })
            await api.SendAsync(chat, own ? "Предыдущий ответ ещё готовится. Дождитесь его или отправьте /stop."
                : "Локальная модель занята. Отправьте вопрос чуть позже.", null, ct);
        else
        {
            string status = model.IsLoaded ? "Qwen3.5 9B готовит ответ…"
                : "Загружаю Qwen3.5 9B в память… Первый запуск может занять около минуты.";
            int messageId = await api.SendAsync(chat, status, TelegramReply.Buttons(id), ct);
            var pending = new PendingReply(chat, messageId, id);
            history.Begin(pending);
            _active?.Dispose();
            var active = _active = new Active(pending, ct, PresenceTimeout);
            active.Renew();
            active.Work = GenerateAsync(active, text);
        }
    }

    private static long? PrivateChat(JsonElement message) =>
        message.TryGetProperty("chat", out var chat) && chat.GetProperty("type").GetString() == "private"
            ? chat.GetProperty("id").GetInt64() : null;

    private async Task IndicateTypingAsync(long chat, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TypingInterval);
        try
        {
            do
            {
                try { await api.CallAsync("sendChatAction", new { chat_id = chat, action = "typing" }, ct); }
                catch (Exception ex) when (ex is IOException or TelegramApiException or OperationCanceledException)
                {
                    // A missed indicator must not interrupt generation. Retry on the next tick.
                }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task GenerateAsync(Active active, string question)
    {
        var p = active.Pending;
        var reply = new TelegramReply(api, p);
        var ct = active.Stop.Token;
        var elapsed = Stopwatch.StartNew();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var typing = IndicateTypingAsync(p.Chat, waiting.Token);
        async Task AppendAsync(string chunk)
        {
            if (!waiting.IsCancellationRequested && !string.IsNullOrWhiteSpace(chunk))
            {
                waiting.Cancel();
                Console.WriteLine($"Telegram: первый фрагмент через {elapsed.Elapsed.TotalSeconds:F1} с.");
            }
            await reply.AppendAsync(chunk, ct);
        }
        try
        {
            var turn = await model.ReplyAsync(history.Messages(p.Chat, question), () => Task.CompletedTask, AppendAsync, ct);
            waiting.Cancel();
            using var delivery = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await reply.FinishAsync(turn, active.Host.IsCancellationRequested ? "Бот завершает работу. Генерация остановлена." : active.Reason, delivery.Token);
            if (turn.Status == LocalTurnStatus.Completed) history.Commit(p, question, turn.Text);
            else history.Finish();
            Console.WriteLine($"Telegram: {turn.Status}, вход {turn.InputTokens}, выход {turn.OutputTokens}, всего {elapsed.Elapsed.TotalSeconds:F1} с.");
        }
        catch (Exception ex) when (ex is IOException or TelegramApiException or OperationCanceledException)
        {
            Console.Error.WriteLine("Telegram не подтвердил доставку ответа.");
            history.Finish();
        }
        finally { waiting.Cancel(); await typing; }
    }
}
