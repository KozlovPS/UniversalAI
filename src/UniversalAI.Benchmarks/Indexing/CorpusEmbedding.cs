using System.Text.RegularExpressions;
using MathNet.Numerics.LinearAlgebra.Double;

namespace UniversalAI.Benchmarks.Indexing;

/// <summary>LSA trained on PDF pages. Both chunkers and subsequent queries use the same projection.</summary>
public sealed record CorpusEmbedding(int Dimensions, Dictionary<string, float[]> Projection)
{
    public const string Model = "LSA TF-IDF";
    private static readonly Regex Words = new(@"[\p{L}\p{Nd}]+", RegexOptions.Compiled);

    private static Dictionary<string, int> Counts(string text) => Words.Matches(text.ToLowerInvariant())
        .Select(match => match.Value).CountBy(word => word).ToDictionary();

    public static CorpusEmbedding Train(IEnumerable<string> pages, CancellationToken ct)
    {
        var counts = pages.Select(Counts).ToArray();
        var frequencies = counts.SelectMany(page => page.Keys).CountBy(word => word)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        var terms = frequencies.Select((pair, i) => (pair.Key, i)).ToDictionary();
        var idf = frequencies.Select(pair => 1 + Math.Log((1d + counts.Length) / (1 + pair.Value))).ToArray();
        var matrix = DenseMatrix.Create(counts.Length, terms.Count, 0);
        for (int i = 0; i < counts.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (word, count) in counts[i])
            {
                int j = terms[word];
                matrix[i, j] = (1 + Math.Log(count)) * idf[j];
            }
            matrix.SetRow(i, matrix.Row(i).Normalize(2));
        }
        // The small page-by-page Gram matrix avoids a vocabulary-sized square decomposition.
        var gram = matrix.TransposeAndMultiply(matrix).Svd();
        int dimensions = Math.Min(32, gram.S.Count(value => value > gram.S[0] * 1e-10));
        var basis = matrix.TransposeThisAndMultiply(gram.U.SubMatrix(0, counts.Length, 0, dimensions));
        var rows = new Dictionary<string, float[]>(StringComparer.Ordinal);
        foreach (var (term, j) in terms)
        {
            ct.ThrowIfCancellationRequested();
            var weights = new float[dimensions];
            for (int k = 0; k < dimensions; k++)
                weights[k] = (float)(idf[j] * basis[j, k] / Math.Sqrt(gram.S[k]));
            rows.Add(term, weights);
        }
        return new(dimensions, rows);
    }

    public float[] Encode(string text)
    {
        var vector = new float[Dimensions];
        foreach (var (word, count) in Counts(text))
        {
            if (!Projection.TryGetValue(word, out var weights)) continue;
            float tf = (float)(1 + Math.Log(count));
            for (int k = 0; k < Dimensions; k++) vector[k] += tf * weights[k];
        }
        double norm = Math.Sqrt(vector.Sum(x => (double)x * x));
        if (norm > 0)
            for (int k = 0; k < Dimensions; k++) vector[k] = (float)(vector[k] / norm);
        return vector;
    }
}
