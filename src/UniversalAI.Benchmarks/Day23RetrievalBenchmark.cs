using System.Text;
using System.Text.Json;
using UniversalAI.Benchmarks.Indexing;
using UniversalAI.Benchmarks.Runtime;

namespace UniversalAI.Benchmarks;

public sealed class Day23RetrievalBenchmark : IBenchmark
{
    public BenchmarkDefinition Definition { get; } = new("day23", "Реранкинг и фильтрация",
        "Поиск доказательств на десяти вопросах дня 22 в двух сохранённых индексах Revit.", true, ScenarioVersion: "2");
    public const string LocalModel = "LSA TF-IDF · расширение запроса";
    public const string Method = "Косинус LSA и BM25 по тексту (k1=1,2, b=0,75). Точный термин имеет вес 1, русский префикс из шести букв — 0,55. Совпадение в заголовке внутри чанка добавляет два веса IDF. По 12 кандидатов из каждого списка, слияние по обратным рангам (RRF, k=10). " +
        "Реранкер использует 35 % косинуса и 65 % нормированного BM25. Порог 0,50. В контексте до трёх чанков.";
    public const string RewriteInstruction = "Преобразуй каждый вопрос о Revit в отдельный короткий поисковый запрос на русском языке. " +
        "Сохрани важные технические термины и идентификаторы. Не отвечай на вопросы. Верни только JSON-объект, где ключ — исходный ID вопроса, значение — строка запроса.";

    public sealed record Hit(string Id, string Section, int FirstPage, int LastPage, int Start, int End,
        double Cosine, double Bm25, double Score, bool Complete, bool Relevant, string Text);
    public sealed record Result(string Index, string Mode, int PoolSize, int? Rank, bool ContextComplete, Hit[] Top)
    {
        public bool Found => Rank is >= 1 and <= RevitManualIndex.TopK;
        public int Noise => Top.Count(h => !h.Relevant);
    }
    public sealed record Row(string Id, string Question, string[] GoldSections, string Expected, List<Result> Results)
    {
        public string? Rewritten { get; set; }
    }
    public sealed record Total(string Index, string Mode, int Questions, int Found, int ContextComplete, int Noise, int Returned);
    public sealed record IdentifierExample(string Query, string Term, string Index, int? VectorRank, int? HybridRank);
    public sealed record Report(string Model, List<Row> Rows, List<IdentifierExample> IdentifierExamples)
    {
        public string SourceRun => RevitManualIndex.RunId;
        public string[] IndexHashes => [RevitManualIndex.IndexHash, RevitManualIndex.FixedHash];
        public string EncoderHash => RevitManualIndex.EncoderHash;
        public string Settings => Method;
        public bool Completed => Rows.Count == 10 && Rows.All(r => r.Rewritten != null && r.Results.Count == RevitRetrieval.Modes.Length * 2);
        public Total[] Totals => Rows.SelectMany(r => r.Results).GroupBy(x => (x.Index, x.Mode))
            .Select(g => new Total(g.Key.Index, g.Key.Mode, g.Count(), g.Count(x => x.Found), g.Count(x => x.ContextComplete),
                g.Sum(x => x.Noise), g.Sum(x => x.Top.Length))).ToArray();
    }

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        var ct = context.CancellationToken;
        var questions = Day22RagBenchmark.Questions;
        var evidence = questions.ToDictionary(q => q.Id, RevitSearchEvidence.For);
        var rows = questions.Select(q => new Row(q.Id, q.Question, q.GoldIds, q.Expected, [])).ToList();
        var engines = new (string Name, RevitRetrieval Search)[]
        {
            ("structure", new(RevitManualIndex.Saved.Value)), ("fixed", new(RevitManualIndex.Fixed.Value))
        };
        bool local = settings.ProviderId == "lsa";
        var report = new Report(local ? LocalModel : settings.Model!, rows, []);
        var stages = new ExperimentPresentation();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var stage = new ExperimentStage { Id = row.Id, Title = row.Id, Description = row.Question,
                Metrics = [new("Эталон", row.Expected)] };
            stages.Stages.Add(stage);
            context.Output.WriteLine($"=== {row.Id} · {row.Question}\nОЖИДАНИЕ: {row.Expected}");
            foreach (var engine in engines)
                foreach (var ranked in engine.Search.Search(row.Question))
                    Record(row, stage, engine.Name, ranked);
        }
        foreach (var (query, term) in new[] {
            ("Какой именно тип описывает TRIPLE_PANEL_HORIZONTAL в справочной таблице значений?", "triple_panel_horizontal"),
            ("Где искать определение Window Inset при размещении элемента рядом с наружной стеной?", "Window Inset") })
        {
            foreach (var engine in engines)
            {
                var ranked = engine.Search.Search(query);
                int? Rank(string mode) => Position(ranked.Single(r => r.Mode == mode).Ranked,
                    h => h.Chunk.Text.Contains(term, StringComparison.OrdinalIgnoreCase));
                report.IdentifierExamples.Add(new(query, term, engine.Name, Rank(RevitRetrieval.Vector), Rank(RevitRetrieval.Hybrid)));
            }
        }
        await Save();
        Dictionary<string, string> rewritten;
        if (local)
            rewritten = rows.ToDictionary(r => r.Id, r => RevitRetrieval.RewriteLocally(r.Question));
        else
        {
            var response = await context.CreateProvider().SendMessageAsync(new() { Model = settings.Model!, Messages = [
                new() { Role = "system", Content = RewriteInstruction },
                new() { Role = "user", Content = JsonSerializer.Serialize(questions.Select(q => new { q.Id, q.Question }), Day21IndexBenchmark.ArtifactJson) }
            ] }, ct);
            var raw = response.Content.Trim();
            if (raw.StartsWith("```", StringComparison.Ordinal) && raw.EndsWith("```", StringComparison.Ordinal) && raw.IndexOf('\n') is var line && line > 0)
                raw = raw[(line + 1)..^3];
            rewritten = JsonSerializer.Deserialize<Dictionary<string, string>>(raw) ?? throw new InvalidDataException("Пустая переформулировка.");
            if (rewritten.Count != rows.Count || rows.Any(r => !rewritten.TryGetValue(r.Id, out var q) || string.IsNullOrWhiteSpace(q)))
                throw new InvalidDataException("Ответ модели не содержит отдельного запроса для каждого из десяти ID.");
        }
        foreach (var (row, stage) in rows.Zip(stages.Stages))
        {
            ct.ThrowIfCancellationRequested();
            row.Rewritten = rewritten[row.Id];
            stage.Changes.Add(new("Поисковый запрос", row.Question, row.Rewritten));
            if (!local) stage.CallNumbers.Add(1);
            context.Output.WriteLine($"=== {row.Id} · переформулировка · {row.Rewritten}");
            foreach (var engine in engines)
            {
                var ranked = engine.Search.Search(row.Rewritten).Single(r => r.Mode == RevitRetrieval.Refined);
                Record(row, stage, engine.Name, ranked with { Mode = RevitRetrieval.Rewrite });
            }
            await Save();
        }
        context.Output.WriteLine("Итог: " + Best(report));
        return 0;

        void Record(Row row, ExperimentStage stage, string index, RevitRetrieval.Ranking ranking)
        {
            var gold = evidence[row.Id];
            bool Covers(params IndexChunk[] chunks) => gold.Any(group => group.All(span => span.Covered(chunks)));
            var top = ranking.Ranked.Take(RevitManualIndex.TopK).ToArray();
            var hits = top.Select(h => new Hit(h.Chunk.ChunkId, string.Join(" / ", h.Chunk.Sections),
                h.Chunk.FirstPage, h.Chunk.LastPage, h.Chunk.Start, h.Chunk.End, h.Cosine, h.Bm25, h.Score,
                Covers(h.Chunk), gold.Any(group => group.Any(span => span.Touches(h.Chunk))), h.Chunk.Text)).ToArray();
            var result = new Result(index, ranking.Mode, ranking.Ranked.Length, Position(ranking.Ranked, h => Covers(h.Chunk)),
                Covers(top.Select(h => h.Chunk).ToArray()), hits);
            row.Results.Add(result);
            string value = Describe(result);
            stage.Metrics.Add(new($"{index} · {ranking.Mode}", value, string.Join(", ", hits.Select(h => h.Id))));
            context.Output.WriteLine($"{index} · {ranking.Mode} · {value}");
        }
        async Task Save()
        {
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.json"), JsonSerializer.Serialize(report, Day21IndexBenchmark.ArtifactJson), ct);
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.md"), Markdown(report), ct);
            await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "experiment-view.json"), JsonSerializer.Serialize(stages, FileRunStore.Json), ct);
        }
    }

    private static int? Position<T>(T[] ranked, Predicate<T> match) =>
        Array.FindIndex(ranked, match) is var i && i >= 0 ? i + 1 : null;
    private static string Describe(Result r) =>
        $"Место полного фрагмента — {r.Rank?.ToString() ?? "нет"}. В top-3 — {(r.Found ? "да" : "нет")}. Шум — {r.Noise}/{r.Top.Length}.";
    public static string Best(Report r) => string.Join(" · ", r.Totals.GroupBy(t => t.Index).Select(g =>
    {
        var best = g.OrderByDescending(t => t.Found).ThenBy(t => t.Noise).First();
        return $"{g.Key}: {best.Mode}, попадания {best.Found}/{best.Questions}, шум {best.Noise}/{best.Returned}";
    }));

    private static string Markdown(Report r)
    {
        var s = new StringBuilder("# День 23. Поиск по руководству Revit\n\n");
        s.AppendLine($"Исходный прогон дня 21 — {r.SourceRun}. Структурный индекс — 84 раздела, фиксированный — 90 фрагментов по 1200 символов. Модель переформулировки — {r.Model}.\n\n{Method}\n");
        s.AppendLine("Попадание — один чанк содержит все опорные фразы хотя бы одного эталона дня 22. Столбец «Контекст» допускает сборку из нескольких чанков. Шум — возвращённые чанки без пересечения с размеченными фразами. Места отсчитываются с единицы внутри выдачи метода до отсечения top-3. Прочерк означает отсутствие полного фрагмента среди его кандидатов.\n");
        s.AppendLine("| Индекс | Поиск | Попадания | Контекст | Шум / возвращено |\n|---|---|---:|---:|---:|");
        foreach (var t in r.Totals) s.AppendLine($"| {t.Index} | {t.Mode} | {t.Found}/{t.Questions} | {t.ContextComplete}/{t.Questions} | {t.Noise}/{t.Returned} |");
        s.AppendLine("\n## Место полного фрагмента по десяти вопросам\n");
        foreach (var index in new[] { "structure", "fixed" })
        {
            s.AppendLine($"\n**{index}**\n\n| Вопрос | " + string.Join(" | ", RevitRetrieval.Modes) + " |");
            s.AppendLine("|---|" + string.Concat(RevitRetrieval.Modes.Select(_ => "---:|")));
            foreach (var row in r.Rows)
                s.AppendLine($"| {row.Id} | " + string.Join(" | ", RevitRetrieval.Modes.Select(mode =>
                {
                    var result = row.Results.SingleOrDefault(x => x.Index == index && x.Mode == mode);
                    return result == null ? "ожидается" : result.Rank?.ToString() ?? "—";
                })) + " |");
        }
        s.AppendLine("\n## Поиск точных обозначений\n\nДополнительные примеры вне контрольной десятки. Цель — фрагмент с буквальным обозначением.\n");
        foreach (var e in r.IdentifierExamples) s.AppendLine($"- {e.Index} · {e.Query} Место по вектору {e.VectorRank?.ToString() ?? "—"}, по гибриду {e.HybridRank?.ToString() ?? "—"}.");
        foreach (var row in r.Rows)
        {
            s.AppendLine($"\n## {row.Id}. {row.Question}\n\nЭталон — {row.Expected}\n\nПоисковый запрос модели — {row.Rewritten ?? "ожидается"}.\n");
            foreach (var v in row.Results)
            {
                s.AppendLine($"\n**{v.Index} · {v.Mode}**. {Describe(v)}\n");
                foreach (var h in v.Top)
                    s.AppendLine($"- {h.Section} · {h.Id} · PDF {h.FirstPage}–{h.LastPage} · балл {h.Score:F4} · {(h.Complete ? "полный эталон" : h.Relevant ? "часть эталона" : "шум")}");
            }
        }
        return s.ToString();
    }

    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("День 23. --benchmark day23 --provider lsa --auto для локального измерения. С OpenAI-совместимым провайдером --provider ID --model MODEL — один запрос для переформулировки десяти вопросов.");
        return Task.FromResult(0);
    }
}
