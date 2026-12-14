using UniversalAI.Configuration;
using UniversalAI.Services.Telegram;

namespace UniversalAI.Web;

internal sealed class TelegramBotService(AppPaths paths, IHostApplicationLifetime lifetime,
    ILogger<TelegramBotService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await started.Task.WaitAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TelegramBotRunner.RunAsync(paths, stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (FileNotFoundException)
            {
                logger.LogInformation("Telegram-бот пропущен. Файл токена не найден.");
                return;
            }
            catch (Exception ex)
            {
                // A transport exception may include the bot token in its request URI.
                string reason = ex switch
                {
                    TelegramBotBusyException => "Бот уже запущен в другом процессе.",
                    TelegramApiException api => $"Telegram API вернул код {api.Code}.",
                    ArgumentException => "Проверьте формат токена и путь к нему.",
                    InvalidOperationException => "Проверьте, отключён ли webhook бота.",
                    _ => $"Ошибка подключения или хранилища ({ex.GetType().Name})."
                };
                logger.LogWarning("Telegram-бот приостановлен. {Reason} Повтор через 30 с.", reason);
            }
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }
}
