using System.Text.Json;
using UniversalAI.Benchmarks;
using UniversalAI.Benchmarks.Indexing;

internal static class Day24Checks
{
    public static void Run()
    {
        var q = Day22RagBenchmark.Questions.Single(p => p.Id == "Q10");
        var hits = RevitCitedAnswer.Retrieve(q.Question);
        var windows = hits.Single(h => h.Id == "windows-structure-006532");
        const string glass = "Glass Pane Material | Материал оконного стекла.";
        const string otherPage = "Эти значения не зависят от регистра, а символ подчеркивания можно опускать.";
        var reply = RevitCitedAnswer.Validate(Draft(windows.Id, windows.SourceFile, glass, otherPage), hits);
        Require(reply.Answered && reply.Proposed.Select(c => c.FirstPage).SequenceEqual([317, 318]) &&
            reply.Proposed.All(c => c.Verified && c.FirstPage == c.LastPage), "точные страницы двух цитат из одного многостраничного раздела");
        var invalid = RevitCitedAnswer.Validate(Draft(windows.Id, windows.SourceFile, glass, otherPage.ToUpperInvariant()), hits);
        Require(!invalid.Answered && invalid.Proposed.Count(c => !c.Verbatim) == 1 && !invalid.Text.Contains(glass),
            "одна изменённая цитата блокирует весь ответ");
        Require(!RevitCitedAnswer.Validate(Draft(windows.Id, "другой.pdf", glass), hits).Answered &&
            !RevitCitedAnswer.Validate(Draft("walls-structure-006232", windows.SourceFile, glass), hits).Answered,
            "цитируемый файл и раздел обязаны быть в текущей выдаче");
        Require(!RevitCitedAnswer.Validate("произвольный ответ", hits).Answered &&
            RevitCitedAnswer.Validate("""{"status":"unknown","answer":[]}""", hits).Outcome == "model-unknown",
            "отдельные случаи повреждённого ответа и признания нехватки сведений");
        Require(!RevitCitedAnswer.CanAsk([windows with { Score = 0.719999 }]) && RevitCitedAnswer.CanAsk([windows with { Score = 0.72 }]) &&
            !RevitCitedAnswer.CanAsk(RevitCitedAnswer.Retrieve("Rw(C;Ctr) стеклопакета — дБ?")), "граница допуска 0,72 и запрос вне словаря");
    }

    public static string Draft(string id, string source, params string[] quotes) =>
        JsonSerializer.Serialize(new { status = "answered", answer = quotes.Select(quote => new { chunkId = id, source, quote }) });
    private static void Require(bool passed, string name)
    {
        if (!passed) throw new InvalidDataException("Day24: " + name);
        Console.WriteLine("OK: Day24: " + name);
    }
}
