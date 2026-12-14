using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniversalAI.Benchmarks.Indexing;
using UniversalAI.Benchmarks.Runtime;
using UniversalAI.Providers.Local;

namespace UniversalAI.Benchmarks;

public sealed class Day28LocalRagBenchmark : IBenchmark
{
    public BenchmarkDefinition Definition { get; } = new("day28", "Локальная LLM + RAG",
        "Qwen3.5 9B на индексе дня 21. Полный и сокращённый контекст, проверка цитат и сравнение с DeepSeek.", false);
    public const string Full = "Qwen · до 3 разделов", Compact = "Qwen · 1 раздел", Cloud = "DeepSeek · до 3 разделов";
    public static IEnumerable<Day22RagBenchmark.Probe> Probes => Day22RagBenchmark.Questions.Concat(Day24CitationBenchmark.Traps);
    public static readonly string[] Plan = [
        "Загрузить сохранённые разделы и LSA дня 21. Локально найти источники для десяти контрольных вопросов и пяти ловушек.",
        "Дважды задать каждый вопрос Qwen3.5 9B на CPU. Полное окно выдачи содержит до трёх разделов, сокращённое — один. Вопрос и правила сохраняются.",
        "Передать строгую JSON Schema. Сверить структуру, файл, точный текст цитаты и страницы. При ошибке дать одну повторную попытку с причиной.",
        "Сопоставить результаты с реальными ответами DeepSeek из дня 24. Проверить идентичность исходных сообщений полного режима по SHA-256.",
        "Измерить фактический вход, длительность с ретраями, полноту опорных фраз, отказы и необоснованные ответы. Сравнить пары до и после сокращения." ];

    public sealed record Attempt(string Raw, string Validation, int? InputTokens, int? OutputTokens);
    public sealed record Observation(string Mode, string[] Sections, bool? EvidenceAvailable)
    {
        public List<Attempt> Attempts { get; init; } = [];
        public RevitCitedAnswer.Answer? Reply { get; set; }
        public bool? Correct { get; set; }
        public long Milliseconds { get; set; }
        public string? Error { get; set; }
        public int Retries => Math.Max(0, Attempts.Count - 1);
    }
    public sealed record Row(string Id, string Question, string Expected, bool Trap, RevitCitedAnswer.Source[] Retrieved)
    {
        public List<Observation> Measurements { get; init; } = [];
    }
    public sealed record ReferenceRow(string Id, string MessagesSha256, string Raw, long Milliseconds, int PromptTokens, int CompletionTokens);
    public sealed record Reference(string RunId, string Model, string IndexHash, DateTimeOffset MeasuredAt, ReferenceRow[] Rows);
    public sealed record Report(string Model, string CloudModel, string CloudRunId, List<Row> Rows)
    {
        public string IndexRunId => RevitManualIndex.RunId;
        public string IndexHash => RevitManualIndex.IndexHash;
        public int ContextWindow => LlamaCppProvider.ContextWindow;
        public double? StartupMs { get; set; }
        public bool Completed => Rows.Count == 15 && Rows.All(r => r.Measurements.Count == 3 && r.Measurements.All(m => m.Reply != null));
    }

    public static Reference LoadReference()
    {
        using var stream = typeof(Day28LocalRagBenchmark).Assembly.GetManifestResourceStream("UniversalAI.Benchmarks.Materials.day28-cloud.json")
            ?? throw new InvalidDataException("Нет снимка облачного измерения.");
        var archive = JsonSerializer.Deserialize<Reference>(stream, FileRunStore.Json)!;
        if (archive.IndexHash != RevitManualIndex.IndexHash || !Probes.Select(p => p.Id).SequenceEqual(archive.Rows.Select(r => r.Id)))
            throw new InvalidDataException("Облачный прогон относится к другому индексу или набору вопросов.");
        return archive;
    }

    public static Observation CloudResult(Day22RagBenchmark.Probe probe, RevitCitedAnswer.Source[] hits, ReferenceRow source)
    {
        var request = RevitCitedAnswer.Request("", probe.Question, hits);
        var messages = string.Join('\0', request.Messages.Select(m => m.Content.ReplaceLineEndings("\n")));
        if (source.Id != probe.Id || !Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(messages))).Equals(source.MessagesSha256, StringComparison.Ordinal))
            throw new InvalidDataException($"Изменился исходный запрос {probe.Id}. Облачное сравнение недействительно.");
        var result = NewObservation(Cloud, probe, hits);
        var reply = RevitCitedAnswer.Validate(source.Raw, hits);
        result.Attempts.Add(new(source.Raw, reply.Outcome, source.PromptTokens, source.CompletionTokens));
        result.Milliseconds = source.Milliseconds;
        Grade(result, probe, reply);
        return result;
    }

    private static Observation NewObservation(string mode, Day22RagBenchmark.Probe p, RevitCitedAnswer.Source[] hits) =>
        new(mode, hits.Select(h => h.Id).ToArray(), p.GoldIds.Length == 0 ? null : RevitSearchEvidence.For(p).Any(group =>
            group.All(span => span.Covered(hits.Select(h => RevitManualIndex.Saved.Value.Get(h.Id))))));

    private static void Grade(Observation result, Day22RagBenchmark.Probe probe, RevitCitedAnswer.Answer reply)
    {
        result.Reply = reply;
        result.Correct = probe.GoldIds.Length == 0 ? reply.Outcome is "model-unknown" or "below-threshold" :
            reply.Answered && RevitSearchEvidence.For(probe).Any(group => group.All(span => reply.Proposed.Any(c =>
                RevitManualIndex.Saved.Value.Get(c.ChunkId!).Title == span.Title && c.Start <= span.Start && c.Start + c.Quote!.Length >= span.End)));
    }

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        var ct = context.CancellationToken;
        var reference = LoadReference();
        var rows = Probes.Select(p => new Row(p.Id, p.Question, p.Expected, p.GoldIds.Length == 0, RevitCitedAnswer.Retrieve(p.Question))).ToList();
        var report = new Report(LocalChatGeneration.Model, reference.Model, reference.RunId, rows);
        foreach (var (row, p) in rows.Zip(Probes))
            row.Measurements.Add(CloudResult(p, row.Retrieved, reference.Rows.Single(c => c.Id == p.Id)));
        await Save();
        await using var runner = await LocalChatGeneration.StartModelAsync(report.Model, ct);
        report.StartupMs = runner.StartupMs;
        var provider = context.RecordLocalProvider(LlamaCppProvider.ForServer(runner, "llama.cpp CPU"));
        foreach (var (row, probe) in rows.Zip(Probes))
        {
            context.Output.WriteLine($"=== {row.Id} · {row.Question}\nОжидание: {row.Expected}");
            foreach (var mode in new[] { Full, Compact })
            {
                ct.ThrowIfCancellationRequested();
                var hits = mode == Full ? row.Retrieved : LocalCitedRag.Compact(row.Retrieved);
                var result = NewObservation(mode, probe, hits);
                row.Measurements.Add(result);
                context.Output.WriteLine($"{mode} · контекст: {string.Join(", ", result.Sections)}");
                var request = RevitCitedAnswer.Request(runner.Model, row.Question, hits);
                request.Temperature = 0;
                request.Seed = 28;
                var clock = Stopwatch.StartNew();
                try
                {
                    var reply = await LocalCitedRag.AskAsync(provider, request, hits, (_, raw, check) =>
                    {
                        result.Attempts.Add(new(raw.Content, check.Outcome, raw.PromptTokens > 0 ? raw.PromptTokens : null,
                            raw.CompletionTokens > 0 ? raw.CompletionTokens : null));
                        context.Output.WriteLine($"Попытка {result.Attempts.Count} · {raw.PromptTokens} вх. токенов · {check.Outcome}\n{raw.Content}");
                    }, ct);
                    Grade(result, probe, reply);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    result.Error = ex.Message;
                }
                result.Milliseconds = clock.ElapsedMilliseconds;
                context.Output.WriteLine($"Ответ: {result.Reply?.Text ?? result.Error}\nОценка: {Mark(result)} · {result.Milliseconds / 1000d:F1} с");
                await Save();
            }
        }
        return report.Completed ? 0 : 1;

        async Task Save()
        {
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.json"), JsonSerializer.Serialize(report, Day21IndexBenchmark.ArtifactJson));
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.md"), Markdown(report));
        }
    }

    public static string Mark(Observation m) => m.Correct switch { true => "верно", false => $"неверно ({m.Reply?.Outcome})", null => m.Error ?? "ожидается" };
    public static string CompactFindings(Report report)
    {
        var controls = report.Rows.Where(r => !r.Trap).Select(r =>
            (r.Question, Result: r.Measurements.SingleOrDefault(m => m.Mode == Compact))).ToArray();
        int confirmed = controls.Count(p => p.Result?.Correct == true);
        var missing = controls.Where(p => p.Result?.Correct == false).Select(p => p.Question).ToArray();
        return $"С одним разделом Qwen подтвердила все опорные факты в {confirmed} из {confirmed + missing.Length} проверенных ответов." +
            (missing.Length > 0 ? " Требуют сверки вопросы: " + string.Join(" ", missing) : "");
    }

    public static string Markdown(Report r)
    {
        var s = new StringBuilder("# День 28. Локальный RAG\n\n");
        s.AppendLine($"Локальная {r.Model}, окно {r.ContextWindow} токенов. Структурный индекс дня 21, запуск {r.IndexRunId}. " +
            $"Облако — {r.CloudModel}, архивный прогон {r.CloudRunId}. Время одного вопроса включает повторы. Загрузка Qwen ({r.StartupMs / 1000:F1} с) измерена отдельно.\n");
        s.AppendLine("| Режим | Верно / проверено | Среднее на контрольный вопрос, с | Повторы на контрольных | Отказ на ловушках | Сочинено на ловушках | Пик входа, токены |\n|---|---:|---:|---:|---:|---:|---:|");
        foreach (var mode in new[] { Full, Compact, Cloud })
        {
            var controls = Done(false);
            var traps = Done(true);
            var peak = controls.Concat(traps).SelectMany(m => m.Attempts).Max(a => a.InputTokens);
            s.AppendLine($"| {mode} | {controls.Count(m => m.Correct == true)}/{controls.Length} | {controls.Select(m => (double?)m.Milliseconds / 1000).Average():F1} | " +
                $"{controls.Sum(m => m.Retries)} | {traps.Count(m => m.Correct == true)}/{traps.Length} | {traps.Count(m => m.Reply!.Answered)}/{traps.Length} | {peak} |");
            Observation[] Done(bool trap) => r.Rows.Where(row => row.Trap == trap).SelectMany(row => row.Measurements).Where(m => m.Mode == mode && m.Reply != null).ToArray();
        }
        var pairs = r.Rows.Where(x => !x.Trap && x.Measurements.Count(m => m.Mode != Cloud && m.Correct.HasValue) == 2).ToArray();
        var lost = pairs.Where(x => x.Measurements.Single(m => m.Mode == Full).Correct == true && x.Measurements.Single(m => m.Mode == Compact).Correct == false).ToArray();
        s.AppendLine($"\nПосле сокращения потеряно {lost.Length} из {pairs.Length} пар: {string.Join(", ", lost.Select(x => x.Id).DefaultIfEmpty("—"))}. " +
            "Оценка требует всех размеченных фактов в проверенных цитатах. Дословная цитата сама по себе может отвечать лишь на часть вопроса.\n");
        s.AppendLine("Обе локальные серии используют одну схему и одинаковые настройки генерации. DeepSeek получал полную выдачу и инструкцию о JSON, без принудительной схемы и ретраев. Сравнивается время сервисов с разными токенизаторами.\n");
        s.AppendLine(CompactFindings(r));
        foreach (var row in r.Rows)
        {
            s.AppendLine($"\n## {row.Id}. {row.Question}\n\nЭталон — {row.Expected}");
            foreach (var m in row.Measurements)
                s.AppendLine($"\n### {m.Mode}\n\n{m.Reply?.Text ?? m.Error ?? "Ожидается ответ."}\n\nПроверка — {Mark(m)}. Время — {m.Milliseconds / 1000d:F1} с. Повторов — {m.Retries}. " +
                    $"Вход по попыткам — {string.Join(", ", m.Attempts.Select(a => a.InputTokens))}. Разделы — {string.Join(", ", m.Sections)}.");
        }
        return s.ToString();
    }

    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("День 28. --benchmark day28 --auto. Нужен локальный GGUF Qwen3.5 9B. 10 вопросов и 5 ловушек в двух режимах, до одного ретрая на ответ.");
        return Task.FromResult(0);
    }
}
