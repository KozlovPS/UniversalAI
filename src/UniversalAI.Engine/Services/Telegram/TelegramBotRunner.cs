using UniversalAI.Configuration;
using UniversalAI.Providers.Local;

namespace UniversalAI.Services.Telegram;

public static class TelegramBotRunner
{
    public static async Task RunAsync(AppPaths paths, CancellationToken ct)
    {
        string? token = Environment.GetEnvironmentVariable("UNIVERSALAI_TELEGRAM_BOT_TOKEN")?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            string path = Environment.GetEnvironmentVariable("UNIVERSALAI_TELEGRAM_TOKEN_FILE") ??
                Path.GetFullPath("../UniversalAI.local/telegram-bot.token", AppPaths.FindSolutionDirectory() ?? Environment.CurrentDirectory);
            if (!File.Exists(path)) throw new FileNotFoundException("Укажите путь к файлу токена в UNIVERSALAI_TELEGRAM_TOKEN_FILE или задайте UNIVERSALAI_TELEGRAM_BOT_TOKEN.");
            token = (await File.ReadAllTextAsync(path, ct)).Trim();
        }
        string[] fields = token.Split(':');
        if (fields.Length != 2 || !long.TryParse(fields[0], out long botId) || botId <= 0 ||
            fields[1].Length == 0 || !fields[1].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Проверьте формат токена BotFather.");
        string root = Path.Combine(paths.Root, "telegram", botId.ToString());
        Directory.CreateDirectory(root);
        using var owner = AcquireOwner(root);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { BaseAddress = new Uri($"https://api.telegram.org/bot{token}/"), Timeout = TimeSpan.FromSeconds(45) };
        var api = new TelegramApi(http);
        var me = await api.CallAsync("getMe", new { }, ct);
        var webhook = await api.CallAsync("getWebhookInfo", new { }, ct);
        if (!string.IsNullOrEmpty(webhook.GetProperty("url").GetString()))
            throw new InvalidOperationException("У бота настроен webhook. Для одновременного использования двух способов доставки Telegram требует отдельного бота.");
        Console.WriteLine($"Telegram готов: https://t.me/{me.GetProperty("username").GetString()} · Qwen3.5 9B · /stop для остановки ответа.");
        var model = new LocalChatGeneration(LocalChatGeneration.Model, cancel => LocalChatGeneration.StartModelAsync(LocalChatGeneration.Model, cancel));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var warmup = model.KeepWarmAsync(TimeSpan.FromMinutes(10), lifetime.Token);
        try
        {
            await new TelegramChatBot(api, new TelegramHistory(Path.Combine(root, "dialogues.db")), model).RunAsync(ct);
        }
        finally
        {
            await lifetime.CancelAsync();
            try { await warmup; } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    private static FileStream AcquireOwner(string directory)
    {
        try { return new FileStream(Path.Combine(directory, ".owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 11)
        {
            throw new TelegramBotBusyException();
        }
    }
}

public sealed class TelegramBotBusyException() : IOException("Telegram-бот уже запущен в другом процессе.");
