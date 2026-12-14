using System.Text.Json;
using UniversalAI.Core;

namespace UniversalAI.Benchmarks.Indexing;

/// <summary>Local extractive RAG. The model selects passages and the application quotes the original text.</summary>
public sealed class NumberedRevitAnswer
{
    public const string Basic = "Базовый", Role = "Роль эксперта", Checklist = "Проверка полноты";
    public const string Instructions = """
        Ответь на вопрос по разделу руководства Revit. Выбери номера строк, которые прямо отвечают на вопрос.
        Верни JSON {"lines":[номера строк]}. Если прямого ответа нет, верни {"lines":[]}.
        """;
    private static readonly JsonElement Schema = JsonSerializer.Deserialize<JsonElement>("""
        {"type":"json_schema","json_schema":{"name":"selected_lines","strict":true,"schema":{
         "type":"object","properties":{"lines":{"type":"array","items":{"type":"integer"}}},
         "required":["lines"],"additionalProperties":false}}}
        """);
    public static string Prompt(string template) => template switch
    {
        Basic => Instructions,
        Role => "Ты опытный консультант Autodesk Revit. " + Instructions,
        Checklist => Instructions + "\nСначала выдели все части вопроса. Для каждой выбери прямое подтверждение. " +
            "Проверь, что отражены все условия и направления. Включай только строки, нужные для ответа. Выведи только JSON.",
        _ => throw new ArgumentOutOfRangeException(nameof(template))
    };

    public RevitCitedAnswer.Source[] Sources { get; }
    public string[] Lines { get; }
    public string Question { get; }
    public NumberedRevitAnswer(string question)
    {
        Question = question;
        Sources = LocalCitedRag.Compact(RevitCitedAnswer.Retrieve(question));
        Lines = Sources.FirstOrDefault()?.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
    }

    public ChatRequest Request(string model, string template) => new()
    {
        Model = model, Temperature = 0, Seed = 29, ResponseFormat = Schema,
        Messages = [new() { Role = "system", Content = Prompt(template) }, new() { Role = "user",
            Content = Question + "\n\nРаздел руководства\n" + string.Join("\n", Lines.Select((line, i) => $"[{i + 1}] {line}")) }]
    };

    public RevitCitedAnswer.Answer Decode(string raw)
    {
        if (!RevitCitedAnswer.CanAsk(Sources)) return RevitCitedAnswer.BelowThreshold();
        try
        {
            using var json = JsonDocument.Parse(raw);
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 1 &&
                root.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
            {
                var ids = new List<int>();
                foreach (var value in lines.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int id) ||
                        id < 1 || id > Lines.Length || ids.Contains(id)) return Invalid();
                    ids.Add(id);
                }
                var source = Sources[0];
                var draft = JsonSerializer.Serialize(new { status = ids.Count == 0 ? "unknown" : "answered",
                    answer = ids.Select(id => new { source = source.SourceFile, chunkId = source.Id, quote = Lines[id - 1] }) });
                return RevitCitedAnswer.Validate(draft, Sources);
            }
        }
        catch (JsonException) { }
        return Invalid();

        static RevitCitedAnswer.Answer Invalid() => new("invalid-format", RevitCitedAnswer.Insufficient, []);
    }
}
