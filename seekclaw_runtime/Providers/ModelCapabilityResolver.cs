using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using SeekClaw.Runtime.Configuration;

namespace SeekClaw.Runtime.Providers;

public enum ModelCapacitySource { Manual, Detected, BuiltIn, Estimate }

public readonly record struct ResolvedModelCapacity(
    int ContextWindow,
    int MaxOutput,
    ModelCapacitySource ContextWindowSource,
    ModelCapacitySource MaxOutputSource);

public enum ReasoningCapabilitySource { Unknown, Manual, Catalog, BuiltIn, Rejected }

public sealed record ResolvedReasoningCapabilities(
    IReadOnlyList<ReasoningLevel> OrdinaryLevels,
    ReasoningLevel? ConfiguredDefault,
    ReasoningLevel? CatalogDefault,
    ReasoningCapabilitySource Source);

/// <summary>Resolves reasoning for the selected model and transport without rewriting its declarations.</summary>
public static class ModelCapabilityResolver
{
    private static readonly Regex SnapshotSuffix = new(@"-(?:\d{4}-\d{2}-\d{2}|\d{8})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly ReasoningLevel[] Common = [ReasoningLevel.Low, ReasoningLevel.Medium, ReasoningLevel.High];
    private static readonly ReasoningLevel[] WithNone = [ReasoningLevel.None, .. Common];
    private static readonly ReasoningLevel[] WithXHigh = [.. Common, ReasoningLevel.XHigh];
    private static readonly ReasoningLevel[] WithMax = [.. WithXHigh, ReasoningLevel.Max];
    private static readonly ReasoningLevel[] Budget = [.. WithNone, ReasoningLevel.XHigh, ReasoningLevel.Max];
    private static readonly ReasoningLevel[] DeepSeekLevels = [ReasoningLevel.None, ReasoningLevel.Low, ReasoningLevel.High, ReasoningLevel.Max];
    private static readonly ReasoningLevel[] Binary = [ReasoningLevel.Low, ReasoningLevel.High];
    private static readonly ConcurrentDictionary<EndpointModel, byte> Rejections = new();

    private readonly record struct EndpointModel(string ProviderId, string Endpoint, string ModelId)
    {
        public static EndpointModel For(ProviderConfig provider, string modelId)
        {
            var endpoint = IsAnthropic(provider)
                ? LlmUrl.JoinV1(provider.BaseUrl, "messages")
                : LlmUrl.Join(provider.BaseUrl, "chat/completions");
            if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
                endpoint = uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);
            return new(provider.Id.ToUpperInvariant(), endpoint, modelId.ToUpperInvariant());
        }
    }

    /// <summary>Resolves each limit independently. Supplier detection belongs to this provider's model entry.</summary>
    public static ResolvedModelCapacity ResolveCapacity(ProviderConfig provider, ModelConfig model) => ResolveCapacity(model);

    public static ResolvedModelCapacity ResolveCapacity(ModelConfig model)
    {
        var builtIn = BuiltInCapacity(model);
        var (context, contextSource) = ResolveLimit(model.ContextWindowAuto, model.ContextWindow,
            model.DetectedContextWindow, builtIn.ContextWindow, ModelConfig.DefaultContextWindow);
        var (output, outputSource) = ResolveLimit(model.MaxOutputAuto, model.MaxOutput,
            model.DetectedMaxOutput, builtIn.MaxOutput, ModelConfig.DefaultMaxOutput);
        return new(context, output, contextSource, outputSource);
    }

    private static (int Tokens, ModelCapacitySource Source) ResolveLimit(
        bool automatic, int configured, int? detected, int? builtIn, int estimate)
    {
        if (!automatic && configured > 0) return (configured, ModelCapacitySource.Manual);
        if (detected is > 0) return (detected.Value, ModelCapacitySource.Detected);
        if (builtIn is > 0) return (builtIn.Value, ModelCapacitySource.BuiltIn);
        return (estimate, ModelCapacitySource.Estimate);
    }

    // Canonical API model IDs and published snapshots. Unrecognized IDs use detection or the estimate.
    private static (int? ContextWindow, int? MaxOutput) BuiltInCapacity(ModelConfig model) => model.Id.ToLowerInvariant() switch
    {
        // OpenAI model cards.
        "gpt-6.2-astra" or "gpt-6.2-sol" or "gpt-5.4" or "gpt-5.4-2026-03-05" => (1_050_000, 128_000),
        "gpt-5.2" or "gpt-5.2-2025-12-11" => (400_000, 128_000),
        // Anthropic's Models overview, using the Claude API model IDs.
        "claude-fable-5" or "claude-fable-5-1" or "claude-fable-5-2" or "claude-mythos-5" or "claude-mythos-5-1" or "claude-mythos-5-2"
            or "claude-opus-5-5" or "claude-opus-5" or "claude-opus-4-8" or "claude-opus-4-7" or "claude-opus-4-6"
            or "claude-sonnet-5-5" or "claude-sonnet-5" or "claude-sonnet-4-6" or "claude-haiku-5-5" => (1_000_000, 128_000),
        "claude-opus-4-5" or "claude-opus-4-5-20251101" or "claude-sonnet-4-5" or "claude-sonnet-4-5-20250929"
            or "claude-sonnet-4" or "claude-sonnet-4-20250514" or "claude-haiku-4-5" or "claude-haiku-4-5-20251001" => (200_000, 64_000),
        "claude-opus-4-1" or "claude-opus-4-1-20250805" or "claude-opus-4" or "claude-opus-4-20250514" => (200_000, 32_000),
        // DeepSeek Models API metadata.
        "deepseek-flash" or "deepseek-v4-pro" => (1_048_576, 393_216),
        _ => (null, null),
    };

    public static bool SupportsImageInput(ProviderConfig provider, ModelConfig model) =>
        model.Capabilities.ImageInputSupported ?? VisionCatalog(provider, model)?.ImageInputSupported ?? true;

    internal static bool CanStreamVision(LlmRequest request) => request.Model.Capabilities.Streaming
        && SupportsImageInput(request.Provider, request.Model)
        && (request.Model.Capabilities.VisionStreaming ?? VisionCatalog(request.Provider, request.Model)?.VisionStreaming) == true;

    private static ModelCatalogCapabilities? VisionCatalog(ProviderConfig provider, ModelConfig model) =>
        model.CatalogCapabilities is { } catalog
            && (catalog.Protocol is null || string.Equals(catalog.Protocol, Protocol(provider), StringComparison.OrdinalIgnoreCase))
                ? catalog : null;

    public static ResolvedReasoningCapabilities ResolveReasoning(ProviderConfig provider, ModelConfig model) =>
        ResolveDeclaredReasoning(provider, model, suppressRejected: true);

    private static ResolvedReasoningCapabilities ResolveDeclaredReasoning(
        ProviderConfig provider, ModelConfig model, bool suppressRejected)
    {
        var catalog = model.CatalogCapabilities;
        if (catalog?.Protocol is { } protocol && !protocol.Equals(Protocol(provider), StringComparison.OrdinalIgnoreCase))
            catalog = null;

        var configuredDefault = model.Capabilities.DefaultReasoningLevel;
        var catalogDefault = catalog?.DefaultReasoningLevel;
        if (suppressRejected && WasReasoningRejected(provider, model))
            return new([], configuredDefault, catalogDefault, ReasoningCapabilitySource.Rejected);

        if (model.Capabilities.SupportedReasoningLevels is { } manualLevels)
            return new(InOrder(manualLevels), configuredDefault, catalogDefault, ReasoningCapabilitySource.Manual);
        if (catalog?.SupportedReasoningLevels is { } catalogLevels)
            return new(InOrder(catalogLevels), configuredDefault, catalogDefault, ReasoningCapabilitySource.Catalog);
        if (catalog?.SupportsReasoning == false)
            return new([], configuredDefault, catalogDefault, ReasoningCapabilitySource.Catalog);
        if (BuiltInLevels(provider, model) is { } builtIn)
            return new(InOrder(builtIn), configuredDefault, catalogDefault, ReasoningCapabilitySource.BuiltIn);
        return new([], configuredDefault, catalogDefault, ReasoningCapabilitySource.Unknown);
    }

    public static string PreferenceKey(ProviderConfig provider, ModelConfig model) => $"{provider.Id}/{model.Id}";

    public static ReasoningLevel ResolveMainDefault(SeekClawConfig config, ProviderConfig provider, ModelConfig model)
    {
        var capability = ResolveReasoning(provider, model);
        if (config.ReasoningPreferences.TryGetValue(PreferenceKey(provider, model), out var preferred)
            && IsMainDefault(preferred, capability))
            return preferred;
        if (capability.ConfiguredDefault is { } configured && IsMainDefault(configured, capability))
            return configured;
        return DefaultOrdinary(capability);
    }

    public static ReasoningLevel ResolveChildDefault(ProviderConfig provider, ModelConfig model) =>
        DefaultOrdinary(ResolveReasoning(provider, model));

    internal static bool WasReasoningRejected(ProviderConfig provider, ModelConfig model) =>
        Rejections.ContainsKey(EndpointModel.For(provider, model.Id));

    internal static void RecordReasoningRejection(ProviderConfig provider, ModelConfig model) =>
        Rejections.TryAdd(EndpointModel.For(provider, model.Id), 0);

    /// <summary>Clears observed rejections for this provider's request endpoint, optionally for a single model.</summary>
    public static void ClearReasoningRejections(ProviderConfig provider, string? modelId = null)
    {
        if (modelId is not null)
        {
            Rejections.TryRemove(EndpointModel.For(provider, modelId), out _);
            return;
        }

        var endpoint = EndpointModel.For(provider, "");
        foreach (var key in Rejections.Keys)
            if (key.ProviderId == endpoint.ProviderId && key.Endpoint == endpoint.Endpoint)
                Rejections.TryRemove(key, out _);
    }

    private static bool IsMainDefault(ReasoningLevel level, ResolvedReasoningCapabilities capability) =>
        level == ReasoningLevel.Ultra
        || (level == ReasoningLevel.Auto ? capability.OrdinaryLevels.Count == 0 : capability.OrdinaryLevels.Contains(level));

    private static ReasoningLevel DefaultOrdinary(ResolvedReasoningCapabilities capability) =>
        capability.CatalogDefault is { } catalog && capability.OrdinaryLevels.Contains(catalog)
            ? catalog
            : ReasoningLevelAdapter.ClosestOrdinary(capability.OrdinaryLevels, ReasoningLevel.Medium);

    private static IReadOnlyList<ReasoningLevel> InOrder(IEnumerable<ReasoningLevel> levels) =>
        Array.AsReadOnly(levels.Where(level => level.IsOrdinary()).Distinct().OrderBy(level => level.StrengthRank()).ToArray());

    internal static bool IsAnthropic(ProviderConfig provider) => provider.Kind.Equals("anthropic", StringComparison.OrdinalIgnoreCase);
    internal static string Protocol(ProviderConfig provider) => IsAnthropic(provider) ? "anthropic" : "openai";
    private static string ModelFamily(ModelConfig model) => SnapshotSuffix.Replace(model.Id.ToLowerInvariant(), "");

    // Use explicit model identities and the matching protocol. Unverified variants go through the catalog/manual path.
    private static ReasoningLevel[]? BuiltInLevels(ProviderConfig provider, ModelConfig model)
    {
        var id = ModelFamily(model);
        if (UsesDeepSeekReasoningProtocol(model))
            return DeepSeekLevels;
        if (IsAnthropic(provider))
        {
            if (UsesAnthropicAdaptiveThinking(provider, model))
                return id is "claude-sonnet-4-6" or "claude-opus-4-6" ? [.. Common, ReasoningLevel.Max] : WithMax;
            return id is "claude-3-7-sonnet" or "claude-opus-4" or "claude-opus-4-1" or "claude-sonnet-4"
                or "claude-opus-4-5" or "claude-sonnet-4-5" or "claude-haiku-4-5" ? Budget : null;
        }

        return id switch
        {
            "gpt-6.2-astra" or "gpt-6.2-sol" or "gpt-6-astra" or "gpt-6.1-sol" => WithMax,
            "gpt-6.1-terra" or "gpt-6-sol" or "gpt-6-luna"
                or "gpt-5.6" or "gpt-5.6-sol" or "gpt-5.6-terra" or "gpt-5.6-luna" => [ReasoningLevel.None, .. WithMax],
            "gpt-5.2" or "gpt-5.4" or "gpt-5.4-mini" or "gpt-5.4-nano" => [ReasoningLevel.None, .. WithXHigh],
            "gpt-5.1" => WithNone,
            "gpt-5" or "gpt-5-mini" or "gpt-5-nano" => [ReasoningLevel.Minimal, .. Common],
            "o1" or "o3" or "o3-mini" or "o4-mini" => Common,
            "gemini-2.5-pro" => [ReasoningLevel.Minimal, .. Common],
            "gemini-2.5-flash" or "gemini-2.5-flash-lite" => [ReasoningLevel.None, ReasoningLevel.Minimal, .. Common],
            "gemini-4-neon" or "gemini-4-hydrogen" => [ReasoningLevel.Minimal, .. WithXHigh],
            "gemini-4-oxygen" or "gemini-3.1-flash-lite" => [ReasoningLevel.Minimal, .. Common],
            "gemini-3-flash-preview" => [ReasoningLevel.Minimal, .. Common],
            "grok-3-mini" or "grok-3-mini-fast" => Binary,
            "grok-4.3" => [ReasoningLevel.None, ReasoningLevel.Low, ReasoningLevel.Medium],
            "grok-4.5" => Common,
            "grok-4.6" or "grok-4.7" => WithXHigh,
            _ => null,
        };
    }

    internal static bool UsesDeepSeekReasoningProtocol(ModelConfig model) =>
        ModelFamily(model) is "deepseek-flash" or "deepseek-v4-flash" or "deepseek-v4-pro";

    internal static bool UsesAnthropicAdaptiveThinking(ProviderConfig provider, ModelConfig model) =>
        IsAnthropic(provider) && ModelFamily(model) is "claude-sonnet-4-6" or "claude-opus-4-6" or "claude-opus-4-7"
            or "claude-opus-4-8" or "claude-opus-5" or "claude-opus-5-5" or "claude-sonnet-5" or "claude-sonnet-5-5"
            or "claude-haiku-5-5" or "claude-fable-5" or "claude-fable-5-1" or "claude-fable-5-2"
            or "claude-mythos-5" or "claude-mythos-5-1" or "claude-mythos-5-2";

    internal static bool HasCompletionTokenBudget(ProviderConfig provider, ModelConfig model) =>
        PrefersMaxCompletionTokens(provider, model)
        && (model.Capabilities.Reasoning || ResolveDeclaredReasoning(provider, model, suppressRejected: false)
            .OrdinaryLevels.Any(level => level != ReasoningLevel.None));

    private static bool PrefersMaxCompletionTokens(ProviderConfig provider, ModelConfig model) =>
        !ReasoningLevelAdapter.IsDeepSeek(provider, model)
        && !model.Id.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
        && !model.Id.StartsWith("grok-", StringComparison.OrdinalIgnoreCase);

    internal static bool AllowsOpenAiTemperature(ModelConfig model, string? effort)
    {
        var id = ModelFamily(model);
        if (id is "gpt-6.2-astra" or "gpt-6.2-sol" or "gpt-6-astra" or "gpt-5" or "gpt-5-mini" or "gpt-5-nano")
            return false;
        if (id is "gpt-5.1" or "gpt-5.2" or "gpt-5.4" or "gpt-5.4-mini" or "gpt-5.4-nano")
            return effort is null or "none";
        if (id is "gpt-6.1-sol" or "gpt-6.1-terra" or "gpt-6-sol" or "gpt-6-luna"
            or "gpt-5.6" or "gpt-5.6-sol" or "gpt-5.6-terra" or "gpt-5.6-luna")
            return effort == "none";
        return true;
    }
}
