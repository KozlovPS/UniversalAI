using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniversalAI.Benchmarks;
using UniversalAI.Benchmarks.Indexing;
using UniversalAI.Benchmarks.Runtime;

internal static class Day21Checks
{
    public static async Task RunAsync(BenchmarkRunner runner, FileRunStore store)
    {
        var run = await runner.ExecuteAsync(await runner.CreateAsync("day21", new() { ProviderId = "no-api" }));
        Check(run.Status == RunStatus.Completed && run.CompletedCalls == 0, "изолированный запуск без провайдера чата");
        var json = FileRunStore.Json;
        var corpusText = await Read("corpus.json");
        var corpus = JsonSerializer.Deserialize<PdfCorpus>(corpusText, json)!;
        var encoder = JsonSerializer.Deserialize<CorpusEmbedding>(await Read("encoder.json"), json)!;
        var report = JsonSerializer.Deserialize<Day21IndexBenchmark.Report>(await Read("report.json"), json)!;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(corpusText)));
        Check(report.Completed && report.Pages == 59 && report.CorpusSha256 == hash &&
            report.Strategies.Select(s => s.Strategy).SequenceEqual(["fixed", "structure"]), "исходные страницы и две стратегии");
        var ids = new HashSet<string>();
        foreach (var s in report.Strategies)
        {
            using var index = JsonDocument.Parse(await Read($"index-{s.Strategy}.json"));
            var chunks = index.RootElement.GetProperty("chunks").Deserialize<IndexChunk[]>(json)!;
            Check(index.RootElement.GetProperty("corpusSha256").GetString() == hash &&
                chunks.Length == s.Count && chunks.All(c => ids.Add(c.ChunkId)), "происхождение и уникальность ID");
            foreach (var doc in corpus.Documents)
            {
                var parts = chunks.Where(c => c.Title == doc.Title).ToArray();
                string original = string.Join("\n\n", doc.Blocks.Select(b => b.Text));
                Check(string.Concat(parts.Select(c => c.Text)) == original &&
                    parts.All(c => original[c.Start..c.End] == c.Text && c.Source == corpus.Source &&
                        c.FirstPage <= c.LastPage && c.Section.Length > 0), $"покрытие и координаты — {doc.Title}");
            }
            Check(chunks.All(c => c.Embedding.Length == 32 &&
                Math.Abs(c.Embedding.Sum(v => (double)v * v) - 1) < 1e-4 &&
                c.Embedding.Zip(encoder.Encode(c.Text)).All(p => Math.Abs(p.First - p.Second) < 1e-5)),
                "сохранённый энкодер воспроизводит все векторы");
            Check(s.WithoutContext == chunks.Count(c => c.MissingContext.Length > 0) &&
                s.CutChunks == chunks.Count(c => c.Cuts.Length > 0), "агрегаты подтверждаются записями чанков");
            if (s.Strategy == "fixed")
                Check(s.Max == 1200 && s.Tables > 0 && s.Lists > 0 && s.Sentences > 0 && s.WithoutContext > 0, "фиксированные границы");
            else
                Check(s.CutChunks == 0 && s.WithoutContext == 0 && chunks.Any(c => c.Text.StartsWith("Свойства экземпляра двери") &&
                    c.Text.Contains("Уровень, на котором размещен экземпляр")), "заголовок и строки таблицы остались вместе");
        }
        Console.WriteLine($"Day21 offline: {store.GetDirectory(run.Id)}");
        async Task<string> Read(string name) => await SnapshotFile.ReadAllTextAsync(await store.ArtifactPathAsync(run.Id, name));
    }

    private static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidDataException($"Day21: {description}");
    }
}
