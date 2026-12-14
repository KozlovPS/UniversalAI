using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using UniversalAI.Benchmarks.LocalModels;
using UniversalAI.Benchmarks.Runtime;
using UniversalAI.Core;
using UniversalAI.Providers;
using UniversalAI.Providers.Local;

namespace UniversalAI.Benchmarks;

public sealed class Day26HardwareBenchmark : IBenchmark
{
    public const string Models = "Qwen3 4B Instruct и Qwen3.5 9B · Q4_K_M";
    public const string RuntimeVariable = LlamaRuntimeFiles.RuntimeVariable;
    internal const string SimplePrompt = "Какой город является столицей Франции? Ответь полным предложением по-русски.";
    internal const string CalculationPrompt = "В коробке 12 красных карандашей и 7 синих. Из неё взяли 3 красных карандаша. Сколько карандашей осталось в коробке? Объясни одним предложением.";
    public static readonly string[] Plan =
    [
        $"Запустить {Models} по очереди через llama.cpp на CPU. Для Windows x64 файлы готовит scripts/Prepare-Day26Runtime.ps1.",
        "Дважды спросить о столице Франции, чтобы сравнить первый запуск с повторным. Затем решить задачу про карандаши.",
        "Начать с одной фразы о Лене. На каждом шаге дописывать главу и задавать новый вопрос по ней. Обе модели читают одинаковые тексты. Сравнить время чтения и скорость ответа.",
        "Удваивать окно от 1024 до 8192 токенов и каждый раз удлинять рассказ. Остановиться, когда чтение займёт минимум секунду и втрое больше времени, чем в первой длинной пробе.",
        "В конце отправить четыре копии прочитанной истории одним запросом и проверить отказ по длине. Всего от 14 до 18 запросов для двух моделей.",
        "Сравнить размер GGUF, максимум рабочего набора процесса во время запроса, скорость входа и генерации, загрузку и полное время ответа."
    ];
    public BenchmarkDefinition Definition { get; } = new("day26", "Запуск локальной LLM и бюджет железа",
        "Две локальные модели на CPU. Время загрузки, RAM, скорость генерации и границы контекста.", false, ScenarioVersion: "5", ScorerVersion: "2");

    public sealed record Sample(string Model, int Window, string Stage, long FileBytes, double LoadMs,
        double RequestMs, long RamBytes, int HttpStatus, int? InputTokens, int? OutputTokens,
        double? PromptMs, double? PromptPerSecond, double? TokensPerSecond, string? Answer, string? Error, string RawResponse);
    public sealed class Report
    {
        public bool Completed { get; set; }
        public string System { get; init; } = RuntimeInformation.OSDescription;
        public string Cpu { get; init; } = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? RuntimeInformation.ProcessArchitecture.ToString();
        public int LogicalProcessors { get; init; } = Environment.ProcessorCount;
        public int Threads { get; init; } = LlamaServerProcess.Threads;
        public long AvailableToRuntimeBytes { get; init; } = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        public List<Sample> Rows { get; init; } = [];
        public List<string> Findings { get; init; } = [];
    }

    public Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context) => new Measurement(context).RunAsync();

    private sealed class Measurement(BenchmarkExecutionContext context)
    {
        private readonly Report _report = new();
        private CancellationToken Token => context.CancellationToken;

        private async Task SaveAsync()
        {
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.md"), Markdown(_report));
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.json"), JsonSerializer.Serialize(_report, FileRunStore.Json));
        }

        private void Note(string message)
        {
            _report.Findings.Add(message);
            context.Output.WriteLine(message);
        }

        public async Task<int> RunAsync()
        {
            try
            {
                var files = LlamaRuntimeFiles.Find();

                int measured = 0;
                foreach (var (size, model) in new[] { ("4B", "Qwen3-4B-Instruct-2507-Q4_K_M"), ("9B", "Qwen3.5-9B-Q4_K_M") })
                {
                    try
                    {
                        await MeasureModelAsync(files.Executable, files.Weights(model), size);
                        measured++;
                    }
                    catch (Exception ex) when (!Token.IsCancellationRequested) { Note($"{size}: измерение прервано. {ex.Message}"); }
                }
                _report.Completed = measured == 2;
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested) { Note("Измерение отменено."); throw; }
            catch (Exception ex) { Note(ex.Message); }
            finally { await SaveAsync(); }
            return _report.Completed ? 0 : 1;
        }

        private async Task MeasureModelAsync(string executable, FileInfo weights, string size)
        {
            double baseline = 0;
            for (int window = 1024; window <= 8192; window *= 2)
            {
                Token.ThrowIfCancellationRequested();
                context.Output.WriteLine($"=== {weights.Name} · окно {window} · загрузка {weights.Length:N0} байт с диска");
                await using var server = await LlamaServer.StartAsync(executable, weights, window, Token);
                var provider = context.RecordLocalProvider(server);
                context.Output.WriteLine($"Модель готова к HTTP-запросам за {server.StartupMs:F0} мс.");
                if (window == 1024)
                {
                    await AskAsync(server, provider, "Первый запрос", SimplePrompt, first: true);
                    await AskAsync(server, provider, "Повтор", SimplePrompt);
                    await AskAsync(server, provider, "Расчёт", CalculationPrompt);
                    await AskAsync(server, provider, "Короткий вход", Day26Story.Prompt(0));
                }
                var probe = await AskAsync(server, provider, "Длинный вход", Day26Story.Prompt(window), first: window > 1024);
                if (window == 1024) baseline = probe.PromptMs!.Value;
                bool slow = window > 1024 && probe.PromptMs >= 1000 && probe.PromptMs >= 3 * baseline;
                if (!slow && window < 8192) continue;
                Note(slow
                    ? $"{size}: при окне {window} вход {probe.InputTokens} токенов обработан за {probe.PromptMs:F0} мс против {baseline:F0} мс при окне 1024. Достигнут порог замедления."
                    : $"{size}: окно {window} работает. Заданный порог замедления до него не достигнут.");
                var rejected = await AskAsync(server, provider, "Переполнение", Day26Story.Prompt(window, overflow: true), overflow: true);
                if (!IsContextRejection(rejected.HttpStatus, rejected.RawResponse))
                    throw new InvalidDataException("Сервер не подтвердил отказ по размеру контекста.");
                Note($"{size}: сервер отклонил вход {rejected.InputTokens} токенов при окне {window} (HTTP {rejected.HttpStatus}).");
                return;
            }
        }

        private async Task<Sample> AskAsync(LlamaServer server, IAIProvider provider, string stage, string prompt, bool first = false, bool overflow = false)
        {
            context.Output.WriteLine($"Запрос · {stage} · {prompt.Length} символов");
            if (overflow) context.Output.WriteLine("Проверка предела. Отправляем четыре копии рассказа одним запросом.");
            context.Output.WriteLine($"ВОПРОС: {prompt}");
            var request = new ChatRequest { Model = server.Model, Temperature = 0, Messages = [new() { Role = "user", Content = prompt }] };
            ChatResult? answer = null;
            string? error = null;
            int? inputTokens = null;
            double? prefill = null, inputRate = null, rate = null;
            try
            {
                answer = await provider.SendMessageAsync(request, Token);
                inputTokens = answer.PromptTokens;
                using var json = JsonDocument.Parse(server.RawResponse);
                var timing = json.RootElement.GetProperty("timings");
                prefill = timing.GetProperty("prompt_ms").GetDouble();
                inputRate = timing.GetProperty("prompt_per_second").GetDouble();
                double measuredRate = timing.GetProperty("predicted_per_second").GetDouble();
                if (measuredRate > 0) rate = measuredRate;
                if (server.PeakRamBytes <= 0) throw new InvalidDataException("Отсутствует измерение RAM.");
                if ((stage != "Длинный вход" || server.Window == 1024) && !overflow &&
                    (string.IsNullOrWhiteSpace(answer.Content) || rate == null))
                    throw new InvalidDataException("Модель вернула пустой ответ или отсутствует измеримая скорость генерации.");
            }
            catch (Exception ex) when (!Token.IsCancellationRequested)
            {
                error = ex.Message;
                if (IsContextRejection(server.HttpStatus, server.RawResponse))
                {
                    using var json = JsonDocument.Parse(server.RawResponse);
                    if (json.RootElement.GetProperty("error").TryGetProperty("n_prompt_tokens", out var count) &&
                        count.TryGetInt32(out int tokens)) inputTokens = tokens;
                }
            }

            var row = new Sample(server.Model, server.Window, stage, server.ModelBytes, first ? server.StartupMs : 0,
                server.RequestMs, server.PeakRamBytes, server.HttpStatus, inputTokens, answer?.CompletionTokens,
                prefill, inputRate, rate, answer?.Content, error, server.RawResponse);
            _report.Rows.Add(row);
            context.Output.WriteLine(error == null
                ? $"Ответ: {answer!.Content}\nЧтение {prefill / 1000:F2} с · вход {row.InputTokens}, выход {row.OutputTokens} токенов · {rate?.ToString("F1") ?? "Н/д"} ток/с · RAM {MiB(row.RamBytes):F1} МиБ."
                : $"Ответ сервера: {error}");
            await SaveAsync();
            if (error != null && !(overflow && IsContextRejection(row.HttpStatus, row.RawResponse))) throw new InvalidDataException(error);
            return row;
        }
    }

    public static bool IsContextRejection(int status, string body)
    {
        if (status is not (400 or 413)) return false;
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object && error.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String && type.GetString() == "exceed_context_size_error";
        }
        catch (JsonException) { return false; }
    }

    private static double MiB(long bytes) => bytes / 1048576d;

    private static string Markdown(Report r)
    {
        var text = new StringBuilder("# Бюджет локальной LLM\n\n");
        text.AppendLine($"{r.System}, {r.Cpu}, логических процессоров {r.LogicalProcessors}. llama.cpp на CPU, потоков {r.Threads}. Память, доступная .NET на старте, {MiB(r.AvailableToRuntimeBytes):N0} МиБ.\n");
        text.AppendLine("| Модель | Окно | Запрос | GGUF, МиБ | RAM, МиБ | Вход / выход, ток. | Вход, ток/с | Генерация, ток/с | Загрузка, мс | Запрос, мс | HTTP |");
        text.AppendLine("|---|---:|---|---:|---:|---|---:|---:|---:|---:|---:|");
        foreach (var s in r.Rows)
            text.AppendLine($"| {s.Model} | {s.Window} | {s.Stage} | {MiB(s.FileBytes):F1} | {MiB(s.RamBytes):F1} | {s.InputTokens} / {s.OutputTokens} | {s.PromptPerSecond:F1} | {s.TokensPerSecond:F1} | {s.LoadMs:F0} | {s.RequestMs:F0} | {s.HttpStatus} |");
        text.AppendLine("\nЗагрузка измерена от старта нового процесса до готовности модели. Повтор использует ту же модель в памяти. Файловый кеш ОС сохраняется. Полное время первого ответа складывается из загрузки и запроса. RAM — максимальный наблюдаемый рабочий набор llama-server при опросе с интервалом 20 мс. Скорости обработки входа и генерации взяты из timings сервера.\n");
        foreach (var group in r.Rows.Where(s => s.Window == 1024).GroupBy(s => s.Model))
        {
            var shortInput = group.FirstOrDefault(s => s.Stage == "Короткий вход");
            var longInput = group.FirstOrDefault(s => s.Stage == "Длинный вход");
            if (shortInput?.PromptMs is double shortMs && longInput?.PromptMs is double longMs)
                text.AppendLine($"- {group.Key}. Фраза и первая глава, {shortInput.InputTokens} и {longInput.InputTokens} токенов. Чтение заняло {shortMs:F0} и {longMs:F0} мс, весь запрос — {shortInput.RequestMs:F0} и {longInput.RequestMs:F0} мс.");
        }
        text.AppendLine("## Границы\n");
        foreach (var finding in r.Findings) text.AppendLine($"- {finding}");
        text.AppendLine("\nОтказ из-за длины входа относится к заданному окну. Граница физической RAM подтверждается только ошибкой выделения памяти.\n");
        text.AppendLine("## Ответы модели\n");
        foreach (var s in r.Rows.Where(s => s.Answer != null))
            text.AppendLine($"- {s.Model}, окно {s.Window}, {s.Stage} — {(string.IsNullOrWhiteSpace(s.Answer) ? "пустой ответ" : s.Answer)}");
        return text.ToString();
    }

    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine($"День 26 · {Models}. Подготовка: scripts/Prepare-Day26Runtime.ps1. Запуск: --benchmark day26 --auto [--output КАТАЛОГ].");
        return Task.FromResult(0);
    }
}
