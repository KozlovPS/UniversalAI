using System.Text.Json;
using UniversalAI.Core;
using UniversalAI.Services.Agents;
using UniversalAI.Services.Mcp;
using UniversalAI.Services.Reports;

namespace UniversalAI.Services.Orchestration;

public enum McpOrchestrationMode { FullReport, Status, ShowSaved }

public sealed record McpExportTarget(string Path, string FileName);

public sealed record McpOrchestrationConnection(McpServerProbe Probe, bool Closed = false, string? CloseError = null,
    int? OwnedProcessId = null, bool? OwnedProcessExited = null);

public sealed record McpOrchestrationTool(string PublishedName, string ServerId, string OriginalName,
    ChatFunctionDefinition Definition);

public sealed record McpOrchestrationStep(string PublishedName, string OriginalName, string ServerId, string Title,
    ManualReportStepStatus Status, string Detail, IReadOnlyList<ChatToolCall> Proposals,
    JsonElement? Arguments = null, JsonElement? McpResult = null);

public sealed record McpOrchestrationResult(string Answer, IReadOnlyList<McpOrchestrationStep> Steps,
    IReadOnlyList<McpOrchestrationConnection> Connections, IReadOnlyList<McpOrchestrationTool> Catalog,
    ManualReportSummary? Summary, string? ExportFile, SavedManualReport? Saved, IReadOnlyList<AgentModelCallTrace> ModelCalls);
