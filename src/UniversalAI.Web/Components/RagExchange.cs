using System.Text.Json;
using UniversalAI.Benchmarks;
using UniversalAI.Benchmarks.Indexing;
using UniversalAI.Benchmarks.Runtime;

namespace UniversalAI.Web.Components;

/// <summary>Day 28 playback reads the saved request and verdict, without running retrieval or grading again.</summary>
public sealed record RagExchange(string Question, RagExchange.Source[] Sources, string? Id, bool Trap, bool Compact,
    string? Retry, string? Expected, bool? Correct, string? Validation, RevitCitedAnswer.Answer? Reply,
    RagExchange.Quote[] Quotes, bool Unknown)
{
    public sealed record Source(string ChunkId, string SourceFile, string Section, string Text, string? Pages);
    public sealed record Quote(string Source, string ChunkId, string Text, string? Pages);
    private sealed record Fragment(string ChunkId, string Source, string Section, string Text);
    private sealed record Input(string Question, Fragment[] Sources);
    private sealed record Claim(string Source, string ChunkId, string Quote);
    private sealed record Draft(string Status, Claim[] Answer);

    public string Mode => Compact ? "Лучший раздел" : "Полная выдача";
    public string Label => (Id == null ? "" : $"{Id} · ") + Mode + (Retry == null ? "" : " · Повтор");
    public int TextLength => Sources.Sum(s => s.Text.Length);
    public string Verdict => Validation switch
    {
        "invalid-format" => "Нарушен формат ответа",
        "invalid-citation" => "Цитата не прошла проверку",
        "model-unknown" when Correct == true => "Верный отказ",
        "model-unknown" => "Модель не нашла ответ",
        _ => Correct switch { true => "Все факты подтверждены", false => Trap ? "Ответ на ловушку" : "Подтверждены не все факты", _ => "Оценка не сохранена" }
    };

    public static RagExchange? From(ExperimentViewData.Call call, Day28LocalRagBenchmark.Report? report,
        IReadOnlyList<ExperimentViewData.Call> prior)
    {
        var users = call.Request.Messages.Where(m => m.Role == "user").ToArray();
        if (users.Length == 0) return null;
        var input = Read<Input>(users[0].Content);
        if (input is not { Question.Length: > 0, Sources: not null } ||
            input.Sources.Any(s => s is not { ChunkId: not null, Source: not null, Section: not null, Text: not null })) return null;

        var row = report?.Rows.FirstOrDefault(r => r.Question == input.Question);
        var sources = input.Sources.Select(s =>
        {
            var hit = row?.Retrieved.FirstOrDefault(h => h.Id == s.ChunkId && h.Text == s.Text &&
                h.SourceFile == s.Source && h.Section == s.Section);
            string? pages = hit == null ? null : hit.FirstPage == hit.LastPage ? $"{hit.FirstPage}" : $"{hit.FirstPage}–{hit.LastPage}";
            return new Source(s.ChunkId, s.Source, s.Section, s.Text, pages);
        }).ToArray();

        // Full retrieval can itself contain just one section. A retry adds a user instruction
        // to the same request, so count only the first attempt of each mode for this question.
        int started = prior.Count(c => c.Rag is { Retry: null } r && r.Question == input.Question);
        bool compact = row?.Retrieved.Length > 1 ? sources.Length == 1 : started >= (users.Length > 1 ? 2 : 1);
        string mode = compact ? Day28LocalRagBenchmark.Compact : Day28LocalRagBenchmark.Full;
        var measurement = row?.Measurements.FirstOrDefault(m => m.Mode == mode &&
            m.Sections.SequenceEqual(sources.Select(s => s.ChunkId)));
        var attempt = measurement?.Attempts.ElementAtOrDefault(users.Length - 1);
        var raw = call.Response?.Content;
        if (raw == null || attempt?.Raw != raw) attempt = null;
        var final = attempt != null && measurement!.Attempts.Count == users.Length ? measurement.Reply : null;
        var draft = Read<Draft>(raw);
        var quotes = new List<Quote>();
        foreach (var claim in draft?.Answer ?? [])
        {
            if (claim is not { Source: not null, ChunkId: not null, Quote: not null }) continue;
            var verified = final?.Proposed.FirstOrDefault(c => c.Verified && c.ChunkId == claim.ChunkId &&
                c.Source == claim.Source && c.Quote == claim.Quote);
            quotes.Add(new(claim.Source, claim.ChunkId, claim.Quote, verified?.PageLabel));
        }
        return new(input.Question, sources, row?.Id, row?.Trap == true, compact, users.ElementAtOrDefault(1)?.Content,
            row?.Expected, final == null ? null : measurement!.Correct, attempt?.Validation, final, quotes.ToArray(),
            draft is { Status: "unknown", Answer.Length: 0 });
    }

    private static T? Read<T>(string? value) where T : class
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try { return JsonSerializer.Deserialize<T>(value, FileRunStore.Json); }
        catch (JsonException) { return null; }
    }
}
