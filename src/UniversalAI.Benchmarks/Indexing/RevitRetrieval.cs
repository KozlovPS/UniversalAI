using System.Text.RegularExpressions;

namespace UniversalAI.Benchmarks.Indexing;

/// <summary>Retrieval uses document text only. Evaluation labels are owned by the benchmark.</summary>
internal sealed class RevitRetrieval
{
    public const int Candidates = 12;
    public const double Threshold = 0.50;
    public const string Vector = "Вектор";
    public const string Filter = "Вектор + реранкинг";
    public const string Lexical = "BM25";
    public const string Hybrid = "Вектор + BM25";
    public const string Refined = "Гибрид + реранкинг";
    public const string Rewrite = "Гибрид + реранкинг после rewrite";
    public static readonly string[] Modes = [Vector, Filter, Lexical, Hybrid, Refined, Rewrite];
    private static readonly Lazy<RevitRetrieval> Sections = new(() => new(RevitManualIndex.Saved.Value));
    internal static Match[] TopSections(string question) => Sections.Value.Search(question)
        .Single(r => r.Mode == Refined).Ranked.Take(RevitManualIndex.TopK).ToArray();
    public sealed record Match(IndexChunk Chunk, double Cosine, double Bm25, double Score);
    public sealed record Ranking(string Mode, Match[] Ranked);

    private static readonly Regex Words = new(@"[\p{L}\p{Nd}]+(?:_[\p{L}\p{Nd}]+)*", RegexOptions.Compiled);
    private static readonly HashSet<string> Stop = new(("а без бы в во где для до его если и из или их " +
        "к как какая какие какой ли на над не о об он она они от по под при с со то у что это я").Split(' '));
    private readonly RevitManualIndex _index;
    private readonly Dictionary<string, int>[] _terms;
    private readonly Dictionary<string, int>[] _headings;
    private readonly int[] _lengths;
    private readonly Dictionary<string, double> _idf;
    private readonly double _average;

    private static string[] Tokens(string text) => Words.Matches(text.ToLowerInvariant().Replace('ё', 'е'))
        .Select(m => m.Value).Where(t => !Stop.Contains(t)).ToArray();

    // Keep an exact-word channel (including IFC identifiers). A lower-weight Cyrillic
    // prefix channel also matches inflected forms such as «вложенной» and «вложенные».
    private static string? Prefix(string token) =>
        token.Length >= 6 && token.All(c => c is >= 'а' and <= 'я') ? "~" + token[..6] : null;

    public RevitRetrieval(RevitManualIndex index)
    {
        _index = index;
        var documents = index.Chunks.Select(c => Tokens(c.Text)).ToArray();
        _lengths = documents.Select(d => d.Length).ToArray();
        _average = _lengths.Average();
        _terms = documents.Select(CountTerms).ToArray();
        // A fixed chunk can start mid-section. Only use headings actually present in its text.
        _headings = index.Chunks.Select(chunk => CountTerms(chunk.Sections
            .SelectMany(s => s.Split(" / ")).Where(s => chunk.Text.Split('\n').Contains(s, StringComparer.Ordinal))
            .SelectMany(Tokens).ToArray())).ToArray();
        _idf = _terms.SelectMany(d => d.Keys).CountBy(t => t).ToDictionary(p => p.Key,
            p => Math.Log(1 + (documents.Length - p.Value + 0.5) / (p.Value + 0.5)));
    }

    private static Dictionary<string, int> CountTerms(string[] words) =>
        words.Concat(words.Select(Prefix).OfType<string>()).CountBy(w => w).ToDictionary();

    // Project the question into the learned day-21 space and decode its nearest vocabulary
    // terms. Keep the original content words, particularly identifiers unknown to the model.
    public static string RewriteLocally(string question)
    {
        var original = Tokens(question).Distinct().ToArray();
        var model = RevitManualIndex.Encoder.Value;
        var vector = model.Encode(string.Join(" ", original));
        if (vector.All(v => v == 0)) return string.Join(" ", original);
        var expansion = model.Projection.Where(p => p.Key.Length >= 4 && !Stop.Contains(p.Key) && !original.Contains(p.Key))
            .Select(p => (Term: p.Key, Similarity: Similarity(p.Value, vector)))
            .Where(p => p.Similarity > 0).OrderByDescending(p => p.Similarity)
            .ThenBy(p => p.Term, StringComparer.Ordinal).Take(5).Select(p => p.Term);
        return string.Join(" ", original.Concat(expansion));

        static double Similarity(float[] term, float[] query)
        {
            double norm = Math.Sqrt(term.Sum(v => (double)v * v));
            return norm == 0 ? 0 : term.Zip(query).Sum(p => (double)p.First * p.Second) / norm;
        }
    }

    public Ranking[] Search(string query)
    {
        var cosine = _index.Rank(query).ToDictionary(h => h.Id, h => h.Cosine);
        var words = Tokens(query).Distinct().ToArray();
        var queryTerms = words.Select(w => (Term: w, Weight: 1.0))
            .Concat(words.Select(Prefix).OfType<string>().Distinct().Select(w => (Term: w, Weight: 0.55))).ToArray();
        var all = _index.Chunks.Select((chunk, i) =>
        {
            double bm25 = 0, lengthPenalty = 1.2 * (0.25 + 0.75 * _lengths[i] / _average);
            foreach (var (term, weight) in queryTerms)
                if (_terms[i].TryGetValue(term, out int tf))
                {
                    bm25 += weight * _idf[term] * tf * 2.2 / (tf + lengthPenalty);
                    if (_headings[i].ContainsKey(term)) bm25 += 2.0 * weight * _idf[term];
                }
            var similarity = cosine.GetValueOrDefault(chunk.ChunkId);
            return new Match(chunk, similarity, bm25, similarity);
        }).ToArray();
        var vector = cosine.Count == 0 ? [] : Order(all);
        var lexical = Order(all.Where(h => h.Bm25 > 0).Select(h => h with { Score = h.Bm25 }));
        var candidates = vector.Take(Candidates).ToArray();
        var merged = candidates.Select((h, i) => (Hit: h, Score: 1.0 / (11 + i)))
            .Concat(lexical.Take(Candidates).Select((h, i) => (Hit: h, Score: 1.0 / (11 + i))))
            .GroupBy(p => p.Hit.Chunk.ChunkId)
            .Select(g => g.First().Hit with { Score = g.Sum(p => p.Score) });
        var hybrid = Order(merged);
        double bestLexical = lexical.FirstOrDefault()?.Bm25 ?? 0;
        Match[] Rerank(IEnumerable<Match> pool) => Order(pool.Select(h => h with
        {
            Score = 0.35 * Math.Max(0, h.Cosine) + 0.65 * (bestLexical == 0 ? 0 : h.Bm25 / bestLexical)
        }).Where(h => h.Score >= Threshold));
        return [new(Vector, vector), new(Filter, Rerank(candidates)), new(Lexical, lexical), new(Hybrid, hybrid), new(Refined, Rerank(hybrid))];
    }

    private static Match[] Order(IEnumerable<Match> matches) => matches.OrderByDescending(h => h.Score)
        .ThenBy(h => h.Chunk.ChunkId, StringComparer.Ordinal).ToArray();
}
