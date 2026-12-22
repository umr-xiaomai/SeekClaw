using System.Text.Json.Nodes;
using SeekClaw.Runtime.Presentation;
using SeekClaw.Runtime.Goals;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;

namespace SeekClaw.Runtime.Events;

/// <summary>
/// Base type for every event flowing through the runtime event bus.
/// The renderer (CLI/GUI/Web) consumes these; the runtime never touches the console.
/// </summary>
public abstract record RuntimeEvent
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

// ---------------------------------------------------------------- turn lifecycle

public sealed record TurnStartedEvent(string SessionId, string UserInput) : RuntimeEvent;

public sealed record SessionGoalChangedEvent(SessionGoal Goal) : RuntimeEvent;

public sealed record UserSteerEvent(string Instruction) : RuntimeEvent;

public sealed record TurnCompletedEvent(string SessionId, bool Cancelled, string? Error) : RuntimeEvent;

/// <summary>High-level agent status: Thinking, Reading files, Searching, Editing, Building, Verifying…</summary>
public sealed record StatusEvent(string Status, string? Detail = null) : RuntimeEvent;

// ---------------------------------------------------------------- streaming

public sealed record AssistantTextDeltaEvent(string Delta) : RuntimeEvent;

/// <summary>Replace only the current uncommitted stream when its model request is retried.</summary>
public sealed record AssistantStreamResetEvent(
    string ModelRef, int TextLength, int ThinkingLength, bool ContextCompactionRetry = false) : RuntimeEvent;

public sealed record AssistantMessageCompletedEvent(string Text) : RuntimeEvent;

public sealed record ThinkingDeltaEvent(string Delta) : RuntimeEvent;

public sealed record ThinkingCompletedEvent : RuntimeEvent;

// ---------------------------------------------------------------- tools

public sealed record ToolCallStartedEvent(string CallId, string ToolName, string ArgumentSummary) : RuntimeEvent
{
    public string? ArgumentsJson { get; init; }
    public string? ToolBatchId { get; init; }
}

public sealed record ToolCallProgressEvent(string CallId, string Message) : RuntimeEvent;

public sealed record ToolCallCompletedEvent(
    string CallId,
    string ToolName,
    bool Success,
    string ResultSummary,
    TimeSpan Duration) : RuntimeEvent
{
    /// <summary>Full text output, separate from the one-line display summary.</summary>
    public string Output { get; init; } = ResultSummary;
    public JsonArray? Content { get; init; }
    public JsonNode? StructuredContent { get; init; }
    public JsonObject? Metadata { get; init; }
    public IReadOnlyList<ConversationWidget>? Widgets { get; init; }
}

/// <summary>A unified diff produced by a file-mutating tool, for rich rendering.</summary>
public sealed record FileDiffEvent(string CallId, string FilePath, string UnifiedDiff) : RuntimeEvent;

// ---------------------------------------------------------------- provider layer

public sealed record ModelInvocationStartedEvent(string ProviderId, string ModelId, int Step) : RuntimeEvent;

public sealed record ProviderRetryEvent(string ModelRef, int Attempt, string Reason, TimeSpan Delay) : RuntimeEvent;

public sealed record ProviderSwitchedEvent(string FromRef, string ToRef, string Reason) : RuntimeEvent;

public sealed record UsageRecordedEvent(
    string ProviderId,
    string ModelId,
    long InputTokens,
    long OutputTokens,
    decimal Cost,
    TimeSpan Elapsed,
    long TotalInputTokens,
    long CachedInputTokens) : RuntimeEvent
{
    public ContextUsage? ContextUsage { get; init; }
    public MainRequestUsage? RequestUsage { get; init; }
    public double? OutputElapsedMs { get; init; }
}

/// <summary>Updated context-window occupancy for the session without a provider request completing.</summary>
public sealed record ContextUsageUpdatedEvent(ContextUsage ContextUsage) : RuntimeEvent;

// ---------------------------------------------------------------- workflow & plan

/// <summary>A node in the agent's live execution flowchart (think / tool / verify …).</summary>
public sealed record WorkflowEvent(int Step, string Kind, string Label, string? Detail = null) : RuntimeEvent;

/// <summary>Emitted when the AI agent creates or updates its task plan steps.</summary>
public sealed record PlanUpdatedEvent(string StepsJson, string? Explanation = null) : RuntimeEvent;

// ---------------------------------------------------------------- verification

public sealed record VerificationStartedEvent(string Command, int Attempt) : RuntimeEvent;

public sealed record VerificationCompletedEvent(bool Success, string Summary, int Attempt) : RuntimeEvent;

// ---------------------------------------------------------------- scheduling

/// <summary>Emitted when a scheduled task enters the one-minute pre-run window.</summary>
public sealed record ScheduledTaskUpdatedEvent : RuntimeEvent;

/// <summary>Emitted when a scheduled run starts or settles so clients can show its session as running.</summary>
public sealed record ScheduledTaskRunEvent(
    string TaskId,
    string Name,
    string? SessionId,
    string Phase,
    string? Status = null) : RuntimeEvent;

public sealed record SubAgentTaskChangedEvent(string ParentSessionId, string TaskId, string Status) : RuntimeEvent
{
    public string? RunId { get; init; }
    public string? BatchId { get; init; }
    public string? SourceToolId { get; init; }
    public string? ChildSessionId { get; init; }
    public string? ModelRef { get; init; }
}

public sealed record ScheduledTaskUpcomingEvent(
    string TaskId,
    string Name,
    DateTimeOffset RunAt) : RuntimeEvent;

/// <summary>Emitted after a scheduled task run records its outcome.</summary>
public sealed record ScheduledTaskCompletedEvent(
    string TaskId,
    string Name,
    string? SessionId,
    string Status,
    string? Error = null,
    string? Output = null) : RuntimeEvent;

// ---------------------------------------------------------------- computer use

public sealed record ComputerActionEvent(
    string Action,
    int? X,
    int? Y,
    string? Target,
    bool Success,
    string? Error,
    string? Base64Screenshot) : RuntimeEvent;

// ---------------------------------------------------------------- sub-agents

public abstract record SubAgentActivityEvent : RuntimeEvent
{
    public string? BatchId { get; init; }
    public string? SourceToolId { get; init; }
    public string? RunId { get; init; }
    internal bool Detached { get; init; }
}

internal sealed record DetachedSubAgentEvent(string ParentSessionId, SubAgentActivityEvent Activity) : RuntimeEvent;

public sealed record SubAgentToolActivity(string CallId, string? Name, string? Detail, string? Input,
    string? Output, string State, string? FilePath = null, string? Diff = null);

public sealed record SubAgentStartedEvent(
    string SubAgentId,
    string Role,
    string TaskPrompt,
    string? ModelRef = null,
    string? ChildSessionId = null,
    string? Name = null) : SubAgentActivityEvent;

public sealed record SubAgentProgressEvent(
    string SubAgentId,
    string Role,
    string Status,
    string? Detail = null,
    string? Kind = null,
    string? Delta = null,
    string? ChildSessionId = null,
    string? Name = null) : SubAgentActivityEvent
{
    public string? ModelRef { get; init; }
    public SubAgentToolActivity? Tool { get; init; }
}

public sealed record SubAgentCompletedEvent(
    string SubAgentId,
    string Role,
    bool Success,
    string Summary,
    TimeSpan Elapsed,
    string? Name = null) : SubAgentActivityEvent
{
    public string? ModelRef { get; init; }
    public string? ChildSessionId { get; init; }
    public string? Output { get; init; }
    public bool Cancelled { get; init; }
}

// ---------------------------------------------------------------- diagnostics

public sealed record WarningEvent(string Message) : RuntimeEvent;

public sealed record ErrorEvent(string Message, string? Detail = null) : RuntimeEvent;

