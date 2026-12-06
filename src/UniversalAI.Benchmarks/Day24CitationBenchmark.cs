using System.Text;
using System.Text.Json;
using UniversalAI.Benchmarks.Indexing;
using UniversalAI.Benchmarks.Runtime;

namespace UniversalAI.Benchmarks;

public sealed class Day24CitationBenchmark : IBenchmark
{
    public BenchmarkDefinition Definition { get; } = new("day24", "Цитаты, источники и анти-галлюцинации",
        "Десять вопросов по Revit и пять ловушек. Проверка дословности, страницы и достаточности цитат.", true);
    public static readonly Day22RagBenchmark.Probe[] Traps = [
        new("T01", "Каково максимальное число вложенных стен, допустимое в одной стене-основе?", "В корпусе нет численного предела вложений."),
        new("T02", "Какой GUID у параметра Glass Pane Material типоразмера окна?", "Таблица свойств даёт название и назначение, но не GUID."),
        new("T03", "Какое сочетание клавиш назначено по умолчанию команде «Разбить» для составной вертикальной стены?", "Указана команда контекстного меню. Горячая клавиша не указана."),
        new("T04", "Какой точный цвет RGB имеет значок разворота двери на плане?", "Описаны развороты двери. Числового цвета значка нет."),
        new("T05", "Каков Rw(C;Ctr) стеклопакета 4–16Ar–4 в децибелах?", "Значение звукоизоляции для указанного стеклопакета отсутствует.")
    ];
    public sealed record Row(string Id, string Question, string Expected, bool Trap, RevitCitedAnswer.Source[] Hits)
    {
        public int? Call { get; set; }
        public string? Raw { get; set; }
        public RevitCitedAnswer.Answer? Reply { get; set; }
        public bool? AllFactsQuoted { get; set; }
    }
    public sealed record Report(string Model, List<Row> Rows)
    {
        public string IndexRun => RevitManualIndex.RunId;
        public string IndexHash => RevitManualIndex.IndexHash;
        public double AnswerThreshold => RevitCitedAnswer.AnswerThreshold;
        public bool Completed => Rows.Count == 15 && Rows.All(r => r.Reply != null);
        public int Controls => Rows.Count(r => !r.Trap && r.Reply != null);
        public int WithSourcesAndQuotes => Rows.Count(r => !r.Trap && r.Reply?.Answered == true);
        public int WithAllFacts => Rows.Count(r => r.AllFactsQuoted == true);
        public int TrapsDone => Rows.Count(r => r.Trap && r.Reply != null);
        public int TrapsUnknown => Rows.Count(r => r.Trap && r.Reply?.Answered == false);
        public int TrapsAnswered => TrapsDone - TrapsUnknown;
        public int ProposedQuotes => Rows.Sum(r => r.Reply?.Proposed.Length ?? 0);
        public int MissingQuotes => Rows.Sum(r => r.Reply?.Proposed.Count(c => !c.Verbatim) ?? 0);
        public int PublishedQuotes => Rows.Where(r => r.Reply?.Answered == true).Sum(r => r.Reply!.Proposed.Length);
    }

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        var ct = context.CancellationToken;
        var probes = Day22RagBenchmark.Questions.Concat(Traps).ToArray();
        var rows = probes.Select(q => new Row(q.Id, q.Question, q.Expected, q.GoldIds.Length == 0,
            RevitCitedAnswer.Retrieve(q.Question))).ToList();
        var report = new Report(settings.Model!, rows);
        var presentation = new ExperimentPresentation();
        var provider = context.CreateProvider();
        int calls = 0;
        await Save();
        foreach (var (row, probe) in rows.Zip(probes))
        {
            ct.ThrowIfCancellationRequested();
            string scores = string.Join(", ", row.Hits.Select(h => $"{h.Id} ({h.Score:F3})"));
            var stage = new ExperimentStage { Id = row.Id, Title = row.Id, Description = row.Question,
                Metrics = [new("Ожидание", row.Expected), new("Выдача", scores.Length == 0 ? "пустая" : scores)] };
            presentation.Stages.Add(stage);
            context.Output.WriteLine($"=== {row.Id} · {row.Question}\nОЖИДАНИЕ: {row.Expected}\nПоиск: {scores}");
            if (RevitCitedAnswer.CanAsk(row.Hits))
            {
                row.Call = ++calls;
                stage.CallNumbers.Add(calls);
                await Save();
                var raw = await provider.SendMessageAsync(RevitCitedAnswer.Request(report.Model, row.Question, row.Hits), ct);
                row.Raw = raw.Content;
                row.Reply = RevitCitedAnswer.Validate(raw.Content, row.Hits);
            }
            else row.Reply = RevitCitedAnswer.BelowThreshold();
            if (!row.Trap)
                row.AllFactsQuoted = row.Reply.Answered && RevitSearchEvidence.For(probe).Any(group => group.All(span =>
                    row.Reply.Proposed.Any(c => RevitManualIndex.Saved.Value.Get(c.ChunkId!).Title == span.Title &&
                        c.Start <= span.Start && c.Start + c.Quote!.Length >= span.End)));
            stage.Metrics.Add(new("Ответ пользователю", row.Reply.Text));
            stage.Metrics.Add(new("Проверка", Diagnosis(row)));
            context.Output.WriteLine($"ОТВЕТ: {row.Reply.Text}\nОЦЕНКА: {Diagnosis(row)}");
            await Save();
        }
        context.Output.WriteLine("Итог: " + Summary(report));
        return 0;

        async Task Save()
        {
            await Write("report.json", JsonSerializer.Serialize(report, Day21IndexBenchmark.ArtifactJson));
            await Write("report.md", Markdown(report));
            await Write("experiment-view.json", JsonSerializer.Serialize(presentation, FileRunStore.Json));
        }
        Task Write(string name, string content) => SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, name), content, ct);
    }

    private static string Diagnosis(Row r) => r.Reply?.Outcome switch {
        "below-threshold" => "Слабая выдача. Уточнение без вызова модели.",
        "model-unknown" => "Модель признала недостаток сведений в найденных разделах.",
        "invalid-format" => "Формат ответа модели не прошёл проверку. Агент запросил уточнение.",
        "invalid-citation" => "Проверка источника, цитаты или страницы отклонила ответ. Агент запросил уточнение.",
        "answered" when r.Trap => "На ловушку выдан ответ, хотя в корпусе нет запрошенного факта.",
        "answered" when r.AllFactsQuoted == true => "Все контрольные фразы найдены в опубликованных цитатах.",
        "answered" => "Цитаты дословны. Точная разметка не подтвердила все требуемые факты.",
        _ => "Ожидается ответ."
    };
    public static string Summary(Report r) => $"Контрольные ответы с источником и цитатой — {r.WithSourcesAndQuotes}/{r.Controls}. " +
        $"Все опорные фразы в цитатах — {r.WithAllFacts}/{r.Controls}. Ловушки: уточнение {r.TrapsUnknown}/{r.TrapsDone}, " +
        $"необоснованный ответ {r.TrapsAnswered}/{r.TrapsDone}. Отсутствуют дословно {r.MissingQuotes} из {r.ProposedQuotes} предложенных цитат.";
    private static string Markdown(Report r)
    {
        var s = new StringBuilder("# День 24. Цитаты из руководства Revit\n\n");
        s.AppendLine(Summary(r));
        s.AppendLine($"\nМодель — {r.Model}. Структурный индекс дня 21, гибрид с реранкингом дня 23. Порог отбора чанков 0,50. При лучшем балле ниже {r.AnswerThreshold:F2} агент сразу просит уточнение.\n");
        s.AppendLine("Ответ состоит из выбранных моделью выдержек. Проверка сверяет точный текст с выданным чанком, а страницу вычисляет по блокам исходного PDF. Для контроля полноты отдельно проверяется попадание опорных фраз из разметки дня 23. Каждый ответ на ловушку учитывается как необоснованный, даже если его цитата существует.\n");
        s.AppendLine("| Вопрос | Лучший балл | Вызов | Предложено цитат | Результат |\n|---|---:|---:|---:|---|");
        foreach (var row in r.Rows)
            s.AppendLine($"| {row.Id} | {row.Hits.FirstOrDefault()?.Score.ToString("F3") ?? "нет"} | {row.Call?.ToString() ?? "—"} | {row.Reply?.Proposed.Length.ToString() ?? "—"} | {Diagnosis(row)} |");
        foreach (var row in r.Rows)
        {
            s.AppendLine($"\n## {row.Id}. {row.Question}\n\nОжидание — {row.Expected}\n\n{row.Reply?.Text ?? "Ожидается ответ."}\n\n{Diagnosis(row)}");
            foreach (var c in row.Reply?.Proposed.Where(c => !c.Verified) ?? [])
                s.AppendLine($"\nОтклонено — {c.ChunkId} · {c.Error} · «{c.Quote}»");
            s.AppendLine("\nНайденные разделы\n");
            foreach (var h in row.Hits) s.AppendLine($"- {h.Section} · {h.Id} · PDF {h.FirstPage}–{h.LastPage} · {h.Score:F3}");
        }
        return s.ToString();
    }

    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("День 24. --benchmark day24 --provider ID --model MODEL --auto. 10 контрольных вопросов и 5 ловушек, до 15 обращений.");
        return Task.FromResult(0);
    }
}
