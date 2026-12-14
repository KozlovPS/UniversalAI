using UniversalAI.Benchmarks;
using UniversalAI.Benchmarks.Indexing;

internal static class Day29Checks
{
    public static void Run()
    {
        var variants = Day29OptimizationBenchmark.Variants;
        var baseline = variants[0];
        Require(variants.Length == 6 && variants.Select(v => v.Id).Distinct().Count() == 6 &&
            variants[1].Model.Replace("Q8_0", "Q4_K_M") == baseline.Model && variants[2].Quantization == baseline.Quantization &&
            variants[3] with { Id = baseline.Id, Window = baseline.Window } == baseline &&
            variants.Skip(4).All(v => v with { Id = baseline.Id, Template = baseline.Template } == baseline), "шесть сопоставимых вариантов");
        var p = Day22RagBenchmark.Questions.Last();
        var input = new NumberedRevitAnswer(p.Question);
        int glass = Array.FindIndex(input.Lines, s => s.StartsWith("Glass Pane Material |")) + 1;
        int sash = Array.FindIndex(input.Lines, s => s.StartsWith("Sash Material |")) + 1;
        var answer = input.Decode($"{{\"lines\":[{glass},{sash}]}}");
        Require(answer.Answered && answer.Proposed.All(c => c.Verified && c.FirstPage == 317) &&
            Day29OptimizationBenchmark.Grade(p, answer).Correct, "номера реальных строк восстанавливают обе цитаты и страницу 317");
        Require(!Day29OptimizationBenchmark.Grade(p, input.Decode($"{{\"lines\":[{glass}]}}")).Correct &&
            !Day29OptimizationBenchmark.Grade(p, input.Decode($"{{\"lines\":[1,{glass},{sash}]}}")).Correct,
            "неполный ответ и посторонняя строка снижают оценку");
        foreach (var raw in new[] { "{}", """{"lines":[0]}""", """{"lines":[1,1]}""", """{"lines":["2"]}""", """{"lines":[],"extra":1}""" })
            Require(input.Decode(raw).Outcome == "invalid-format", "ошибочный формат отклонён");
        Require(input.Decode("""{"lines":[]}""").Outcome == "model-unknown" &&
            input.Request(baseline.Model, baseline.Template).ResponseFormat?.GetProperty("json_schema").GetProperty("strict").GetBoolean() == true,
            "режим отказа и строгая схема");
        var series = variants.Select((v, i) => new Day29OptimizationBenchmark.Series(v, NumberedRevitAnswer.Prompt(v.Template),
            Day22RagBenchmark.Questions.Select((q, n) => new Day29OptimizationBenchmark.Row(q.Id, q.Question, q.Expected, "test")
            { Correct = i != 2 || n != 0, FirstContentMs = i == 1 ? 1 : 100 - i, TokensPerSecond = 5, SampledRamBytes = 10 }).ToList())
            { PeakWorkingSetBytes = i == 1 ? 110 : i == 2 ? 40 : i == 5 ? 105 : 100 }).ToList();
        Require(Day29OptimizationBenchmark.Select(series)?.Id == "checklist", "сначала качество, затем допуск RAM и время до первого фрагмента");
        series[0].Rows.RemoveAt(0);
        Require(Day29OptimizationBenchmark.Select(series) == null, "частичный прогон не выбирает победителя");
    }

    private static void Require(bool ok, string description)
    {
        if (!ok) throw new InvalidDataException("Day29: " + description);
        Console.WriteLine("OK: Day29: " + description);
    }
}
