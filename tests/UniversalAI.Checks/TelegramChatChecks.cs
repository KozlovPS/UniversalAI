using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using UniversalAI.Providers.Local;
using UniversalAI.Services.Telegram;

internal static class TelegramChatChecks
{
    public static async Task CheckWarmAsync(string root)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var wire = new BotApi();
        using var http = new HttpClient(wire) { BaseAddress = new Uri("http://telegram.test/") };
        var history = new TelegramHistory(Path.Combine(root, "dialogues.db"));
        int loads = 0;
        var model = new LocalChatGeneration(LocalChatGeneration.Model, ct =>
        {
            Interlocked.Increment(ref loads);
            return LocalChatGeneration.StartModelAsync(LocalChatGeneration.Model, ct);
        });
        var warmup = model.KeepWarmAsync(TimeSpan.FromSeconds(4), lifetime.Token);
        var polling = new TelegramChatBot(new TelegramApi(http), history, model).RunAsync(lifetime.Token);
        try
        {
            while (!model.IsLoaded) await Task.Delay(50, lifetime.Token);
            foreach (var (id, question) in new[] { (1, "Назови столицу Италии одним словом."), (2, "А Франции? Ответь одним словом.") })
            {
                var elapsed = Stopwatch.StartNew();
                wire.Message(id, question);
                while (history.Cursor() <= id || history.Pending() != null) await Task.Delay(25, lifetime.Token);
                var messages = history.Messages(7, "");
                if (messages.Count != 2 + id * 2 || loads != 1 || !model.IsLoaded || wire.TypingCount < id || wire.Texts.Last() != messages[^2].Content)
                    throw new InvalidDataException("Нет завершённого ответа из предварительно загруженной модели.");
                Console.WriteLine($"Telegram: вопрос {id}, {elapsed.Elapsed.TotalSeconds:F2} с, ответ {messages[^2].Content}");
            }
            while (model.IsLoaded) await Task.Delay(50, lifetime.Token);
            Console.WriteLine("OK: два ответа на одной загрузке Qwen, затем выгрузка по таймеру.");
        }
        finally
        {
            lifetime.Cancel();
            try { await Task.WhenAll(polling, warmup); } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    public static async Task<int> CheckOwnerAsync(string mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        if (mode == "--hold-day27-model")
        {
            await using var model = await LocalChatGeneration.StartModelAsync(LocalChatGeneration.Model, timeout.Token);
            Console.WriteLine(model.ProcessId);
            await Task.Delay(Timeout.Infinite, timeout.Token);
            return 0;
        }
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Проверка Windows Job Object.");
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        start.ArgumentList.Add(typeof(TelegramChatChecks).Assembly.Location);
        start.ArgumentList.Add("--hold-day27-model");
        using var owner = Process.Start(start)!;
        try
        {
            string? line = await owner.StandardOutput.ReadLineAsync(timeout.Token);
            using var child = Process.GetProcessById(int.Parse(line!));
            try
            {
                owner.Kill(entireProcessTree: false);
                await owner.WaitForExitAsync(timeout.Token);
                await child.WaitForExitAsync(timeout.Token);
                Console.WriteLine("OK: Windows освободила реальный процесс Qwen после принудительного завершения его владельца.");
            }
            finally { if (!child.HasExited) child.Kill(); }
        }
        finally { if (!owner.HasExited) owner.Kill(entireProcessTree: true); }
        return 0;
    }

    public static async Task RunAsync(string root)
    {
        var wire = new BotApi();
        using var http = new HttpClient(wire) { BaseAddress = new Uri("http://telegram.test/") };
        var history = new TelegramHistory(Path.Combine(root, "telegram-check.db"));
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new LocalChatGeneration("offline", async token =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { cancelled.TrySetResult(); }
            throw new InvalidOperationException();
        });
        var bot = new TelegramChatBot(new TelegramApi(http), history, model)
        {
            PresenceTimeout = TimeSpan.FromMilliseconds(350), TypingInterval = TimeSpan.FromMilliseconds(30)
        };
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var worker = bot.RunAsync(lifetime.Token);
        try
        {
            wire.Message(1, "/start");
            wire.Message(2, "Отложенный вопрос");
            wire.Button(3, "here:1");
            wire.Button(4, "here:2");
            await cancelled.Task.WaitAsync(lifetime.Token);
            while (history.Pending() != null) await Task.Delay(15, lifetime.Token);
            var texts = wire.Texts.ToArray();
            int notifications = wire.TypingCount;
            await Task.Delay(bot.TypingInterval * 2, lifetime.Token);
            if (notifications < 2 || notifications != wire.TypingCount)
                throw new InvalidDataException("Индикатор набора должен обновляться во время ожидания и выключаться при отмене.");
            if (!texts.Any(t => t.Contains("Этот ответ уже завершён")) || !texts.Any(t => t.Contains("Продолжаю")) ||
                !texts.Any(t => t.Contains("без подтверждения")) || history.Cursor() != 5 || history.Messages(7, "").Count != 2)
                throw new InvalidDataException("Проверка отмены по отсутствию пользователя не пройдена.");
            var fresh = new TelegramHistory(Path.Combine(root, "telegram-check.db"));
            if (fresh.Cursor() != 5 || fresh.Pending() != null) throw new InvalidDataException("Не восстановлен курсор Telegram.");
            Console.WriteLine("OK: Telegram — приветствие, индикатор набора и его остановка, кнопки, отмена при отсутствии пользователя и курсор после перезапуска.");
        }
        finally
        {
            lifetime.Cancel();
            try { await worker; } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    private sealed class BotApi : HttpMessageHandler
    {
        private readonly Channel<JsonElement> _inbox = Channel.CreateUnbounded<JsonElement>();
        private readonly object _chat = new { id = 7, type = "private" };
        public ConcurrentQueue<string> Texts { get; } = new();
        private int _typingCount;
        public int TypingCount => Volatile.Read(ref _typingCount);
        public void Message(int id, string text) => _inbox.Writer.TryWrite(JsonSerializer.SerializeToElement(new
            { update_id = id, message = new { message_id = id, chat = _chat, text } }));
        public void Button(int id, string data) => _inbox.Writer.TryWrite(JsonSerializer.SerializeToElement(new
            { update_id = id, callback_query = new { id = id.ToString(), from = _chat, message = new { chat = _chat }, data } }));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = json.RootElement;
            object result;
            if (request.RequestUri!.Segments[^1] == "getUpdates") result = new[] { await _inbox.Reader.ReadAsync(ct) };
            else if (request.RequestUri.Segments[^1] == "sendChatAction")
            {
                if (body.GetProperty("action").GetString() != "typing" || body.GetProperty("chat_id").GetInt64() != 7)
                    throw new InvalidDataException("Неверное действие чата Telegram.");
                Interlocked.Increment(ref _typingCount);
                result = true;
            }
            else
            {
                if (body.TryGetProperty("reply_markup", out var buttons) && buttons.ValueKind == JsonValueKind.Null)
                    throw new InvalidDataException("Telegram ожидает объект клавиатуры или отсутствие поля.");
                Texts.Enqueue(body.GetProperty("text").GetString()!);
                result = new { message_id = 50 };
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true, result }) };
        }
    }
}
