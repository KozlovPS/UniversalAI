using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using UniversalAI.Benchmarks.Runtime;

namespace UniversalAI.Benchmarks.Indexing;

/// <summary>Frozen artifacts from the measured day 21 run. The encoding space is never retrained on test questions.</summary>
public sealed class RevitManualIndex
{
    public const string RunId = "eb8b766396264cf09b709d2f1a85c7a4";
    public const string IndexHash = "10b70d4cb1e71c3af96dfec9687c8ca66fc2c0e98bdd5ad609363df46f4a0d46";
    public const string EncoderHash = "421d9ae32eda801089e64875c3a404ee06ab2da87ba3c252439ac65d8d0077be";
    public const string FixedHash = "3e46ad1f7e0692283212c388c8ec1b2b94ba0a80e5a8b69ee443b5088b709f40";
    public const int TopK = 3;
    public const string Source = "Руководство пользователя Revit Architecture 2011.pdf";
    internal static Lazy<CorpusEmbedding> Encoder { get; } = new(() => Load<CorpusEmbedding>("structure", "encoder.json", EncoderHash));
    public static Lazy<RevitManualIndex> Saved { get; } = new(() => new("structure", IndexHash));
    public static Lazy<RevitManualIndex> Fixed { get; } = new(() => new("fixed", FixedHash));
    private readonly IndexChunk[] _chunks;
    internal IReadOnlyList<IndexChunk> Chunks => _chunks;
    public sealed record Hit(string Id, string Title, string Section, int FirstPage, int LastPage, double Cosine, string Text);
    private sealed record IndexFile(IndexChunk[] Chunks);

    private RevitManualIndex(string strategy, string hash) =>
        _chunks = Load<IndexFile>(strategy, $"index-{strategy}.json", hash).Chunks;

    private static T Load<T>(string strategy, string name, string hash)
    {
        using var resource = typeof(RevitManualIndex).Assembly.GetManifestResourceStream($"UniversalAI.Benchmarks.Materials.day21-{strategy}.zip")
            ?? throw new InvalidDataException("Отсутствует снимок индекса дня 21.");
        using var archive = new ZipArchive(resource);
        using var entry = (archive.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
        using var bytes = new MemoryStream();
        entry.CopyTo(bytes);
        var data = bytes.ToArray();
        if (Convert.ToHexStringLower(SHA256.HashData(data)) != hash)
            throw new InvalidDataException($"Файл {name} не совпадает с измеренным индексом дня 21.");
        return JsonSerializer.Deserialize<T>(data, FileRunStore.Json) ?? throw new InvalidDataException(name);
    }

    public IndexChunk Get(string id) => _chunks.Single(c => c.ChunkId == id);

    public Hit[] Search(string question) => Rank(question).Take(TopK).ToArray();

    internal Hit[] Rank(string question)
    {
        var vector = Encoder.Value.Encode(question);
        if (vector.All(v => v == 0)) return [];
        return _chunks.Select(c => new Hit(c.ChunkId, c.Title, c.Section, c.FirstPage, c.LastPage,
                c.Embedding.Zip(vector).Sum(pair => (double)pair.First * pair.Second), c.Text))
            .OrderByDescending(h => h.Cosine).ThenBy(h => h.Id, StringComparer.Ordinal).ToArray();
    }

    public static string WithContext(string question, IReadOnlyList<Hit> hits)
    {
        string excerpts = string.Join("\n\n", hits.Select(h =>
            $"[{h.Id}] {Source} · {h.Title} · {h.Section} · PDF {h.FirstPage}–{h.LastPage}\n{h.Text}"));
        return $"Справочные фрагменты руководства:\n{excerpts}\n\nВопрос: {question}";
    }
}
