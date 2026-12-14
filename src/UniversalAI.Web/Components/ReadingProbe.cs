using UniversalAI.Benchmarks;
using UniversalAI.Core;

namespace UniversalAI.Web.Components;

/// <summary>Split the recorded prompt, never reconstruct a story from the current scenario.</summary>
public sealed record ReadingProbe(string Story, string Question, string Instruction, int Length,
    string Previous, string Added, bool IsShort, string Title, string Change, Day26HardwareBenchmark.Sample? Sample, double? ShortMs)
{
    public bool Rejected => Sample is { Stage: "Переполнение" } row &&
        Day26HardwareBenchmark.IsContextRejection(row.HttpStatus, row.RawResponse);

    public static ReadingProbe? From(ChatRequest request, int number, Day26HardwareBenchmark.Report? report,
        ReadingProbe? previous = null)
    {
        if (request.Messages is not [{ Role: "user", Content: { } text }]) return null;
        bool legacy = text.StartsWith("Read the inventory report.", StringComparison.Ordinal);
        if (!legacy && !text.StartsWith(Day26Story.Opening, StringComparison.Ordinal)) return null;
        var instruction = legacy ? "Answer in one sentence." : Day26Story.Instruction;
        var split = legacy ? " What colour is the folder in the final box?" : "\n\n";
        int end = text.LastIndexOf(split, StringComparison.Ordinal);
        if (end < 0 || !text.EndsWith(" " + instruction, StringComparison.Ordinal)) return null;
        string story = text[..end].TrimEnd();
        string question = text[end..^(instruction.Length + 1)].Trim();
        if (question.Length == 0) return null;

        var sample = report?.Rows.ElementAtOrDefault(number - 1);
        if (sample?.Model != request.Model) sample = null;
        double? shortMs = report?.Rows.Take(number - 1)
            .FirstOrDefault(row => row.Model == request.Model && row.Stage == "Короткий вход")?.PromptMs;
        var previousText = previous?.Story ?? "";
        if (legacy)
        {
            int finalBox = previousText.LastIndexOf("The final box", StringComparison.Ordinal);
            if (finalBox >= 0) previousText = previousText[..finalBox].TrimEnd();
        }
        if (!story.StartsWith(previousText, StringComparison.Ordinal)) previousText = "";
        string added = story[previousText.Length..].TrimStart();
        bool limit = question == Day26Story.LimitQuestion || sample?.Stage == "Переполнение";
        var part = Day26Story.Parts.FirstOrDefault(p => p.Question == question);
        bool isShort = legacy ? !story.Contains("\nBox 1 ") : story == Day26Story.Opening;
        string title = limit ? "Предел длины текста" : isShort ? "Короткий текст" :
            part?.Window > 0 ? part.Title : "Длинный текст";
        string change = previousText.Length == 0 ? "Начало рассказа" : $"Новая глава · +{story.Length - previousText.Length:N0} симв.";
        if (question == Day26Story.LimitQuestion)
            change = "Проверка предела · 4 копии рассказа в одном запросе";
        else if (legacy)
            change = $"Ведомость · строк о коробках — {story.Count(c => c == '\n') - 1}";
        else if (story != Day26Story.Opening && part?.Window == 0)
        {
            int count = story.Count(c => c == '\n') / 2;
            int extra = count - previousText.Count(c => c == '\n') / 2;
            change = $"Добавлено повторов абзаца — {extra} · всего {count}";
        }
        return new(story, question, instruction, text.Length, previousText, added, isShort, title, change, sample, shortMs);
    }
}
