using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using UniversalAI.Benchmarks.Indexing;
using UniversalAI.Benchmarks.Runtime;

namespace UniversalAI.Benchmarks;

public sealed class Day21IndexBenchmark : IBenchmark
{
    public BenchmarkDefinition Definition { get; } = new("day21", "Индексация документов",
        "Два локальных индекса по главам о стенах, дверях и окнах. Сравнение границ и контекста чанков.", false);
    public const string Input = "Руководство пользователя Revit Architecture 2011 · Стены (PDF 259–303), Двери (305–312), Окна (313–318).";
    public const string Method = "Общий локальный LSA по страницам, до 32 измерений. Обращений к API — 0.";
    internal static readonly JsonSerializerOptions ArtifactJson = new(FileRunStore.Json)
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.Cyrillic, UnicodeRanges.GeneralPunctuation),
        WriteIndented = false
    };
    public sealed record Comparison(string Strategy, int Count, int Min, double Mean, double Median, int Max,
        int CutChunks, int Sentences, int Functions, int Tables, int Lists, int WithoutContext);
    public sealed record Report(bool Completed, string Source, string PdfSha256, string CorpusSha256,
        int Pages, int Characters, int Dimensions, List<Comparison> Strategies);

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        var ct = context.CancellationToken;
        var output = context.Output;
        await using var stream = typeof(Day21IndexBenchmark).Assembly.GetManifestResourceStream(
            "UniversalAI.Benchmarks.Materials.day21-corpus.json") ?? throw new InvalidDataException("Отсутствует корпус дня 21.");
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        var input = buffer.ToArray();
        var corpus = JsonSerializer.Deserialize<PdfCorpus>(input, ArtifactJson) ?? throw new InvalidDataException("Пустой корпус.");
        var pages = corpus.Documents.SelectMany(d => d.Blocks).GroupBy(b => b.Page)
            .Select(g => string.Join("\n", g.Select(b => b.Text))).ToArray();
        int characters = corpus.Documents.Sum(d => string.Join("\n\n", d.Blocks.Select(b => b.Text)).Length);
        output.WriteLine($"=== Корпус: {pages.Length} страниц PDF, {characters:N0} символов. {Input}");
        output.WriteLine($"=== Эмбеддинги: {Method}");
        var encoder = CorpusEmbedding.Train(pages, ct);
        await Save("encoder.json", encoder);
        await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "corpus.json"), Encoding.UTF8.GetString(input), ct);
        string hash = Convert.ToHexStringLower(SHA256.HashData(input));
        var report = new Report(false, corpus.Source, corpus.Sha256, hash, pages.Length, characters, encoder.Dimensions, []);
        var presentation = new ExperimentPresentation();
        presentation.Stages.Add(new() { Id = "corpus", Title = "Текст и эмбеддинги", Description = Input,
            Metrics = [new("Страниц", $"{pages.Length}"), new("Размерность", $"{encoder.Dimensions}")] });
        await Save("experiment-view.json", presentation);
        await Save("report.json", report);
        var documents = corpus.Documents.Select(d => new DocumentChunking(d)).ToArray();
        foreach (string strategy in new[] { "fixed", "structure" })
        {
            string label = strategy == "fixed" ? $"По {DocumentChunking.FixedSize} символов" : "По заголовкам разделов";
            output.WriteLine($"=== {label}");
            var chunks = documents.SelectMany(doc => doc.Chunks(strategy, corpus.Source, encoder, ct)).ToArray();
            if (chunks.Sum(c => c.Text.Length) != characters ||
                chunks.Any(c => Math.Abs(c.Embedding.Sum(v => (double)v * v) - 1) > 1e-4 || c.Embedding.Any(v => !float.IsFinite(v))))
                throw new InvalidDataException("Проверка покрытия корпуса или нормировки векторов не пройдена.");
            await Save($"index-{strategy}.json", new { schemaVersion = 1, strategy, corpusSha256 = hash,
                encoder = "encoder.json", encoderModel = CorpusEmbedding.Model, encoder.Dimensions, chunks });
            var sizes = chunks.Select(c => c.Text.Length).Order().ToArray();
            int CountCuts(string kind) => chunks.Count(c => c.Cuts.Contains(kind));
            var result = new Comparison(strategy, sizes.Length, sizes[0], Math.Round(sizes.Average(), 1),
                (sizes[(sizes.Length - 1) / 2] + sizes[sizes.Length / 2]) / 2d, sizes[^1],
                chunks.Count(c => c.Cuts.Length > 0), CountCuts("sentence"), CountCuts("function"), CountCuts("table"),
                CountCuts("list"), chunks.Count(c => c.MissingContext.Length > 0));
            report.Strategies.Add(result);
            output.WriteLine($"{result.Count} чанков, размер {result.Min}–{result.Max}, медиана {result.Median}. " +
                $"С разрывом {result.CutChunks}, без контекста {result.WithoutContext}.");
            output.WriteLine($"Предложения {result.Sentences}, функции {result.Functions}, таблицы {result.Tables}, списки {result.Lists}.");
            var example = chunks.FirstOrDefault(c => c.Cuts.Contains("table")) ?? chunks[0];
            output.WriteLine($"Пример {example.ChunkId} · {example.Section} · PDF {example.FirstPage}–{example.LastPage} · " +
                $"символы [{example.Start}, {example.End}). Полный текст и вектор сохранены в index-{strategy}.json.");
            presentation.Stages.Add(new() { Id = strategy, Title = label, Description = example.ChunkId,
                Metrics = [new("Чанков", $"{result.Count}"), new("С разрывом", $"{result.CutChunks}"),
                    new("Без контекста", $"{result.WithoutContext}"), new("Размер", $"{result.Min}–{result.Max}")] });
            await Save("experiment-view.json", presentation);
            await Save("report.json", report);
        }
        await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.md"), Markdown(report), ct);
        await Save("report.json", report with { Completed = true });
        output.WriteLine("ЗАВЕРШЕНО. Оба индекса и общая модель сохранены.");
        return 0;

        Task Save<T>(string file, T value) => SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, file),
            JsonSerializer.Serialize(value, ArtifactJson), ct);
    }

    private static string Markdown(Report r)
    {
        var text = new StringBuilder($"# Индексация документов\n\n{Input}\n\n{r.Pages} страниц, {r.Characters:N0} символов. {Method}\n\n");
        text.AppendLine("| Нарезка | Чанки | Минимум | Среднее | Медиана | Максимум | Любой разрыв | Предложения | Функции | Таблицы | Списки | Без контекста |");
        text.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var s in r.Strategies)
            text.AppendLine($"| {(s.Strategy == "fixed" ? "Фиксированная" : "Разделы")} | {s.Count} | {s.Min} | {s.Mean} | {s.Median} | {s.Max} | {s.CutChunks} | {s.Sentences} | {s.Functions} | {s.Tables} | {s.Lists} | {s.WithoutContext} |");
        text.AppendLine("\nРазмер измерен в символах UTF-16. Каждый чанк учитывается один раз на категорию. Один разрез может затронуть оба соседних чанка.");
        text.AppendLine("\nПредложения оценены по пунктуации абзацев и пунктов списка. Смежные строки таблицы и пункты списка образуют защищённый блок. Функций в выбранных главах нет.");
        text.AppendLine("\nКонтекст теряется, когда текст раздела отделён от заголовка или заголовок остался без текста. Метаданные сохраняют название раздела в обоих индексах.");
        text.AppendLine("\nДля повторного использования нужны index-fixed.json или index-structure.json и encoder.json этого прогона. Координаты отсчитываются от начала соответствующей главы в corpus.json с двумя переводами строки между блоками.");
        return text.ToString();
    }

    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("День 21: --benchmark day21 --auto [--output КАТАЛОГ]. Локальная индексация встроенного корпуса Revit 2011.");
        return Task.FromResult(0);
    }
}
