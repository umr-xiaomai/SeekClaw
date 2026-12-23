using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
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
    // Match Codex's default 90%-of-window trigger, capped by the hard input budget.
    public long TriggerLine => Math.Min(SafeInputBudget, ((long)ContextWindow * 90 + 99) / 100);
    // Compact far enough below the trigger that following turns do not immediately re-trigger.
    public long TargetLine => SafeInputBudget * 40 / 100;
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
    private const int ImagePatchSize = 32;
    private const int ImageMaxPatches = 10_000;

    /// <param name="request">The exact request selected for the actual route, after projections.</param>
    /// <param name="anchor">A prior successful sample for this session.</param>
    /// <param name="outputReserveTokens">Override when the actual adapter reserves a different output budget.</param>
    /// <param name="safetyMarginTokens">Override for the caller's safety margin, if already calculated.</param>
    /// <param name="projectionKey">Optional stable identifier for extra adapter-side projection behavior.</param>
    public static ContextRequestEstimate Estimate(LlmRequest request, ContextInputTokenAnchor? anchor = null,
        int? outputReserveTokens = null, int? safetyMarginTokens = null, string? projectionKey = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var wireKind = WireKind(request).ToLowerInvariant();
        var capacity = ModelCapabilityResolver.ResolveCapacity(request.Provider, request.Model);
        var contextWindow = Math.Max(0, capacity.ContextWindow);
        var requestedOutput = request.MaxTokens ?? capacity.MaxOutput;
        var wireOutput = OpenCodeRouting.ClampMaxOutput(request.Provider, request.Model, requestedOutput) ?? requestedOutput;
        var outputReserve = Math.Max(0, outputReserveTokens ?? wireOutput);
        var safetyMargin = Math.Max(0, safetyMarginTokens ?? Math.Clamp(contextWindow / 20, 64, 1_500));
        var usesAnchor = IsCompatible(request, anchor, projectionKey, wireKind);
        var input = usesAnchor ? anchor!.RealInputTokens : EstimateFixedInput(request, wireKind);
        var start = usesAnchor ? anchor!.PrefixMessageCount : 0;
        for (var index = start; index < request.Messages.Count; index++)
            input = SaturatingAdd(input, EstimateMessage(request, request.Messages[index], wireKind));
        return new ContextRequestEstimate(contextWindow, outputReserve, safetyMargin, input, usesAnchor);
    }

    /// <summary>Call after success with the request as sent and the provider's usage for that request only.</summary>
    public static ContextInputTokenAnchor? CaptureAnchor(LlmRequest request, TokenUsage usage, string? projectionKey = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(usage);
        return usage.GetReported().TotalInputTokens is > 0 and var inputTokens
            ? new ContextInputTokenAnchor(AnchorVersion, ShapeDigest(request, projectionKey), request.Messages.Count,
                PrefixDigest(request.Messages, request.Messages.Count, IsGemini(request)), inputTokens)
            : null;
    }

    internal static ContextUsage CaptureUsage(string modelRef, LlmRequest request, ContextRequestEstimate estimate,
        ReportedTokenUsage? reported = null, string? boundModelRef = null) => new(modelRef, estimate.ContextWindow,
        SaturatingAdd(reported?.TotalInputTokens ?? estimate.EstimatedInputTokens, reported?.OutputTokens ?? 0),
        reported?.TotalInputTokens is null || reported.OutputTokens is null, EstimateToolContext(request))
        {
            BoundModelRef = boundModelRef,
            History = request.HistoryUsage,
            SafeInputBudget = estimate.SafeInputBudget,
            OutputReserve = estimate.OutputReserve,
        };

    private static ToolContextUsage? EstimateToolContext(LlmRequest request)
    {
        var gemini = IsGemini(request);
        var toolCount = SendsToolDefinitions(request, gemini) ? request.Tools.Count : 0;
        var callCount = 0;
        long tokens = 0;
        if (toolCount > 0)
            foreach (var tool in request.Tools)
                tokens = SaturatingAdd(tokens, EstimateToolDefinition(tool));

        foreach (var message in request.Messages)
        {
            if (message.Role == ChatRole.Tool)
                tokens = SaturatingAdd(tokens, EstimateToolResult(message, gemini));
            if (message.Role != ChatRole.Assistant || message.ToolCalls is not { } calls) continue;
            callCount += calls.Count;
            foreach (var call in calls)
                tokens = SaturatingAdd(tokens, EstimateToolCall(call));
        }
        return tokens > 0 ? new(toolCount, callCount, tokens) : null;
    }

    internal static long EstimateMessageSequence(LlmRequest request, IReadOnlyList<ChatMessage> messages)
    {
        var wireKind = WireKind(request).ToLowerInvariant();
        long tokens = 0;
        foreach (var message in messages) tokens = SaturatingAdd(tokens, EstimateMessage(request, message, wireKind));
        return tokens;
    }

    internal static long EstimateToolResult(ChatMessage message, bool gemini = false) =>
        MessageOverhead + TextTokens(gemini && message.ToolSuccess && message.ToolStructuredContent is JsonObject structured
            ? structured.ToJsonString() : message.Text) + TextTokens(message.ToolCallId)
        + EstimateImages(message.Images);

    internal static long EstimateImage(ChatImageAttachment image)
    {
        if (!ContextImageDimensionCache.TryGet(image, out var width, out var height))
            return ImageEstimate;
        var wide = ((long)width + ImagePatchSize - 1) / ImagePatchSize;
        var high = ((long)height + ImagePatchSize - 1) / ImagePatchSize;
        return Math.Min(ImageMaxPatches, wide * high);
    }

    private static long EstimateImages(IReadOnlyList<ChatImageAttachment>? images)
    {
        if (images is not { Count: > 0 }) return 0;
        long tokens = 0;
        foreach (var image in images) tokens = SaturatingAdd(tokens, EstimateImage(image));
        return tokens;
    }

    internal static long TextTokens(string? text) => (TextQuarterTokens(text) + 3) / 4;

    internal static long TextQuarterTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        long quarterTokens = 0;
        foreach (var rune in text.EnumerateRunes())
            quarterTokens += rune.IsAscii ? 1 : rune.Utf8SequenceLength * 2;
        return quarterTokens;
    }

    private static bool SendsToolDefinitions(LlmRequest request, bool gemini) => gemini || request.Model.Capabilities.ToolCalling;

    private static long EstimateFixedInput(LlmRequest request, string wireKind)
    {
        var input = (long)MessageOverhead;
        if (!string.IsNullOrEmpty(request.System)) input += MessageOverhead + TextTokens(request.System);
        if (SendsToolDefinitions(request, wireKind == "gemini"))
        {
            foreach (var tool in request.Tools)
                input += EstimateToolDefinition(tool);
        }
        return input;
    }

    internal static long EstimateToolDefinition(ToolDefinition tool) =>
        MessageOverhead + TextTokens(tool.Name) + TextTokens(tool.Description) + TextTokens(tool.Parameters.ToJsonString());

    private static long EstimateMessage(LlmRequest request, ChatMessage message, string wireKind)
    {
        if (message.Role == ChatRole.Tool) return EstimateToolResult(message, wireKind == "gemini");
        if (message.Role == ChatRole.User)
            return MessageOverhead + TextTokens(message.Text) + EstimateImages(message.Images);
        if (message.Role == ChatRole.System)
            return (wireKind is "openai-responses" or "gemini") && !string.IsNullOrEmpty(message.Text)
                ? MessageOverhead + TextTokens(message.Text) : 0;
        if (message.Role != ChatRole.Assistant) return 0;

        // The live replay replaces the assistant text and calls, and includes opaque reasoning and clock items.
        if (wireKind == "openai-responses" && OpenAiResponsesClient.MatchesTurn(request, message.ThinkingSignature))
            return MessageOverhead + TextTokens(message.ThinkingSignature);
        var tokens = MessageOverhead + TextTokens(message.AssistantHistoryText());
        if (wireKind == "anthropic")
        {
            if (DeepSeekOptimizationPolicy.ShouldPassBackAnthropicThinking(request, message))
            {
                tokens += TextTokens(message.Thinking);
                if (DeepSeekOptimizationPolicy.ShouldKeepThinkingSignature(request, message))
                    tokens += TextTokens(message.ThinkingSignature);
            }
        }
        else if (wireKind == "openai" && message.FinishReason is not ("error" or "cancelled")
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

    private static bool IsCompatible(LlmRequest request, ContextInputTokenAnchor? anchor, string? projectionKey,
        string wireKind) =>
        anchor is { Version: AnchorVersion, RealInputTokens: > 0, PrefixMessageCount: >= 0 }
        && anchor.PrefixMessageCount <= request.Messages.Count
        && !AppendsToExistingWireMessage(request, anchor.PrefixMessageCount, wireKind)
        && string.Equals(anchor.RequestShapeDigest, ShapeDigest(request, projectionKey), StringComparison.Ordinal)
        && string.Equals(anchor.PrefixDigest, PrefixDigest(request.Messages, anchor.PrefixMessageCount, wireKind == "gemini"), StringComparison.Ordinal);

    private static bool AppendsToExistingWireMessage(LlmRequest request, int boundary, string wireKind)
    {
        if (boundary == request.Messages.Count) return false;
        var next = request.Messages[boundary].Role;
        if (wireKind == "gemini")
        {
            // Gemini batches tool results with the preceding call and moves system rows to systemInstruction.
            return (boundary > 0 && next == ChatRole.Tool
                && request.Messages[boundary - 1].Role is ChatRole.Assistant or ChatRole.Tool)
                || request.Messages.Skip(boundary).Any(message => message.Role == ChatRole.System && message.Text.Length > 0);
        }
        if (wireKind != "anthropic" || boundary == 0) return false;
        var previous = request.Messages[boundary - 1].Role;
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

    internal static string WireKind(LlmRequest request) => OpenCodeRouting.ResolveKind(request.Provider, request.Model);

    internal static bool IsAnthropic(LlmRequest request) =>
        string.Equals(WireKind(request), "anthropic", StringComparison.OrdinalIgnoreCase);

    internal static bool IsGemini(LlmRequest request) =>
        string.Equals(WireKind(request), "gemini", StringComparison.OrdinalIgnoreCase);

    internal static void AddRouteIdentity(ContextContentDigest hash, LlmRequest request)
    {
        var provider = request.Provider;
        var plan = OpenCodeRouting.Plan(provider);
        hash.Add(provider.Id);
        hash.Add(WireKind(request));
        if (plan is not null)
        {
            hash.Add(plan);
            hash.Add(EndpointIdentity(OpenCodeRouting.ResolveEndpoint(provider, request.Model), preserveSpelling: false));
        }
        else
        {
            hash.Add(EndpointIdentity(provider.BaseUrl, preserveSpelling: true));
        }
    }

    private static string? EndpointIdentity(string url, bool preserveSpelling)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        // Keep the legacy spelling when there is nothing to sanitize. Gateway credentials
        // can be carried in user info or query values, neither of which belongs in a digest.
        if (preserveSpelling && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0)
            return url;
        return uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    }

    private static string ShapeDigest(LlmRequest request, string? projectionKey)
    {
        using var hash = new ContextContentDigest();
        AddRouteIdentity(hash, request);
        hash.Add(request.Provider.Organization);
        hash.Add(request.Model.Id);
        hash.Add(request.Purpose);
        hash.Add(projectionKey);
        hash.Add(request.Provider.PromptCaching);
        hash.Add(request.OptimizeDeepSeek);
        hash.Add(request.EnableThinking);
        hash.Add((int)request.ReasoningLevel);
        if (OpenAiResponsesClient.UsesPersistentReasoning(request)) hash.Add(request.UltraClock!.Value.TurnId);
        hash.Add(request.EnableThinking ? request.ThinkingBudgetTokens : 0);
        var sendsTools = SendsToolDefinitions(request, IsGemini(request));
        hash.Add(sendsTools);
        hash.Add(request.System);
        if (sendsTools)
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

    private static string PrefixDigest(IReadOnlyList<ChatMessage> messages, int count, bool gemini)
    {
        using var hash = new ContextContentDigest();
        hash.Add(count);
        for (var index = 0; index < count; index++) hash.AddMessage(messages[index], includeStructuredToolContent: gemini);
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

    public void AddMessage(ChatMessage message, bool includeStructuredToolContent = false)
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
        if (includeStructuredToolContent && message.Role == ChatRole.Tool && message.ToolSuccess)
            Add((message.ToolStructuredContent as JsonObject)?.ToJsonString());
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
