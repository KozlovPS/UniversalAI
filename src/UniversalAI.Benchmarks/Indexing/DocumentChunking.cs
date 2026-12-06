using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace UniversalAI.Benchmarks.Indexing;

public sealed record PdfCorpus(string Source, string Sha256, List<CorpusDocument> Documents);
public sealed record CorpusDocument(string Id, string Title, List<CorpusBlock> Blocks);
public sealed record CorpusBlock(int Page, string Kind, string Text);
public sealed record IndexChunk([property: JsonPropertyName("chunk_id")] string ChunkId, string Source,
    string Title, string Section, string[] Sections, int FirstPage, int LastPage, int Start, int End,
    string Text, string[] Cuts, string[] MissingContext, float[] Embedding);

internal sealed class DocumentChunking
{
    public const int FixedSize = 1200;
    private sealed record Span(int Start, int End, string Kind)
    {
        public bool ContainsBoundary(int boundary) => Start < boundary && boundary < End;
        public bool Overlaps(int start, int end) => Start < end && start < End;
    }

    private sealed record Section(int Start, int BodyStart, int End, string Title);
    private readonly List<Span> _units = [];
    private readonly List<(Span Span, CorpusBlock Block)> _blocks = [];
    private readonly List<Section> _sections = [];
    private readonly CorpusDocument _document;
    private readonly string _text;
    // Keep references such as "стр. 36" inside their sentence. Sentence detection is heuristic.
    private static readonly Regex Sentences = new(@"[.!?…]+[»""”)]*(?=\s+|$)", RegexOptions.Compiled);

    public DocumentChunking(CorpusDocument document)
    {
        _document = document;
        var text = new StringBuilder();
        foreach (var block in document.Blocks)
        {
            if (text.Length > 0) text.Append("\n\n");
            int start = text.Length;
            text.Append(block.Text);
            _blocks.Add((new(start, text.Length, block.Kind), block));
            if (block.Kind is "paragraph" or "list")
            {
                int sentence = 0;
                foreach (Match stop in Sentences.Matches(block.Text))
                {
                    if (block.Text.AsSpan(0, stop.Index).EndsWith("стр", StringComparison.OrdinalIgnoreCase)) continue;
                    if (block.Kind == "list" && int.TryParse(block.Text.AsSpan(0, stop.Index), out _)) continue;
                    int end = stop.Index + stop.Length;
                    AddSentence(sentence, end);
                    sentence = end;
                }
                AddSentence(sentence, block.Text.Length);
                void AddSentence(int from, int to)
                {
                    while (from < to && char.IsWhiteSpace(block.Text[from])) from++;
                    if (from < to) _units.Add(new(start + from, start + to, "sentence"));
                }
            }
        }
        _text = text.ToString();
        // Consecutive rows/items (including page continuations) form one protected unit.
        for (int i = 0; i < _blocks.Count;)
        {
            int first = i++;
            var span = _blocks[first].Span;
            if (span.Kind is not ("list" or "table" or "function")) continue;
            if (span.Kind != "function")
                while (i < _blocks.Count && _blocks[i].Span.Kind == span.Kind) i++;
            _units.Add(new(span.Start, _blocks[i-1].Span.End, span.Kind));
        }
        for (int i = 0; i < _blocks.Count;)
        {
            int first = i;
            var headings = new List<string>();
            while (i < _blocks.Count && _blocks[i].Span.Kind == "heading") headings.Add(_blocks[i++].Block.Text);
            int body = i == _blocks.Count ? _text.Length : _blocks[i].Span.Start;
            while (i < _blocks.Count && _blocks[i].Span.Kind != "heading") i++;
            int end = i == _blocks.Count ? _text.Length : _blocks[i].Span.Start;
            _sections.Add(new(_blocks[first].Span.Start, body, end, headings.Count == 0 ? document.Title : string.Join(" / ", headings)));
        }
    }

    public IEnumerable<IndexChunk> Chunks(string strategy, string source, CorpusEmbedding encoder, CancellationToken ct)
    {
        IEnumerable<(int Start, int End)> ranges = strategy switch
        {
            "fixed" => Enumerable.Range(0, (_text.Length + FixedSize - 1) / FixedSize)
                .Select(i => (i * FixedSize, Math.Min((i + 1) * FixedSize, _text.Length))),
            "structure" => _sections.Select(s => (s.Start, s.End)),
            _ => throw new ArgumentOutOfRangeException(nameof(strategy))
        };
        foreach (var (start, end) in ranges)
        {
            ct.ThrowIfCancellationRequested();
            string content = _text[start..end];
            var blocks = _blocks.Where(b => b.Span.Overlaps(start, end)).ToArray();
            var sections = _sections.Where(s => s.Start < end && start < s.End).ToArray();
            var cuts = _units.Where(unit => unit.ContainsBoundary(start) || unit.ContainsBoundary(end))
                .Select(unit => unit.Kind).Distinct().Order().ToArray();
            var missing = new List<string>();
            foreach (var section in sections)
            {
                bool hasBody = blocks.Any(b => b.Span.Start >= section.BodyStart && b.Span.Start < section.End && b.Span.Kind != "heading");
                if (section.BodyStart > section.Start &&
                    ((hasBody && start > section.Start) || (!hasBody && section.BodyStart < section.End && end <= section.BodyStart)))
                    missing.Add(section.Title);
            }
            if (_units.Any(unit => unit.Kind == "function" && unit.ContainsBoundary(start)))
                missing.Add("Фрагмент функции без сигнатуры");
            string[] titles = sections.Select(s => s.Title).Distinct().ToArray();
            yield return new($"{_document.Id}-{strategy}-{start:D6}", source, _document.Title, titles[0], titles,
                blocks.First().Block.Page, blocks.Last().Block.Page, start, end, content, cuts, missing.ToArray(), encoder.Encode(content));
        }
    }
}
