using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;

namespace SeekClaw.Runtime.Agents;

/// <summary>A versioned, session-scoped sample of a successful request. Only digests and counts are persisted.</summary>
public sealed record ContextInputTokenAnchor(
    int Version, string RequestShapeDigest, int PrefixMessageCount, string PrefixDigest, long RealInputTokens);

public sealed record ContextRequestEstimate(
    int ContextWindow, int OutputReserve, int SafetyMargin, long EstimatedInputTokens, bool UsedAnchor)
{
    public long SafeInputBudget => Math.Max(0L, (long)ContextWindow - OutputReserve - SafetyMargin);
    public long TriggerLine => (SafeInputBudget * 90 + 99) / 100;
    public long TargetLine => SafeInputBudget * 65 / 100;
    public bool ShouldAutoCompact => SafeInputBudget > 0 && EstimatedInputTokens >= TriggerLine;
    public bool ExceedsSafeBudget => SafeInputBudget == 0 || EstimatedInputTokens > SafeInputBudget;

    public bool IsSignificantGain(long tokensSaved) => tokensSaved >= MinimumMeaningfulSavings;

    /// <summary>Pass a reclaimable-token estimate on the same basis as this request's estimate.</summary>
    public bool ShouldAttemptSummary(bool hasSummarizableHistory, long reclaimableTokens, bool force = false) =>
        hasSummarizableHistory && SafeInputBudget > 0
        && (force || EstimatedInputTokens > TargetLine) && IsSignificantGain(reclaimableTokens);

    // One percent of the safe budget, bounded so the same guard works on small and large models.
    public long MinimumMeaningfulSavings => Math.Clamp((SafeInputBudget + 99) / 100, 1, 1_024);
}

/// <summary>Estimates an assembled provider-neutral request without modifying its messages.</summary>
public static class ContextRequestBudget
{
    private const int AnchorVersion = 1;
    private const int MessageOverhead = 8;
    private const int ImageEstimate = 1_200;

    /// <param name="request">The exact request selected for the actual route, after projections.</param>
    /// <param name="anchor">A prior successful sample for this session.</param>
    /// <param name="outputReserveTokens">Override when the actual adapter reserves a different output budget.</param>
    /// <param name="safetyMarginTokens">Override for the caller's safety margin, if already calculated.</param>
    /// <param name="projectionKey">Optional stable identifier for extra adapter-side projection behavior.</param>
    public static ContextRequestEstimate Estimate(LlmRequest request, ContextInputTokenAnchor? anchor = null,
        int? outputReserveTokens = null, int? safetyMarginTokens = null, string? projectionKey = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var contextWindow = Math.Max(0, request.Model.EffectiveContextWindow);
        var outputReserve = Math.Max(0, outputReserveTokens ?? request.MaxTokens ?? request.Model.EffectiveMaxOutput);
        var safetyMargin = Math.Max(0, safetyMarginTokens ?? Math.Clamp(contextWindow / 20, 64, 1_500));
        var usesAnchor = IsCompatible(request, anchor, projectionKey);
        var input = usesAnchor ? anchor!.RealInputTokens : EstimateFixedInput(request);
        var start = usesAnchor ? anchor!.PrefixMessageCount : 0;
        for (var index = start; index < request.Messages.Count; index++)
            input = SaturatingAdd(input, EstimateMessage(request, request.Messages[index]));
        return new ContextRequestEstimate(contextWindow, outputReserve, safetyMargin, input, usesAnchor);
    }

    /// <summary>Call after success with the request as sent and the provider's usage for that request only.</summary>
    public static ContextInputTokenAnchor? CaptureAnchor(LlmRequest request, TokenUsage usage, string? projectionKey = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(usage);
        return usage.GetReported().TotalInputTokens is > 0 and var inputTokens
            ? new ContextInputTokenAnchor(AnchorVersion, ShapeDigest(request, projectionKey), request.Messages.Count,
                PrefixDigest(request.Messages, request.Messages.Count), inputTokens)
            : null;
    }

    internal static ContextUsage CaptureUsage(string modelRef, LlmRequest request, ContextRequestEstimate estimate,
        ReportedTokenUsage? reported = null, string? boundModelRef = null) => new(modelRef, estimate.ContextWindow,
        SaturatingAdd(reported?.TotalInputTokens ?? estimate.EstimatedInputTokens, reported?.OutputTokens ?? 0),
        reported?.TotalInputTokens is null || reported.OutputTokens is null, EstimateToolContext(request))
        {
            BoundModelRef = boundModelRef,
            History = request.HistoryUsage,
        };

    private static ToolContextUsage? EstimateToolContext(LlmRequest request)
    {
        var toolCount = request.Model.Capabilities.ToolCalling ? request.Tools.Count : 0;
        var callCount = 0;
        long tokens = 0;
        if (toolCount > 0)
            foreach (var tool in request.Tools)
                tokens = SaturatingAdd(tokens, EstimateToolDefinition(tool));

        foreach (var message in request.Messages)
        {
            if (message.Role == ChatRole.Tool)
                tokens = SaturatingAdd(tokens, EstimateToolResult(message));
            if (message.Role != ChatRole.Assistant || message.ToolCalls is not { } calls) continue;
            callCount += calls.Count;
            foreach (var call in calls)
                tokens = SaturatingAdd(tokens, EstimateToolCall(call));
        }
        return tokens > 0 ? new(toolCount, callCount, tokens) : null;
    }

    internal static long EstimateMessageSequence(LlmRequest request, IReadOnlyList<ChatMessage> messages)
    {
        long tokens = 0;
        foreach (var message in messages) tokens = SaturatingAdd(tokens, EstimateMessage(request, message));
        return tokens;
    }

    internal static long EstimateToolResult(ChatMessage message) =>
        MessageOverhead + TextTokens(message.Text) + TextTokens(message.ToolCallId)
        + (long)(message.Images?.Count ?? 0) * ImageEstimate;

    internal static long TextTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        long quarterTokens = 0;
        foreach (var rune in text.EnumerateRunes())
            quarterTokens += rune.IsAscii ? 1 : rune.Utf8SequenceLength * 2;
        return (quarterTokens + 3) / 4;
    }

    private static long EstimateFixedInput(LlmRequest request)
    {
        var input = (long)MessageOverhead;
        if (!string.IsNullOrEmpty(request.System)) input += MessageOverhead + TextTokens(request.System);
        if (request.Model.Capabilities.ToolCalling)
        {
            foreach (var tool in request.Tools)
                input += EstimateToolDefinition(tool);
        }
        return input;
    }

    internal static long EstimateToolDefinition(ToolDefinition tool) =>
        MessageOverhead + TextTokens(tool.Name) + TextTokens(tool.Description) + TextTokens(tool.Parameters.ToJsonString());

    private static long EstimateMessage(LlmRequest request, ChatMessage message)
    {
        if (message.Role == ChatRole.Tool) return EstimateToolResult(message);
        if (message.Role == ChatRole.User)
            return MessageOverhead + TextTokens(message.Text) + (long)(message.Images?.Count ?? 0) * ImageEstimate;
        if (message.Role != ChatRole.Assistant) return 0; // System is sent separately via LlmRequest.System.

        var tokens = MessageOverhead + TextTokens(message.AssistantHistoryText());
        if (IsAnthropic(request))
        {
            if (DeepSeekOptimizationPolicy.ShouldPassBackAnthropicThinking(request, message))
            {
                tokens += TextTokens(message.Thinking);
                if (DeepSeekOptimizationPolicy.ShouldKeepThinkingSignature(request, message))
                    tokens += TextTokens(message.ThinkingSignature);
            }
        }
        else if (message.FinishReason is not ("error" or "cancelled")
                 && DeepSeekOptimizationPolicy.ShouldPassBackOpenAiReasoning(request, message))
        {
            tokens += TextTokens(message.Thinking);
        }
        if (message.ToolCalls is not null)
        {
            foreach (var call in message.ToolCalls)
                tokens += EstimateToolCall(call);
        }
        return tokens;
    }

    private static long EstimateToolCall(ToolCallRequest call) =>
        MessageOverhead + TextTokens(call.Id) + TextTokens(call.Name) + TextTokens(call.ArgumentsJson);

    private static bool IsCompatible(LlmRequest request, ContextInputTokenAnchor? anchor, string? projectionKey) =>
        anchor is { Version: AnchorVersion, RealInputTokens: > 0, PrefixMessageCount: >= 0 }
        && anchor.PrefixMessageCount <= request.Messages.Count
        && !AppendsToExistingWireMessage(request, anchor.PrefixMessageCount)
        && string.Equals(anchor.RequestShapeDigest, ShapeDigest(request, projectionKey), StringComparison.Ordinal)
        && string.Equals(anchor.PrefixDigest, PrefixDigest(request.Messages, anchor.PrefixMessageCount), StringComparison.Ordinal);

    private static bool AppendsToExistingWireMessage(LlmRequest request, int boundary)
    {
        if (!IsAnthropic(request) || boundary == 0 || boundary == request.Messages.Count) return false;
        var previous = request.Messages[boundary - 1].Role;
        var next = request.Messages[boundary].Role;
        if (previous == ChatRole.Tool && next == ChatRole.Tool) return true;
        if (!DeepSeekOptimizationPolicy.Applies(request)) return false;
        // The optimized Anthropic adapter joins user blocks and tool results, even across empty
        // assistant messages. Only reuse anchors across a boundary with a real assistant block.
        return !IsVisibleAssistant(request, request.Messages[boundary - 1])
               && !IsVisibleAssistant(request, request.Messages[boundary]);
    }

    private static bool IsVisibleAssistant(LlmRequest request, ChatMessage message) =>
        message.Role == ChatRole.Assistant && (message.ToolCalls is { Count: > 0 }
            || message.AssistantHistoryText().Length > 0
            || DeepSeekOptimizationPolicy.ShouldPassBackAnthropicThinking(request, message));

    internal static bool IsAnthropic(LlmRequest request) =>
        string.Equals(request.Provider.Kind, "anthropic", StringComparison.OrdinalIgnoreCase);

    private static string ShapeDigest(LlmRequest request, string? projectionKey)
    {
        using var hash = new ContextContentDigest();
        hash.Add(request.Provider.Id);
        hash.Add(request.Provider.Kind);
        hash.Add(request.Provider.BaseUrl);
        hash.Add(request.Provider.Organization);
        hash.Add(request.Model.Id);
        hash.Add(request.Purpose);
        hash.Add(projectionKey);
        hash.Add(request.Provider.PromptCaching);
        hash.Add(request.OptimizeDeepSeek);
        hash.Add(request.EnableThinking);
        hash.Add((int)request.ReasoningLevel);
        hash.Add(request.EnableThinking ? request.ThinkingBudgetTokens : 0);
        hash.Add(request.Model.Capabilities.ToolCalling);
        hash.Add(request.System);
        if (request.Model.Capabilities.ToolCalling)
        {
            hash.Add(request.Tools.Count);
            foreach (var tool in request.Tools)
            {
                hash.Add(tool.Name);
                hash.Add(tool.Description);
                hash.Add(tool.Parameters.ToJsonString());
            }
        }
        return hash.Finish();
    }

    private static string PrefixDigest(IReadOnlyList<ChatMessage> messages, int count)
    {
        using var hash = new ContextContentDigest();
        hash.Add(count);
        for (var index = 0; index < count; index++) hash.AddMessage(messages[index]);
        return hash.Finish();
    }

    private static long SaturatingAdd(long total, long increment) =>
        total > long.MaxValue - increment ? long.MaxValue : total + increment;
}

/// <summary>Length-delimited SHA-256 fields, with exact, bounded-memory UTF-16LE encoding.</summary>
internal sealed class ContextContentDigest : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public void Add(long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        _hash.AppendData(bytes);
    }

    public void Add(bool value) => Add(value ? 1 : 0);

    public void Add(string? value)
    {
        Add(value?.Length ?? -1);
        if (value is null) return;
        if (BitConverter.IsLittleEndian)
        {
            _hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(value.AsSpan()));
            return;
        }

        Span<byte> bytes = stackalloc byte[512];
        var remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            var size = Math.Min(bytes.Length / 2, remaining.Length);
            for (var index = 0; index < size; index++)
                BinaryPrimitives.WriteUInt16LittleEndian(bytes[(index * 2)..], remaining[index]);
            _hash.AppendData(bytes[..(size * 2)]);
            remaining = remaining[size..];
        }
    }

    public void AddMessage(ChatMessage message)
    {
        Add((int)message.Role);
        Add(message.Text);
        Add(message.Thinking);
        Add(message.ThinkingSignature);
        Add(message.ModelRef);
        Add(message.FinishReason);
        Add(message.ToolCallId);
        Add(message.ToolName);
        Add(message.ToolSuccess);
        Add(message.ToolCalls?.Count ?? 0);
        if (message.ToolCalls is not null)
        {
            foreach (var call in message.ToolCalls)
            {
                Add(call.Id);
                Add(call.Name);
                Add(call.ArgumentsJson);
            }
        }
        Add(message.Images?.Count ?? 0);
        if (message.Images is not null)
        {
            foreach (var image in message.Images)
            {
                Add(image.Id);
                Add(image.Name);
                Add(image.MediaType);
                Add(image.Data);
                Add(image.SizeBytes);
            }
        }
    }

    public string Finish() => Convert.ToHexString(_hash.GetHashAndReset());
    public void Dispose() => _hash.Dispose();
}
