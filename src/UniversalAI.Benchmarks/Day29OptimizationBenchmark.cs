using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniversalAI.Benchmarks.Indexing;
using UniversalAI.Benchmarks.Runtime;
using UniversalAI.Providers.Local;

namespace UniversalAI.Benchmarks;

public sealed class Day29OptimizationBenchmark : IBenchmark
{
    public const string Models = "Qwen3.5 9B Q4/Q8 и Qwen3 4B Q4";
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromMinutes(10);
    public BenchmarkDefinition Definition { get; } = new("day29", "Оптимизация локальной LLM",
        "Шесть конфигураций на десяти вопросах по Revit. Точность, RAM, скорость генерации и время до первого токена.", false);
    public sealed record Variant(string Id, string Model, string Quantization, int Window, string Template);
    public static readonly Variant[] Variants = [
        new("base", LocalChatGeneration.Model, "Q4_K_M", 4096, NumberedRevitAnswer.Basic),
        new("q8", "Qwen3.5-9B-Q8_0", "Q8_0", 4096, NumberedRevitAnswer.Basic),
        new("small", "Qwen3-4B-Instruct-2507-Q4_K_M", "Q4_K_M", 4096, NumberedRevitAnswer.Basic),
        new("window", LocalChatGeneration.Model, "Q4_K_M", 8192, NumberedRevitAnswer.Basic),
        new("role", LocalChatGeneration.Model, "Q4_K_M", 4096, NumberedRevitAnswer.Role),
        new("checklist", LocalChatGeneration.Model, "Q4_K_M", 4096, NumberedRevitAnswer.Checklist)
    ];
    public static readonly string[] Plan = [
        "Взять Q01–Q10 дня 22. Для каждого локально найти один раздел в индексе дня 21, пронумеровать исходные строки. Выдача одинакова для всех конфигураций.",
        "База — Qwen3.5 9B Q4_K_M, окно 4096, базовый шаблон. По одному менять квантование на Q8_0, модель на Qwen3 4B Q4, окно на 8192, шаблон на роль эксперта или проверку полноты.",
        "Для каждого варианта заново загрузить модель. Выполнить 10 потоковых запросов по одному, без повторов и переиспользования промпта. Всего 60 ответов. Температура 0, seed 29.",
        "По каждой реплике сохранить первый текстовый фрагмент по времени получения, нативную скорость декодирования, usage и рабочий набор процесса. Проверить номера строк, страницы и покрытие эталонных фактов.",
        "Выбрать максимальное число верных. Среди равных оставить варианты в пределах 5% от наименьшего пика RAM, затем выбрать наименьшую медиану времени до первого токена."
    ];
    public sealed record Row(string Id, string Question, string Expected, string SourceId)
    {
        public string? Raw { get; set; }
        public RevitCitedAnswer.Answer? Reply { get; set; }
        public bool? Correct { get; set; }
        public string? Reason { get; set; }
        public double? FirstContentMs { get; set; }
        public double? TokensPerSecond { get; set; }
        public JsonElement? Timings { get; set; }
        public long SampledRamBytes { get; set; }
        public int? InputTokens { get; set; }
        public int? OutputTokens { get; set; }
        public string? Error { get; set; }
        public bool Measured => Correct.HasValue && FirstContentMs > 0 && TokensPerSecond > 0 && SampledRamBytes > 0 && Error == null;
    }
    public sealed record Series(Variant Config, string Prompt, List<Row> Rows)
    {
        public string? WeightsSha256 { get; set; }
        public long? FileBytes { get; set; }
        public double? StartupMs { get; set; }
        public string? Fingerprint { get; set; }
        public long PeakWorkingSetBytes { get; set; }
        public int Correct => Rows.Count(r => r.Correct == true);
        public bool Complete => Rows.Select(r => r.Id).SequenceEqual(Day22RagBenchmark.Questions.Select(p => p.Id)) && Rows.All(r => r.Measured);
        public double? MedianFirstMs => Median(Rows.Select(r => r.FirstContentMs));
        public double? MedianRate => Median(Rows.Select(r => r.TokensPerSecond));
    }
    public sealed class Report
    {
        public string System { get; init; } = RuntimeInformation.OSDescription;
        public string Cpu { get; init; } = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? RuntimeInformation.ProcessArchitecture.ToString();
        public int Threads { get; init; } = LlamaServerProcess.Threads;
        public int LogicalProcessors { get; init; } = Environment.ProcessorCount;
        public long MemoryAvailableToRuntimeBytes { get; init; } = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        public string IndexHash => RevitManualIndex.IndexHash;
        public List<Series> Series { get; init; } = [];
        public Variant? Selected { get; set; }
        public string? Error { get; set; }
        public bool Completed => Selected != null && Error == null && Series.Count == Variants.Length && Series.All(s => s.Complete);
    }

    private static double? Median(IEnumerable<double?> values)
    {
        var sorted = values.OfType<double>().Order().ToArray();
        return sorted.Length > 0 ? (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2 : null;
    }
    public static Variant? Select(IReadOnlyList<Series> series)
    {
        if (!series.Select(s => s.Config).SequenceEqual(Variants) || series.Any(s => !s.Complete || s.PeakWorkingSetBytes <= 0)) return null;
        var best = series.Where(s => s.Correct == series.Max(x => x.Correct)).ToArray();
        double ceiling = best.Min(s => s.PeakWorkingSetBytes) * 1.05;
        return best.Where(s => s.PeakWorkingSetBytes <= ceiling).OrderBy(s => s.MedianFirstMs).First().Config;
    }
    public static (bool Correct, string Reason) Grade(Day22RagBenchmark.Probe probe, RevitCitedAnswer.Answer answer)
    {
        if (!answer.Answered) return (false, answer.Outcome);
        foreach (var group in RevitSearchEvidence.For(probe))
        {
            bool Covers(RevitCitedAnswer.Citation c, RevitSearchEvidence.Span span) =>
                c.Verified && RevitManualIndex.Saved.Value.Get(c.ChunkId!).Title == span.Title &&
                c.Start <= span.Start && c.Start + c.Quote!.Length >= span.End;
            if (group.All(span => answer.Proposed.Any(c => Covers(c, span))) &&
                answer.Proposed.All(c => group.Any(span => Covers(c, span))))
                return (true, "Все опорные факты в проверенных строках, посторонних строк нет.");
        }
        return (false, "Пропущен опорный факт или выбрана дополнительная строка без опорного факта.");
    }

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        var ct = context.CancellationToken;
        var report = new Report();
        try
        {
            await Save();
            var files = LlamaRuntimeFiles.Find();
            var corpus = Day22RagBenchmark.Questions.Select(p => (Probe: p, Input: new NumberedRevitAnswer(p.Question))).ToArray();
            var hashes = new Dictionary<string, string>();
            foreach (var config in Variants)
            {
                ct.ThrowIfCancellationRequested();
                var weight = files.Weights(config.Model);
                if (!hashes.ContainsKey(config.Model))
                {
                    context.Output.WriteLine($"Проверяю SHA-256 весов {weight.Name} · {GiB(weight.Length):F2} ГиБ.");
                    await using var file = new FileStream(weight.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                        1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    hashes[config.Model] = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
                }
                var series = new Series(config, NumberedRevitAnswer.Prompt(config.Template), [])
                    { WeightsSha256 = hashes[config.Model], FileBytes = weight.Length };
                report.Series.Add(series);
                context.Output.WriteLine($"=== {config.Id} · {config.Model} · окно {config.Window} · {config.Template}\n{series.Prompt}");
                await Save();
                await using var runner = await LlamaServerProcess.StartAsync(files.Executable, weight, config.Window, ct, stopWithParent: true, loadTimeout: LoadTimeout);
                series.StartupMs = runner.StartupMs;
                var stream = new LlamaStreamingProvider(runner, runner.Model, _ => Task.CompletedTask, null, cachePrompt: false);
                var provider = context.RecordLocalProvider(stream);
                foreach (var (probe, input) in corpus)
                {
                    ct.ThrowIfCancellationRequested();
                    var row = new Row(probe.Id, probe.Question, probe.Expected, input.Sources[0].Id);
                    series.Rows.Add(row);
                    context.Output.WriteLine($"{probe.Id} · {probe.Question}\nОжидание — {probe.Expected}\nРаздел {row.SourceId}, строк {input.Lines.Length}.");
                    try
                    {
                        var pending = provider.SendMessageAsync(input.Request(config.Model, config.Template), ct);
                        do
                        {
                            row.SampledRamBytes = Math.Max(row.SampledRamBytes, runner.WorkingSetBytes);
                            if (!pending.IsCompleted) await Task.WhenAny(pending, Task.Delay(20));
                        } while (!pending.IsCompleted);
                        var reply = await pending;
                        row.Raw = reply.Content;
                        row.InputTokens = reply.PromptTokens;
                        row.OutputTokens = reply.CompletionTokens;
                        row.FirstContentMs = stream.FirstContentMs;
                        row.Timings = stream.Timings;
                        row.TokensPerSecond = stream.Timings?.GetProperty("predicted_per_second").GetDouble();
                        series.Fingerprint = stream.Fingerprint;
                        row.Reply = input.Decode(reply.Content);
                        (row.Correct, row.Reason) = Grade(probe, row.Reply);
                        if (!row.Measured) throw new InvalidDataException("Сервер не предоставил полный набор измерений.");
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested) { row.Error = ex.Message; }
                    series.PeakWorkingSetBytes = runner.PeakWorkingSetBytes;
                    context.Output.WriteLine($"Сырой ответ — {row.Raw}\n{row.Reply?.Text}\n{row.Error ?? row.Reason} " +
                        $"· {row.FirstContentMs / 1000:F2} с до первого токена · {row.TokensPerSecond:F2} ток/с · {GiB(row.SampledRamBytes):F2} ГиБ.");
                    await Save();
                }
            }
            report.Selected = Select(report.Series);
            if (report.Selected != null) context.Output.WriteLine($"Выбор — {report.Selected.Model} · {report.Selected.Window} · {report.Selected.Template}.");
            return report.Completed ? 0 : 1;
        }
        catch (Exception ex) { report.Error = ex.Message; throw; }
        finally { await Save(); }

        async Task Save()
        {
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.json"), JsonSerializer.Serialize(report, Day21IndexBenchmark.ArtifactJson));
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.md"), Markdown(report));
        }
    }
    private static double GiB(long bytes) => bytes / 1073741824d;
    public static string Markdown(Report r)
    {
        var b = new StringBuilder("# День 29. Оптимизация локальной Qwen\n\n");
        b.AppendLine($"{r.System}, {r.Cpu}, {r.LogicalProcessors} логических процессоров, {r.Threads} потоков llama.cpp, CPU.\n");
        b.AppendLine("| Вариант | Модель | Окно | Шаблон | Верно / оценено | Пик RAM, ГиБ | Генерация, ток/с | Первый токен, с | Загрузка, с |\n|---|---|---:|---|---:|---:|---:|---:|---:|");
        foreach (var s in r.Series)
            b.AppendLine($"| {s.Config.Id} | {s.Config.Model} | {s.Config.Window} | {s.Config.Template} | {s.Correct}/{s.Rows.Count(x => x.Correct.HasValue)} | " +
                $"{(s.PeakWorkingSetBytes > 0 ? GiB(s.PeakWorkingSetBytes).ToString("F2") : "—")} | {s.MedianRate:F2} | {s.MedianFirstMs / 1000:F2} | {s.StartupMs / 1000:F2} |");
        b.AppendLine("\nRAM — максимум рабочего набора процесса за серию. Скорость — медиана нативных predicted_per_second. Время первого токена — медиана от отправки HTTP до получения первого непустого текстового фрагмента SSE у загруженной модели. Время загрузки измерено отдельно.\n");
        if (r.Selected is { } winner)
        {
            var chosen = r.Series.Single(s => s.Config == winner);
            b.AppendLine($"Выбрана {winner.Model}, окно {winner.Window}, шаблон «{winner.Template}». Верно {chosen.Correct}/10, " +
                $"пик {GiB(chosen.PeakWorkingSetBytes):F2} ГиБ, первый токен через {chosen.MedianFirstMs / 1000:F2} с.\n");
            var baseline = r.Series[0];
            foreach (var other in r.Series.Skip(1))
            {
                var gains = other.Rows.Zip(baseline.Rows).Where(p => p.First.Correct == true && p.Second.Correct == false).Select(p => p.First.Id);
                var losses = other.Rows.Zip(baseline.Rows).Where(p => p.First.Correct == false && p.Second.Correct == true).Select(p => p.First.Id);
                b.AppendLine($"- {other.Config.Id} относительно базы. Изменение верных — {other.Correct - baseline.Correct:+0;-0;0}. Приобретены {string.Join(", ", gains.DefaultIfEmpty("—"))}, потеряны {string.Join(", ", losses.DefaultIfEmpty("—"))}.");
            }
        }
        if (r.Error != null) b.AppendLine($"\nОшибка — {r.Error}");
        foreach (var s in r.Series)
        {
            b.AppendLine($"\n## {s.Config.Id} · {s.Config.Model} · {s.Config.Window} · {s.Config.Template}\n\n{s.Prompt}\n");
            foreach (var x in s.Rows)
                b.AppendLine($"\n### {x.Id}. {x.Question}\n\nЭталон — {x.Expected}\n\n{x.Reply?.Text ?? x.Error ?? "Ожидается ответ."}\n\n" +
                    $"Ответ модели — {x.Raw}. Оценка — {x.Error ?? x.Reason}. Первый токен — {x.FirstContentMs:F0} мс. Генерация — {x.TokensPerSecond:F2} ток/с.");
        }
        return b.ToString();
    }
    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("День 29. --benchmark day29 --auto. Для подготовки выполните scripts/Prepare-Day26Runtime.ps1 и затем тот же скрипт с -Qwen 9B-Q8.");
        Console.WriteLine("Применить выбранную конфигурацию к своему вопросу: --rag-from-run RunId \"вопрос\".");
        return Task.FromResult(0);
    }

    public static async Task<string> AskFromRunAsync(FileRunStore store, string runId, string question, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(question)) throw new ArgumentException("Введите вопрос к руководству.");
        var run = await store.GetAsync(runId, ct);
        if (run.BenchmarkId != "day29" || run.Status != RunStatus.Completed || run.ScenarioVersion != "1")
            throw new ArgumentException("Укажите завершённый прогон дня 29 версии 1.");
        var path = await store.ArtifactPathAsync(runId, "report.json", ct);
        var report = JsonSerializer.Deserialize<Report>(await SnapshotFile.ReadAllTextAsync(path, ct), FileRunStore.Json);
        if (report?.Selected is not { } selected || !Variants.Contains(selected) || Select(report.Series) != selected ||
            report.Series.Single(s => s.Config == selected).Prompt != NumberedRevitAnswer.Prompt(selected.Template))
            throw new InvalidDataException("Сохранённая конфигурация не соответствует измерению.");
        var input = new NumberedRevitAnswer(question);
        if (!RevitCitedAnswer.CanAsk(input.Sources)) return RevitCitedAnswer.Weak;
        var files = LlamaRuntimeFiles.Find();
        await using var runner = await LlamaServerProcess.StartAsync(files.Executable, files.Weights(selected.Model), selected.Window, ct, stopWithParent: true, loadTimeout: LoadTimeout);
        var provider = new LlamaStreamingProvider(runner, runner.Model, _ => Task.CompletedTask, null, cachePrompt: false);
        var reply = await provider.SendMessageAsync(input.Request(selected.Model, selected.Template), ct);
        return input.Decode(reply.Content).Text;
    }
}
