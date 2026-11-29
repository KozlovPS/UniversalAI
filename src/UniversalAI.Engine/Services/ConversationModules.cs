using System.Text.Json;
using System.Text.Json.Serialization;
using UniversalAI.Data.Entities;
using UniversalAI.Services.Reports;

namespace UniversalAI.Services;

/// <summary>Explicit attachments are independent of stored module data and agent selection.</summary>
public sealed record ConversationModules(bool Tasks = false, bool Personalization = false, bool Invariants = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? McpServerId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PendingManualReportCommand? PendingManualReport { get; init; }

    internal static void ClearPendingManualReport(ConversationEntity conversation)
    {
        if (conversation.ModulesJson == "{}")
            return;
        var modules = Resolve(conversation);
        if (modules.PendingManualReport != null)
            conversation.ModulesJson = JsonSerializer.Serialize(modules with { PendingManualReport = null });
    }

    public static ConversationModules Resolve(ConversationEntity conversation)
    {
        // Preserve existing conversations and direct benchmark snapshots until the first explicit selection.
        if (conversation.ModulesJson != "{}")
            return JsonSerializer.Deserialize<ConversationModules>(conversation.ModulesJson)
                ?? throw new InvalidDataException("Настройки возможностей диалога повреждены.");
        return new(conversation.TaskStateJson != "null" || conversation.AgentId == "task",
            Context.UserProfileMemory.Parse(conversation.UserProfileJson).Enabled,
            conversation.InvariantStateJson != "{}" || conversation.AgentId == "invariants");
    }
}
