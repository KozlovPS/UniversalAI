using UniversalAI.Benchmarks;
using UniversalAI.Benchmarks.Indexing;
using UniversalAI.Core;
using UniversalAI.Core.Capabilities;
using UniversalAI.Providers;
using UniversalAI.Web.Components;

internal static class Day28Checks
{
    public static async Task RunAsync()
    {
        var archive = Day28LocalRagBenchmark.LoadReference();
        var grades = Day28LocalRagBenchmark.Probes.Zip(archive.Rows, (p, r) =>
            Day28LocalRagBenchmark.CloudResult(p, RevitCitedAnswer.Retrieve(p.Question), r)).ToArray();
        Require(grades.Take(10).Count(r => r.Correct == true) == 9 &&
            grades.Skip(10).Count(r => r.Reply?.Outcome == "model-unknown") == 5, "15 облачных ответов привязаны к исходным запросам и индексу");
        var probe = Day22RagBenchmark.Questions[0];
        var hits = RevitCitedAnswer.Retrieve(probe.Question);
        var compact = LocalCitedRag.Compact(hits);
        Require(compact.Length == 1 && compact[0] == hits[0], "в окно попадает наиболее релевантный раздел целиком");
        const string unknown = """{"status":"unknown","answer":[]}""";
        const string extra = """{"status":"unknown","answer":[],"extra":1}""";
        Require(LocalCitedRag.Validate(extra, compact).Outcome == "invalid-format" &&
            LocalCitedRag.Validate("```json\n" + unknown + "\n```", compact).Outcome == "invalid-format" &&
            LocalCitedRag.Validate("""{"status":"unknown","answer":[],"status":"unknown"}""", compact).Outcome == "invalid-format",
            "строгая проверка отклоняет лишний ключ, Markdown и повторное поле");
        var missing = Day24Checks.Draft(hits[1].Id, hits[1].SourceFile, hits[1].Text);
        var retry = new Replies(missing, archive.Rows[0].Raw);
        var checks = new List<string>();
        var result = await LocalCitedRag.AskAsync(retry, RevitCitedAnswer.Request("local", probe.Question, compact), compact,
            (request, _, a) =>
            {
                checks.Add(a.Outcome);
                Require(request.ResponseFormat?.GetProperty("json_schema").GetProperty("strict").GetBoolean() == true &&
                    request.MaxTokens == null && request.Messages[1].Content.Contains(probe.Question), "схема и вопрос сохраняются при повторе");
            }, default);
        Require(result.Answered && checks.SequenceEqual(["invalid-citation", "answered"]), "цитата удалённого раздела вызывает ровно один ретрай");
        foreach (var (provider, expected, calls) in new[] {
            (new Replies(unknown), "model-unknown", 1), (new Replies(extra, extra), "invalid-format", 2) })
        {
            var answer = await LocalCitedRag.AskAsync(provider, RevitCitedAnswer.Request("local", probe.Question, compact), compact, (_, _, _) => { }, default);
            Require(answer.Outcome == expected && provider.Calls == calls, "осознанный отказ завершается сразу, повторная ошибка остаётся ошибкой");
        }
        var unused = new Replies();
        var weak = await LocalCitedRag.AskAsync(unused, new(), [], (_, _, _) => { }, default);
        Require(weak.Outcome == "below-threshold" && unused.Calls == 0, "пустая выдача не вызывает модель");
        CheckJournal(probe, hits, archive.Rows[0].Raw);
    }

    private static void CheckJournal(Day22RagBenchmark.Probe probe, RevitCitedAnswer.Source[] hits, string raw)
    {
        var row = new Day28LocalRagBenchmark.Row(probe.Id, probe.Question, probe.Expected, false, hits);
        var report = new Day28LocalRagBenchmark.Report("local", "archive", "test", [row]);
        var full = new Day28LocalRagBenchmark.Observation(Day28LocalRagBenchmark.Full, hits.Select(h => h.Id).ToArray(), true)
        {
            Reply = RevitCitedAnswer.Validate(raw, hits), Correct = true
        };
        full.Attempts.Add(new(raw, "answered", 123, 45));
        row.Measurements.Add(full);
        var call = new ExperimentViewData.Call(1, "execution", "answer", RevitCitedAnswer.Request("local", probe.Question, hits),
            new() { Content = raw }, null, 2);
        var original = call.Request.Messages[1].Content;
        var rag = RagExchange.From(call, report, [])!;
        Require(rag.Question == probe.Question && rag.Sources.Select(s => s.Text).SequenceEqual(hits.Select(h => h.Text))
            && rag.Quotes.First().Pages == "277" && rag.Correct == true && !rag.Compact && original == call.Request.Messages[1].Content,
            "журнал показывает вопрос, все точные фрагменты PDF и страницы подтверждённых цитат без изменения записи");
        var other = RagExchange.From(call with { Response = new() { Content = """{"status":"unknown","answer":[]}""" } }, report, []);
        Require(other is { Unknown: true, Correct: null, Reply: null } && RagExchange.From(call, null, [])?.Sources[0].Pages == null,
            "неподтверждённой попытке не присваиваются оценка и страницы другого ответа");

        var single = RevitCitedAnswer.Request("local", probe.Question, [hits[0]]);
        var first = call with { Request = single, Response = null };
        first = first with { Rag = RagExchange.From(first, null, []) };
        var second = first with { Number = 2, Request = RevitCitedAnswer.Request("local", probe.Question, [hits[0]]) };
        second.Request.Messages.Add(new() { Role = "user", Content = "Исправь цитату" });
        second = second with { Rag = RagExchange.From(second, null, [first]) };
        var compact = RagExchange.From(first with { Number = 3 }, null, [first, second]);
        Require(first.Rag is { Compact: false } && second.Rag is { Compact: false, Retry: "Исправь цитату" }
            && second.Rag.Question == probe.Question && compact is { Compact: true, Retry: null },
            "один раздел в полной выдаче, повтор и компактная выдача различаются");
        var malformed = RevitCitedAnswer.Request("local", probe.Question, hits);
        malformed.Messages[1] = new() { Role = "user", Content = "{broken" };
        Require(RagExchange.From(first with { Request = malformed }, report, []) == null, "неполный запрос доступен в исходном виде");
    }

    private sealed class Replies(params string[] responses) : IAIProvider
    {
        public int Calls { get; private set; }
        public string Name => "day28-test";
        public ProviderCapabilities Capabilities { get; } = new() { SupportsJsonSchema = true };
        public Task<ChatResult> SendMessageAsync(ChatRequest request, CancellationToken ct = default) =>
            Task.FromResult(new ChatResult { Content = responses[Calls++] });
        public IAsyncEnumerable<string> StreamMessageAsync(ChatRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static void Require(bool ok, string description)
    {
        if (!ok) throw new InvalidDataException("Day28: " + description);
        Console.WriteLine("OK: Day28: " + description);
    }
}
