using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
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
    private static readonly ConcurrentDictionary<EndpointModel, byte> VisionStreamRejections = new();

    private readonly record struct EndpointModel(string ProviderId, string EndpointDigest, string ModelId)
    {
        public static EndpointModel For(ProviderConfig provider, ModelConfig model)
        {
            var endpoint = provider.BaseUrl;
            try { endpoint = OpenCodeRouting.ResolveEndpoint(provider, model); }
            catch (LlmException) { /* Validate the route when it is used, not when checking capability hints. */ }

            // HttpRequestUrl omits user info and fragments. Hash the query with the endpoint
            // because it can select a deployment or API version as well as carry credentials.
            if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
                endpoint = uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
            return new(provider.Id.ToUpperInvariant(), digest, OpenCodeRouting.ModelId(provider, model).ToUpperInvariant());
        }
    }

    /// <summary>Resolves each limit independently. Supplier detection belongs to this provider's model entry.</summary>
    public static ResolvedModelCapacity ResolveCapacity(ProviderConfig provider, ModelConfig model) =>
        ResolveCapacity(model, useDetected: model.CatalogCapabilities?.OpenCodePlan is null
            || OpenCodeRouting.Catalog(provider, model) is not null);

    public static ResolvedModelCapacity ResolveCapacity(ModelConfig model) => ResolveCapacity(model, useDetected: true);

    /// <summary>
    /// Output ceiling carried by actual model requests. Auto-detected provider limits can be a
    /// large share of the context window; cap those at the default output budget so replies do not
    /// reserve most of the window, while preserving explicit manual overrides.
    /// </summary>
    public static int ResolveRequestOutputLimit(ProviderConfig provider, ModelConfig model)
    {
        var output = ResolveCapacity(provider, model).MaxOutput;
        return model.MaxOutputAuto ? Math.Min(output, ModelConfig.DefaultMaxOutput) : output;
    }

    private static ResolvedModelCapacity ResolveCapacity(ModelConfig model, bool useDetected)
    {
        var builtIn = BuiltInCapacity(model);
        var (context, contextSource) = ResolveLimit(model.ContextWindowAuto, model.ContextWindow,
            useDetected ? model.DetectedContextWindow : null, builtIn.ContextWindow, ModelConfig.DefaultContextWindow);
        var estimatedMaxOutput = Math.Clamp(context / 4, 1, ModelConfig.DefaultMaxOutput);
        var (output, outputSource) = ResolveLimit(model.MaxOutputAuto, model.MaxOutput,
            useDetected ? model.DetectedMaxOutput : null, builtIn.MaxOutput, estimatedMaxOutput);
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
        "gpt-6.3-astra" or "gpt-6.2-astra" or "gpt-6.2-sol" or "gpt-5.4" or "gpt-5.4-2026-03-05" => (1_050_000, 128_000),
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
        model.Capabilities.ImageInputSupported ?? MatchingCatalog(provider, model)?.ImageInputSupported ?? true;

    internal static bool CanStreamVision(LlmRequest request)
    {
        var provider = request.Provider;
        var model = request.Model;
        if (!model.Capabilities.Streaming || !SupportsImageInput(provider, model)) return false;
        var supported = model.Capabilities.VisionStreaming ?? MatchingCatalog(provider, model)?.VisionStreaming
            ?? OpenCodeRouting.IsOfficial(provider);
        return supported && !VisionStreamRejections.ContainsKey(EndpointModel.For(provider, model));
    }

    internal static void RecordVisionStreamRejection(LlmRequest request) =>
        VisionStreamRejections.TryAdd(EndpointModel.For(request.Provider, request.Model), 0);

    private static ModelCatalogCapabilities? MatchingCatalog(ProviderConfig provider, ModelConfig model)
    {
        if (OpenCodeRouting.IsActive(provider)) return OpenCodeRouting.Catalog(provider, model);
        return model.CatalogCapabilities is { OpenCodePlan: null } catalog
            && (catalog.Protocol is null || string.Equals(catalog.Protocol, Protocol(provider), StringComparison.OrdinalIgnoreCase))
                ? catalog : null;
    }

    public static ResolvedReasoningCapabilities ResolveReasoning(ProviderConfig provider, ModelConfig model) =>
        ResolveDeclaredReasoning(provider, model, suppressRejected: true);

    private static ResolvedReasoningCapabilities ResolveDeclaredReasoning(
        ProviderConfig provider, ModelConfig model, bool suppressRejected)
    {
        var catalog = MatchingCatalog(provider, model);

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
            && IsMainDefault(preferred.NormalizeUserSelection(), capability))
            return preferred.NormalizeUserSelection();
        if (capability.ConfiguredDefault is { } configured
            && IsMainDefault(configured.NormalizeUserSelection(), capability))
            return configured.NormalizeUserSelection();
        return DefaultOrdinary(capability);
    }

    public static ReasoningLevel ResolveChildDefault(ProviderConfig provider, ModelConfig model) =>
        DefaultOrdinary(ResolveReasoning(provider, model));

    internal static bool WasReasoningRejected(ProviderConfig provider, ModelConfig model) =>
        Rejections.ContainsKey(EndpointModel.For(provider, model));

    internal static void RecordReasoningRejection(ProviderConfig provider, ModelConfig model) =>
        Rejections.TryAdd(EndpointModel.For(provider, model), 0);

    /// <summary>Clears observed rejections for this provider's request endpoint, optionally for a single model.</summary>
    public static void ClearReasoningRejections(ProviderConfig provider, string? modelId = null)
    {
        if (modelId is not null)
        {
            var model = provider.Models.FirstOrDefault(model => string.Equals(model.Id, modelId, StringComparison.OrdinalIgnoreCase))
                ?? new ModelConfig { Id = modelId };
            var endpoint = EndpointModel.For(provider, model);
            foreach (var key in Rejections.Keys)
                if (key.ProviderId == endpoint.ProviderId && key.ModelId == endpoint.ModelId
                    && (OpenCodeRouting.IsActive(provider) || key.EndpointDigest == endpoint.EndpointDigest))
                    Rejections.TryRemove(key, out _);
            return;
        }

        var providerEndpoint = EndpointModel.For(provider, new ModelConfig());
        foreach (var key in Rejections.Keys)
            if (key.ProviderId == providerEndpoint.ProviderId
                && (OpenCodeRouting.IsActive(provider) || key.EndpointDigest == providerEndpoint.EndpointDigest))
                Rejections.TryRemove(key, out _);
    }

    private static bool IsMainDefault(ReasoningLevel level, ResolvedReasoningCapabilities capability) =>
        level is ReasoningLevel.Ultra or ReasoningLevel.Medium
        || (level == ReasoningLevel.Auto
            ? capability.OrdinaryLevels.All(option => option == ReasoningLevel.None)
            : capability.OrdinaryLevels.Contains(level));

    private static ReasoningLevel DefaultOrdinary(ResolvedReasoningCapabilities capability) =>
        capability.CatalogDefault is { } catalog && catalog != ReasoningLevel.None && capability.OrdinaryLevels.Contains(catalog)
            ? catalog
            : ReasoningLevelAdapter.ClosestOrdinary(capability.OrdinaryLevels, ReasoningLevel.Medium);

    private static IReadOnlyList<ReasoningLevel> InOrder(IEnumerable<ReasoningLevel> levels) =>
        Array.AsReadOnly(levels.Where(level => level.IsOrdinary()).Distinct().OrderBy(level => level.StrengthRank()).ToArray());

    internal static bool IsAnthropic(ProviderConfig provider) => provider.Kind.Equals("anthropic", StringComparison.OrdinalIgnoreCase);
    internal static bool IsAnthropic(ProviderConfig provider, ModelConfig model) => OpenCodeRouting.IsActive(provider)
        ? OpenCodeRouting.KindForCapabilities(provider, model) == "anthropic" : IsAnthropic(provider);
    internal static string Protocol(ProviderConfig provider) => IsAnthropic(provider) ? "anthropic" : "openai";
    private static string ModelFamily(ModelConfig model) => SnapshotSuffix.Replace(model.Id.ToLowerInvariant(), "");

    internal static bool SupportsPersistentReasoning(ModelConfig model) => ModelFamily(model) == "gpt-6.3-astra";

    // Use explicit model identities and the matching protocol. Unverified variants go through the catalog/manual path.
    private static ReasoningLevel[]? BuiltInLevels(ProviderConfig provider, ModelConfig model)
    {
        var id = ModelFamily(model);
        if (UsesDeepSeekReasoningProtocol(model))
            return DeepSeekLevels;
        if (IsAnthropic(provider, model))
        {
            if (UsesAnthropicAdaptiveThinking(provider, model))
                return id is "claude-sonnet-4-6" or "claude-opus-4-6" ? [.. Common, ReasoningLevel.Max] : WithMax;
            return id is "claude-3-7-sonnet" or "claude-opus-4" or "claude-opus-4-1" or "claude-sonnet-4"
                or "claude-opus-4-5" or "claude-sonnet-4-5" or "claude-haiku-4-5" ? Budget : null;
        }

        return id switch
        {
            "gpt-6.3-astra" or "gpt-6.2-astra" or "gpt-6.2-sol" or "gpt-6-astra" or "gpt-6.1-sol" => WithMax,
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
        IsAnthropic(provider, model) && ModelFamily(model) is "claude-sonnet-4-6" or "claude-opus-4-6" or "claude-opus-4-7"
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
        if (id is "gpt-6.3-astra" or "gpt-6.2-astra" or "gpt-6.2-sol" or "gpt-6-astra" or "gpt-5" or "gpt-5-mini" or "gpt-5-nano")
            return false;
        if (id is "gpt-5.1" or "gpt-5.2" or "gpt-5.4" or "gpt-5.4-mini" or "gpt-5.4-nano")
            return effort is null or "none";
        if (id is "gpt-6.1-sol" or "gpt-6.1-terra" or "gpt-6-sol" or "gpt-6-luna"
            or "gpt-5.6" or "gpt-5.6-sol" or "gpt-5.6-terra" or "gpt-5.6-luna")
            return effort == "none";
        return true;
    }
}
