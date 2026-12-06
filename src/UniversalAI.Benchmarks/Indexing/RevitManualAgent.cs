using UniversalAI.Services;
using UniversalAI.Services.Agents;

namespace UniversalAI.Benchmarks.Indexing;

public sealed class RevitManualAgent(ChatService chat, bool hybrid = false) : IAgent
{
    public string Id => hybrid ? "revit-hybrid" : "revit-manual";
    public string DisplayName => hybrid ? "RAG · гибридный поиск Revit 2011" : "RAG · руководство Revit 2011";
    public string Description => hybrid ? "Ищет по вектору и BM25, пересортировывает кандидатов и передаёт до трёх разделов модели."
        : "Ищет разделы руководства и передаёт их модели вместе с вопросом.";

    public async Task<AgentTurnResult> RunAsync(int conversationId, string content, CancellationToken cancellationToken = default)
    {
        var hits = hybrid ? RevitRetrieval.TopSections(content).Select(h => new RevitManualIndex.Hit(h.Chunk.ChunkId, h.Chunk.Title,
                h.Chunk.Section, h.Chunk.FirstPage, h.Chunk.LastPage, h.Cosine, h.Chunk.Text)).ToArray()
            : RevitManualIndex.Saved.Value.Search(content);
        var turn = await chat.SendMessageAsync(conversationId, content, cancellationToken, RevitManualIndex.WithContext(content, hits));
        return DirectChatAgent.Describe(turn, content);
    }
}
