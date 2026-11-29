using UniversalAI.Core;

namespace UniversalAI.Services.Agents;

public sealed record AgentTurnResult(
    string ProviderName,
    string Model,
    ChatResult Response,
    int ToolRounds,
    IReadOnlyList<AgentModelCallTrace> ModelCalls)
{
    public PreparedContext? Context { get; init; }
    public TaskTurnTrace? Task { get; init; }
    public string? McpError { get; init; }

    public AgentTokenUsage TokenUsage { get; init; } = new(
        0, 0, 0, 0, null, null, null, 0, null, null, null, null);
}
