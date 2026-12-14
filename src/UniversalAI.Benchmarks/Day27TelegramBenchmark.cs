using System.Diagnostics;
using System.Text.Json;
using UniversalAI.Benchmarks.LocalModels;
using UniversalAI.Benchmarks.Runtime;
using UniversalAI.Providers.Local;
using UniversalAI.Services.Telegram;

namespace UniversalAI.Benchmarks;

public sealed class Day27TelegramBenchmark : IBenchmark
{
    public const string First = "Запомни код 4817. Напиши по-русски два предложения о том, что код сохранён. Укажи сам код.";
    public const string Long = "Напиши по-русски пять предложений о том, как образуются облака.";
    public const string Recall = "Какой код я просил запомнить? Ответь только числом.";
    public static readonly string[] Plan = [
        "Отправить вопрос в обработчик Telegram-чата, увидеть загрузку и несколько частей ответа Qwen3.5 9B.",
        "Во время загрузки отправить второй запрос и проверить уведомление о занятой модели.",
        "Остановить следующий ответ командой /stop после первого видимого фрагмента.",
        "Проверить отсутствующий GGUF и отдельно воспроизвести исключение нехватки RAM при запуске.",
        "Завершить собственный процесс llama-server после начала ответа и проверить сообщение об обрыве.",
        "Повторно загрузить Qwen и спросить код из первого обмена. Проверить сохранённую историю.",
        "Закрыть приложение во время следующего ответа и проверить остановку всех запущенных процессов."
    ];
    public BenchmarkDefinition Definition { get; } = new("day27", "Интеграция локальной LLM в приложение",
        "Telegram-чат, потоковый ответ, конкуренция, отмена и восстановление после отказа.", false, ScenarioVersion: "2", ScorerVersion: "2");
    public sealed record Observation(string Stage, string Expected, bool Passed, string Detail);
    public sealed class Report
    {
        public bool Completed { get; set; }
        public List<Observation> Checks { get; init; } = [];
        public string? Error { get; set; }
    }

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        var report = new Report();
        var ct = context.CancellationToken;
        var transport = new TelegramProbeTransport(context.Output);
        using var http = new HttpClient(transport) { BaseAddress = new Uri("http://telegram.test/") };
        using var host = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var store = new TelegramHistory(Path.Combine(context.Directory, "telegram.db"));
        string mode = "";
        var children = new List<int>();
        LlamaServerProcess? owned = null;
        var model = new LocalChatGeneration(LocalChatGeneration.Model, async token =>
        {
            if (mode == "missing") new LlamaRuntimeFiles(context.Directory, "").Weights("missing-weights");
            if (mode == "oom") throw new OutOfMemoryException("Контрольное исключение при выделении памяти.");
            owned = await LocalChatGeneration.StartModelAsync(LocalChatGeneration.Model, token);
            children.Add(owned.ProcessId);
            return owned;
        }, context.RecordLocalProvider, packet => File.AppendAllText(Path.Combine(context.Directory, "stream.sse"),
            $"data: {packet}\n\n"));
        var bot = new TelegramChatBot(new TelegramApi(http), store, model);
        var run = bot.RunAsync(host.Token);
        async Task SaveAsync()
        {
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.json"), JsonSerializer.Serialize(report, FileRunStore.Json));
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "telegram-events.json"), JsonSerializer.Serialize(transport.Events.ToArray(), FileRunStore.Json));
            var lines = new List<string> { "# День 27 — Telegram-чат и локальная Qwen3.5 9B", "",
                "Сценарий использует рабочий обработчик бота и локальный llama.cpp. Контрольный транспорт записывает сообщения Bot API без отправки в Telegram.", "",
                "| Этап | Ожидание | Проверка | Наблюдение |", "|---|---|---|---|" };
            foreach (var x in report.Checks) lines.Add($"| {x.Stage} | {x.Expected} | {(x.Passed ? "пройдена" : "ошибка")} | {x.Detail} |");
            if (report.Error != null) lines.Add(report.Error);
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.md"), string.Join("\n", lines));
        }
        async Task Check(string stage, string expected, bool ok, string detail)
        {
            report.Checks.Add(new(stage, expected, ok, detail));
            context.Output.WriteLine($"{stage} · ожидание: {expected} · {(ok ? "пройдено" : "ошибка")} · {detail}");
            await SaveAsync();
        }
        async Task<TelegramProbeTransport.Event[]> Turn(string prompt, string failure = "")
        {
            mode = failure;
            int start = transport.Events.Count;
            int stopId = 0;
            transport.Published = e =>
            {
                if (!e.Buttons) return;
                if (failure == "busy" && e.Text.StartsWith("Загружаю") && stopId == 0) stopId = transport.Send("Второй вопрос");
                if (e.Method != "editMessageText") return;
                if (failure == "cancel" && stopId == 0) stopId = transport.Send("/stop");
                if (failure == "crash" && stopId == 0) { stopId = -1; owned!.Stop(); }
                if (failure == "shutdown" && stopId == 0) { stopId = -1; host.Cancel(); }
            };
            context.Output.WriteLine($"Запрос: {prompt}");
            int id = transport.Send(prompt);
            var watch = Stopwatch.StartNew();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (store.Cursor() > Math.Max(id, Volatile.Read(ref stopId)) && store.Pending() == null) break;
                if (run.IsCompleted) { await run; throw new IOException("Опрос бота завершился."); }
                if (watch.Elapsed > TimeSpan.FromMinutes(4)) throw new TimeoutException("Бот не завершил этап за четыре минуты.");
                await Task.Delay(50, ct);
            }
            transport.Published = null;
            return transport.Events.Skip(start).ToArray();
        }
        try
        {
            var first = await Turn(First, "busy");
            var chunks = first.Where(x => x.Buttons && x.Method == "editMessageText").ToArray();
            await Check("Загрузка и поток", "Статус до первого фрагмента, затем завершённый ответ с кодом", chunks.Length > 0 &&
                first[0].Text.StartsWith("Загружаю") && first[^1].Text.Contains("4817") &&
                chunks[0].Text.Length < first[^1].Text.Length, $"Промежуточных обновлений {chunks.Length}, первый фрагмент через {chunks.FirstOrDefault()?.Ms} мс.");
            await Check("Второй запрос", "Уведомление о занятой модели", first.Any(e => e.Text.Contains("ещё готовится")),
                $"Завершённых обменов {store.Messages(7, "").Count(m => m.Role == "assistant")}.");
            foreach (var (test, question, name, notice) in new[] {
                ("cancel", Long, "Отмена после фрагмента", "Генерация остановлена"),
                ("missing", Recall, "Отсутствующий GGUF", "Отсутствует файл модели"),
                ("oom", Recall, "Исключение нехватки RAM при загрузке", "Не хватило оперативной памяти"),
                ("crash", Long, "Обрыв процесса после фрагмента", "Генерация прервалась") })
            {
                var events = await Turn(question, test);
                bool partial = events.Any(e => e.Buttons && e.Method == "editMessageText");
                await Check(name, notice, events.Any(e => e.Text.Contains(notice)) &&
                    (test is "oom" or "missing" || partial), $"Частичный текст: {(partial ? "да" : "нет")}. Последнее сообщение: {events[^1].Text}");
            }
            var recovered = await Turn(Recall);
            await Check("Восстановление", "Код 4817 из истории первого обмена",
                recovered[^1].Text.Trim().Contains("4817") && store.Messages(7, "").Count(m => m.Role == "assistant") == 2,
                $"Ответ: {recovered[^1].Text}.");
            var closing = await Turn(Long, "shutdown");
            bool released = children.All(pid => { try { using var p = Process.GetProcessById(pid); return p.HasExited; } catch (ArgumentException) { return true; } });
            await Check("Закрытие приложения", "Активная генерация остановлена, дочерние процессы завершены",
                closing.Any(e => e.Text.Contains("Бот завершает работу")) && released,
                $"Процессов запущено {children.Count}, освобождены: {released}.");
            report.Completed = report.Checks.All(c => c.Passed);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { report.Error = ex.Message; context.Output.WriteLine(ex.Message); }
        finally
        {
            await host.CancelAsync();
            try { await run; } catch (OperationCanceledException) when (host.IsCancellationRequested) { }
            finally { await SaveAsync(); }
        }
        return report.Completed ? 0 : 1;
    }

    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("День 27: --benchmark day27 --auto. Нужен локальный GGUF Qwen3.5 9B. При настроенном токене бот запускается с веб-сервером. Отдельный запуск — --telegram.");
        return Task.FromResult(0);
    }
}
