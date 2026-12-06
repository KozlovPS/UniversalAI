using System.Text.Json.Serialization;

using UniversalAI.Services.Orchestration;
using UniversalAI.Services.Reports;

namespace UniversalAI.Core;

public class ChatMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = "";

    [JsonPropertyName("content")]
    public string Content { get; set; } = "";

    [JsonPropertyName("retrieval_question")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RetrievalQuestion { get; set; }

    [JsonPropertyName("tool_calls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ChatToolCall>? ToolCalls { get; set; }

    [JsonPropertyName("tool_call_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolCallId { get; set; }

    [JsonPropertyName("function_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FunctionName { get; set; }

    [JsonPropertyName("functions_state_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FunctionsStateId { get; set; }

    [JsonPropertyName("tool_execution")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolExecutionInfo? ToolExecution { get; set; }

    [JsonPropertyName("manual_report")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ManualReportChatEvidence? ManualReport { get; set; }

    [JsonPropertyName("mcp_orchestration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public McpOrchestrationChatEvidence? McpOrchestration { get; set; }

    // Usage for the completed assistant turn. Stored in PayloadJson so the
    // console can show conversation-wide totals after the app is restarted.
    // Providers intentionally do not map these fields into API messages.
    [JsonPropertyName("usage_model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UsageModel { get; set; }

    [JsonPropertyName("usage_prompt_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UsagePromptTokens { get; set; }

    [JsonPropertyName("usage_completion_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UsageCompletionTokens { get; set; }
}

/// <summary>Display metadata saved with the result. Providers send the actual tool message separately.</summary>
public sealed record ToolExecutionInfo(string Arguments, string Source, string? ServerId, string? ServerName,
    string? Path, bool IsError);
