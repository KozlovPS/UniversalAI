using System.Text.Json;
using UniversalAI.Core;
using UniversalAI.Providers;

namespace UniversalAI.Benchmarks.Indexing;

public static class LocalCitedRag
{
    // Keep the question and instructions pinned. The ranked evidence window drops whole sections.
    public static RevitCitedAnswer.Source[] Compact(RevitCitedAnswer.Source[] hits) => hits.Take(1).ToArray();

    private static readonly JsonElement Format = JsonDocument.Parse("""
        {"type":"json_schema","json_schema":{"name":"cited_answer","strict":true,"schema":{
          "type":"object","additionalProperties":false,"required":["status","answer"],
          "properties":{"status":{"type":"string","enum":["answered","unknown"]},"answer":{"type":"array",
          "items":{"type":"object","additionalProperties":false,"required":["source","chunkId","quote"],
          "properties":{"source":{"type":"string"},"chunkId":{"type":"string"},"quote":{"type":"string"}}}}}}}}
        """).RootElement.Clone();

    public static RevitCitedAnswer.Answer Validate(string raw, RevitCitedAnswer.Source[] hits)
    {
        try
        {
            using var json = JsonDocument.Parse(raw);
            var root = json.RootElement;
            if (Fields(root, "status", "answer") && root.GetProperty("status").ValueKind == JsonValueKind.String &&
                root.GetProperty("answer") is { ValueKind: JsonValueKind.Array } claims &&
                claims.EnumerateArray().All(c => Fields(c, "source", "chunkId", "quote") &&
                    c.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.String)))
                return RevitCitedAnswer.Validate(raw, hits);
        }
        catch (JsonException) { }
        return new("invalid-format", RevitCitedAnswer.Insufficient, []);
    }

    private static bool Fields(JsonElement obj, params string[] names) =>
        obj.ValueKind == JsonValueKind.Object && obj.EnumerateObject().Count() == names.Length &&
        names.All(n => obj.TryGetProperty(n, out _));

    public static async Task<RevitCitedAnswer.Answer> AskAsync(IAIProvider provider, ChatRequest request,
        RevitCitedAnswer.Source[] hits, Action<ChatRequest, ChatResult, RevitCitedAnswer.Answer> observed, CancellationToken ct)
    {
        if (!RevitCitedAnswer.CanAsk(hits)) return RevitCitedAnswer.BelowThreshold();
        request.ResponseFormat = Format;
        for (int attempt = 1; ; attempt++)
        {
            var result = await provider.SendMessageAsync(request, ct);
            var answer = Validate(result.Content, hits);
            observed(request, result, answer);
            if (attempt == 2 || answer.Outcome is not ("invalid-format" or "invalid-citation")) return answer;
            var faults = answer.Proposed.Where(c => !c.Verified).Select(c => $"{c.ChunkId}: {c.Error}");
            request.Messages.Add(new() { Role = "user", Content =
                "Проверка отклонила предыдущую попытку (" + answer.Outcome + "). " + string.Join(". ", faults) +
                " Верни ответ по схеме заново. Скопируй цитаты буквально из переданных разделов, включая пунктуацию. При нехватке сведений выбери unknown." });
        }
    }
}
