using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Presentation;
using SeekClaw.Runtime.Sessions;

namespace SeekClaw.Runtime.Providers;

public enum ChatRole { System, User, Assistant, Tool }

/// <summary>Provider-neutral inline image attached to a user message.</summary>
public sealed record ChatImageAttachment(
    string Id,
    string Name,
    string MediaType,
    string Data,
    long SizeBytes);

/// <summary>Reference recorded on the assistant message that consumed an uploaded image.</summary>
public sealed record ChatImageReference(string Id, string Name);

/// <summary>Provider-neutral conversation message used by the agent loop.</summary>
public sealed class ChatMessage
{
    public ChatRole Role { get; init; }
    /// <summary>First user message of a Runtime turn. Used for transcript retention.</summary>
    public bool StartsTurn { get; init; }
    internal bool IsContextSummary { get; init; }
    internal bool IsDerivedHistory { get; init; }
    public string Text { get; set; } = "";
    public IReadOnlyList<ChatImageAttachment>? Images { get; init; }
    public string? Thinking { get; set; }
    /// <summary>Provider-specific signature or opaque history needed to replay this response.</summary>
    public string? ThinkingSignature { get; set; }
    internal string? StoredThinkingSignature => OpenAiResponsesClient.IsTurnReplay(ThinkingSignature) ? null : ThinkingSignature;
    /// <summary>"provider/model" that produced this assistant message (shown by clients).</summary>
    public string? ModelRef { get; set; }
    /// <summary>Terminal generation outcome, retained when an answer was interrupted.</summary>
    public string? FinishReason { get; set; }
    public string? ErrorMessage { get; set; }
    public IReadOnlyList<ChatImageReference>? ViewedImages { get; init; }
    /// <summary>A context checkpoint was saved before this assistant message.</summary>
    public bool ContextCompacted { get; init; }
    public IReadOnlyList<ToolCallRequest>? ToolCalls { get; set; }
    public string? ToolBatchId { get; init; }
    /// <summary>Set when Role == Tool.</summary>
    public string? ToolCallId { get; init; }
    public string? ToolName { get; init; }
    public bool ToolSuccess { get; init; } = true;
    /// <summary>Unified diff produced by a mutating tool result.</summary>
    public string? ToolDiff { get; init; }
    /// <summary>Workspace-relative file path associated with ToolDiff.</summary>
    public string? ToolFilePath { get; init; }
    public JsonArray? ToolContent { get; init; }
    public JsonNode? ToolStructuredContent { get; init; }
    public JsonObject? ToolMetadata { get; init; }
    public IReadOnlyList<ConversationWidget>? ToolWidgets { get; init; }
    public DateTimeOffset? Timestamp { get; init; }

    internal string AssistantHistoryText() => FinishReason switch
    {
        "error" => Text + "\n\n[SeekClaw runtime: This model response failed before completion. Any tool calls being generated in this interrupted response were not executed.]",
        "cancelled" => Text + "\n\n[SeekClaw runtime: This model response was cancelled before completion. Any tool calls being generated in this interrupted response were not executed.]",
        _ => Text,
    };

    public static ChatMessage User(string text, IReadOnlyList<ChatImageAttachment>? images = null) =>
        User(text, images, startsTurn: false);

    public string? SubAgentRunId { get; init; }

    internal static ChatMessage User(string text, IReadOnlyList<ChatImageAttachment>? images, bool startsTurn,
        string? subAgentRunId = null) => new()
    {
        Role = ChatRole.User,
        StartsTurn = startsTurn,
        SubAgentRunId = subAgentRunId,
        Text = text,
        Images = images is { Count: > 0 } ? images : null,
    };
    public static ChatMessage Assistant(string text) => new() { Role = ChatRole.Assistant, Text = text };
    public static ChatMessage ToolResult(
        string callId,
        string toolName,
        string text,
        bool success,
        string? diff = null,
        string? filePath = null,
        IReadOnlyList<ChatImageAttachment>? images = null,
        JsonArray? content = null, JsonNode? structuredContent = null, JsonObject? metadata = null,
        IReadOnlyList<ConversationWidget>? widgets = null) =>
        new()
        {
            Role = ChatRole.Tool,
            ToolCallId = callId,
            ToolName = toolName,
            Text = text,
            ToolSuccess = success,
            ToolDiff = diff,
            ToolFilePath = filePath,
            Images = images is { Count: > 0 } ? images : null,
            ToolContent = content, ToolStructuredContent = structuredContent, ToolMetadata = metadata,
            ToolWidgets = widgets,
        };
}

public sealed record ToolCallRequest(string Id, string Name, string ArgumentsJson);

/// <summary>Provider-neutral tool definition; Parameters is a JSON Schema object.</summary>
public sealed record ToolDefinition(string Name, string Description, JsonObject Parameters);

public sealed record LlmRequest
{
    public required ProviderConfig Provider { get; init; }
    public required ModelConfig Model { get; init; }
    public required IReadOnlyList<ChatMessage> Messages { get; init; }
    public string? System { get; init; }
    public IReadOnlyList<ToolDefinition> Tools { get; init; } = [];
    public double? Temperature { get; init; }
    public int? MaxTokens { get; init; }
    public bool EnableThinking { get; init; }
    public int ThinkingBudgetTokens { get; init; } = 16_384;
    public ReasoningLevel ReasoningLevel { get; init; } = ReasoningLevel.Medium;
    /// <summary>Enables the opt-in DeepSeek optimization policy for this request.</summary>
    public bool OptimizeDeepSeek { get; init; }
    /// <summary>Local conversation identity, hashed before use in provider headers.</summary>
    public string? SessionId { get; init; }
    /// <summary>Optional transport-level intent tag (e.g. "compaction" or "session-title").</summary>
    public string? Purpose { get; init; }
    internal bool HasImages => Messages.Any(message => message.Images is { Count: > 0 });
    internal bool StreamResponse => !HasImages || ModelCapabilityResolver.CanStreamVision(this);
    internal ContextHistoryUsage? HistoryUsage { get; init; }
    internal bool SingleSend { get; init; }
    internal UltraClock? UltraClock { get; init; }
    internal (int Step, string BoundModelRef, ContextRequestEstimate Estimate)? MainContext { get; init; }
    internal bool ExcludeFromTurnUsage { get; init; }
}

// ---------------------------------------------------------------- stream events

public abstract record LlmStreamEvent;

/// <summary>A visual SSE request began producing frames. The provider manager must not replay it on a transport failure.</summary>
internal sealed record LlmVisionStreamStarted : LlmStreamEvent;

public sealed record LlmTextDelta(string Text) : LlmStreamEvent;

public sealed record LlmThinkingDelta(string Text) : LlmStreamEvent;

/// <summary>Discards only the uncommitted output of the current model invocation before retrying.</summary>
public sealed record LlmStreamReset(string ModelRef) : LlmStreamEvent;

/// <summary>Emitted as soon as the model starts a tool call (arguments may still be streaming).</summary>
public sealed record LlmToolCallStarted(string Id, string Name) : LlmStreamEvent;

/// <summary>Terminal event carrying the fully accumulated completion.</summary>
public sealed record LlmCompleted(LlmCompletion Completion) : LlmStreamEvent;

public sealed record LlmCompletion
{
    public string Text { get; init; } = "";
    public string Thinking { get; init; } = "";
    public string? ThinkingSignature { get; init; }
    public IReadOnlyList<ToolCallRequest> ToolCalls { get; init; } = [];
    public TokenUsage Usage { get; init; } = new(0, 0);
    public string FinishReason { get; init; } = "";
    public string? ErrorMessage { get; init; }
    internal ContextUsage? ContextUsage { get; init; }
    internal MainRequestUsage? RequestUsage { get; init; }
    internal bool CanCaptureContextUsage => ErrorMessage is null && FinishReason is not ("error" or "cancelled" or "incomplete");
}

public sealed record TokenUsage(long InputTokens, long OutputTokens)
{
    /// <summary>
    /// Total prompt tokens before cache discounts. Some providers report cached tokens outside
    /// InputTokens, so consumers should use this value when calculating a cache hit rate.
    /// </summary>
    public long TotalInputTokens { get; init; } = InputTokens;
    /// <summary>Input tokens served from the provider's prompt/context cache.</summary>
    public long CachedInputTokens { get; init; }
    /// <summary>Input tokens written to a provider cache, when reported by the provider.</summary>
    public long CacheCreationInputTokens { get; init; }
    public long Total => TotalInputTokens + OutputTokens;

    /// <summary>Normalized provider counters with explicit field presence. Null supports older client implementations.</summary>
    public ReportedTokenUsage? Reported { get; init; }

    internal ReportedTokenUsage GetReported() => Reported ?? new(
        TotalInputTokens > 0 ? TotalInputTokens : null,
        OutputTokens > 0 ? OutputTokens : null,
        CachedInputTokens > 0 ? CachedInputTokens : null,
        CacheCreationInputTokens > 0 ? CacheCreationInputTokens : null);
}

public sealed record ReportedTokenUsage(long? TotalInputTokens = null, long? OutputTokens = null,
    long? CachedInputTokens = null, long? CacheCreationInputTokens = null, long? ReasoningTokens = null);

/// <summary>Thrown by LLM clients for transport / API errors, carrying retryability info.</summary>
public class LlmException(string message, int? statusCode = null, bool retryable = true, Exception? inner = null)
    : Exception(message, inner)
{
    private readonly DateTimeOffset _observedAt = DateTimeOffset.UtcNow;
    private DateTimeOffset? _retryAt;

    public int? StatusCode { get; } = statusCode;
    public bool Retryable { get; } = retryable;
    public TimeSpan? RetryAfter { get; init; }
    public DateTimeOffset? RetryAt
    {
        get => _retryAt ?? (RetryAfter is { } delay && delay > TimeSpan.Zero
            && delay <= DateTimeOffset.MaxValue - _observedAt ? _observedAt + delay : null);
        init => _retryAt = value;
    }
    internal bool ContainsRateLimitFailure { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorType { get; init; }
    public string? ErrorParameter { get; init; }
}

/// <summary>A confirmed context overflow on a specific provider/model request.</summary>
public sealed class LlmContextOverflowException : LlmException
{
    public LlmContextOverflowException(ModelInfo candidate, LlmException providerError)
        : base(providerError.Message, providerError.StatusCode, retryable: false, inner: providerError)
    {
        Candidate = candidate;
        ErrorCode = providerError.ErrorCode;
        ErrorType = providerError.ErrorType;
        ErrorParameter = providerError.ErrorParameter;
        RetryAfter = providerError.RetryAfter;
        RetryAt = providerError.RetryAt;
    }

    public ModelInfo Candidate { get; }
}
