using System.Text.Json;
using System.Text.Json.Serialization;
using SeekClaw.Runtime.Configuration;

namespace SeekClaw.Runtime.Providers;

/// <summary>
/// Provider-neutral reasoning depth. UI and session code only exchange this enum; wire clients
/// are responsible for translating it to provider-specific parameters.
/// </summary>
[JsonConverter(typeof(ReasoningLevelJsonConverter))]
public enum ReasoningLevel
{
    None = 0,
    Low = 1,
    Medium = 2,
    High = 3,
    Max = 4,
    XHigh = 5,
    Ultra = 6,
    Auto = 7,
    Minimal = 8,
}

public sealed class ReasoningLevelJsonConverter : JsonConverter<ReasoningLevel>
{
    public override ReasoningLevel Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String
            && ReasoningLevelExtensions.TryParse(reader.GetString(), out var parsed))
            return parsed;
        if (reader.TokenType == JsonTokenType.Number
            && reader.TryGetInt32(out var numeric)
            && Enum.IsDefined(typeof(ReasoningLevel), numeric))
            return (ReasoningLevel)numeric;
        throw new JsonException("Invalid reasoning level");
    }

    public override void Write(Utf8JsonWriter writer, ReasoningLevel value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToWireValue());
}

internal sealed class UserReasoningDefaultJsonConverter : JsonConverter<ReasoningLevel?>
{
    public override ReasoningLevel? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        ReadSelection(ref reader);

    public override void Write(Utf8JsonWriter writer, ReasoningLevel? value, JsonSerializerOptions options)
    {
        if (value is { } level) writer.WriteStringValue(level.NormalizeUserSelection().ToWireValue());
        else writer.WriteNullValue();
    }

    internal static ReasoningLevel ReadSelection(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String)
            return ReasoningLevelExtensions.ParseUserSelection(reader.GetString());
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
            return ((ReasoningLevel)number).NormalizeUserSelection();
        reader.Skip();
        return ReasoningLevel.Medium;
    }
}

internal sealed class UserReasoningPreferencesJsonConverter : JsonConverter<Dictionary<string, ReasoningLevel>>
{
    public override Dictionary<string, ReasoningLevel> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected reasoning preferences object.");
        var preferences = new Dictionary<string, ReasoningLevel>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var model = reader.GetString()!;
            if (!reader.Read()) throw new JsonException("Missing reasoning preference.");
            preferences[model] = UserReasoningDefaultJsonConverter.ReadSelection(ref reader);
        }
        if (reader.TokenType != JsonTokenType.EndObject) throw new JsonException("Incomplete reasoning preferences object.");
        return preferences;
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, ReasoningLevel> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (model, level) in value) writer.WriteString(model, level.NormalizeUserSelection().ToWireValue());
        writer.WriteEndObject();
    }
}

public static class ReasoningLevelExtensions
{
    public static string ToWireValue(this ReasoningLevel level) => level switch
    {
        ReasoningLevel.None => "none",
        ReasoningLevel.Low => "low",
        ReasoningLevel.Medium => "medium",
        ReasoningLevel.High => "high",
        ReasoningLevel.Max => "max",
        ReasoningLevel.XHigh => "xhigh",
        ReasoningLevel.Ultra => "ultra",
        ReasoningLevel.Auto => "auto",
        ReasoningLevel.Minimal => "minimal",
        _ => throw new ArgumentOutOfRangeException(nameof(level)),
    };

    internal static ReasoningLevel NormalizeUserSelection(this ReasoningLevel level) =>
        level != ReasoningLevel.None && Enum.IsDefined(level) ? level : ReasoningLevel.Medium;

    internal static ReasoningLevel ParseUserSelection(string? value) =>
        TryParse(value, out var level) && string.Equals(value?.Trim(), level.ToWireValue(), StringComparison.OrdinalIgnoreCase)
            ? level.NormalizeUserSelection() : ReasoningLevel.Medium;

    public static bool IsOrdinary(this ReasoningLevel level) =>
        level is ReasoningLevel.None or ReasoningLevel.Minimal or ReasoningLevel.Low or ReasoningLevel.Medium
            or ReasoningLevel.High or ReasoningLevel.XHigh or ReasoningLevel.Max;

    public static int StrengthRank(this ReasoningLevel level) => level switch
    {
        ReasoningLevel.None => 0,
        ReasoningLevel.Minimal => 1,
        ReasoningLevel.Low => 2,
        ReasoningLevel.Medium => 3,
        ReasoningLevel.High => 4,
        ReasoningLevel.XHigh => 5,
        ReasoningLevel.Max => 6,
        _ => -1,
    };

    public static bool TryParse(string? value, out ReasoningLevel level)
    {
        level = ReasoningLevel.None;
        return !string.IsNullOrWhiteSpace(value)
               && Enum.TryParse(value, ignoreCase: true, out level)
               && Enum.IsDefined(level);
    }
}

/// <summary>Central provider/model adaptation for the neutral reasoning depth.</summary>
public static class ReasoningLevelAdapter
{
    /// <summary>Resolves the ordinary setting for one actual provider request.</summary>
    public static ReasoningLevel Normalize(ProviderConfig provider, ModelConfig model, ReasoningLevel requested)
    {
        if (requested == ReasoningLevel.Auto) return ReasoningLevel.Auto;
        var levels = ModelCapabilityResolver.ResolveReasoning(provider, model).OrdinaryLevels;
        if (requested == ReasoningLevel.Ultra)
        {
            for (var i = levels.Count - 1; i >= 0; i--)
                if (levels[i] != ReasoningLevel.None)
                    return levels[i];
            return ReasoningLevel.Auto;
        }
        if (requested == ReasoningLevel.None)
            return levels.Contains(ReasoningLevel.None) ? ReasoningLevel.None : ReasoningLevel.Auto;
        // Keep the legacy DeepSeek XHigh selection at its native maximum when the
        // verified ladder offers Max but has no separate XHigh effort.
        if (requested == ReasoningLevel.XHigh && !levels.Contains(ReasoningLevel.XHigh)
            && levels.Contains(ReasoningLevel.Max) && ModelCapabilityResolver.UsesDeepSeekReasoningProtocol(model))
            return ReasoningLevel.Max;
        return ClosestOrdinary(levels, requested);
    }

    internal static ReasoningLevel ClosestOrdinary(IReadOnlyList<ReasoningLevel> levels, ReasoningLevel requested)
    {
        if (!requested.IsOrdinary()) return ReasoningLevel.Auto;
        return levels.Where(level => level != ReasoningLevel.None)
            .OrderBy(level => Math.Abs(level.StrengthRank() - requested.StrengthRank()))
            .ThenBy(level => level.StrengthRank())
            .FirstOrDefault(ReasoningLevel.Auto);
    }

    public static string? OpenAiEffort(LlmRequest request)
    {
        if (DeepSeekOptimizationPolicy.UsesThinkingWire(request) || IsDeepSeek(request.Provider, request.Model))
            return DeepSeekEffort(request);
        var effective = Normalize(request.Provider, request.Model, request.ReasoningLevel);
        if (!effective.IsOrdinary()) return null;
        var key = effective.ToWireValue();
        var mapped = request.Provider.ReasoningEffortMap?
            .FirstOrDefault(item => item.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value?.Trim();
        // Configuration can select a provider-specific alias. Internal modes are never wire aliases.
        if (!string.IsNullOrEmpty(mapped)
            && !mapped.Equals("ultra", StringComparison.OrdinalIgnoreCase)
            && !mapped.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return mapped;
        return key;
    }

    internal static bool IsThinkingRequested(LlmRequest request) =>
        request.EnableThinking || request.ReasoningLevel == ReasoningLevel.Ultra;

    internal static string? DeepSeekEffort(LlmRequest request)
    {
        if (DeepSeekOptimizationPolicy.UsesThinkingWire(request) && !IsThinkingRequested(request)) return null;
        return Normalize(request.Provider, request.Model, request.ReasoningLevel) switch
        {
            ReasoningLevel.Minimal or ReasoningLevel.Low => "low",
            ReasoningLevel.Medium or ReasoningLevel.High => "high",
            ReasoningLevel.XHigh or ReasoningLevel.Max => "max",
            _ => null,
        };
    }

    internal static string? AnthropicAdaptiveEffort(LlmRequest request)
    {
        if (!IsThinkingRequested(request)
            || !ModelCapabilityResolver.UsesAnthropicAdaptiveThinking(request.Provider, request.Model))
            return null;
        return Normalize(request.Provider, request.Model, request.ReasoningLevel) switch
        {
            ReasoningLevel.Low => "low",
            ReasoningLevel.Medium => "medium",
            ReasoningLevel.High => "high",
            ReasoningLevel.XHigh => "xhigh",
            ReasoningLevel.Max => "max",
            _ => null,
        };
    }

    public static int AnthropicBudget(LlmRequest request)
    {
        if (!IsThinkingRequested(request) || ModelCapabilityResolver.UsesAnthropicAdaptiveThinking(request.Provider, request.Model))
            return 0;
        var effective = Normalize(request.Provider, request.Model, request.ReasoningLevel);
        if (effective is ReasoningLevel.Auto or ReasoningLevel.None) return 0;

        var baseBudget = Math.Max(1_024, request.ThinkingBudgetTokens);
        var multiplier = effective switch
        {
            ReasoningLevel.Minimal => 0.125,
            ReasoningLevel.Low => 0.25,
            ReasoningLevel.Medium => 1.0,
            ReasoningLevel.High => 2.0,
            ReasoningLevel.XHigh => 4.0,
            ReasoningLevel.Max => 8.0,
            _ => 0.0,
        };

        var requestedOutput = request.MaxTokens ?? ModelCapabilityResolver.ResolveCapacity(request.Provider, request.Model).MaxOutput;
        var maxOutput = OpenCodeRouting.ClampMaxOutput(request.Provider, request.Model, requestedOutput) ?? requestedOutput;
        if (maxOutput < 2_048) return 0;
        var answerReserve = Math.Min(4_096, Math.Max(1_024, maxOutput / 4));
        var budgetCap = maxOutput - answerReserve;
        var requested = (int)Math.Clamp(baseBudget * multiplier, 1_024, int.MaxValue);
        return Math.Min(requested, budgetCap);
    }

    // Inspect the candidate dialect without validating the route before ProviderManager handles errors.
    internal static string WireKind(LlmRequest request) => OpenCodeRouting.IsActive(request.Provider)
        ? OpenCodeRouting.KindForCapabilities(request.Provider, request.Model) : request.Provider.Kind.ToLowerInvariant();

    internal static bool HasWireReasoning(LlmRequest request) => WireKind(request) switch
    {
        "openai" => DeepSeekOptimizationPolicy.ThinkingWire(request) is not null || OpenAiEffort(request) is not null,
        "anthropic" => DeepSeekOptimizationPolicy.UsesThinkingWire(request)
            ? DeepSeekOptimizationPolicy.ThinkingWire(request) is not null
                || DeepSeekOptimizationPolicy.AnthropicOutputConfigWire(request) is not null
            : AnthropicAdaptiveEffort(request) is not null || AnthropicBudget(request) > 0,
        "openai-responses" => OpenAiEffort(request) is not null,
        "gemini" => GeminiClient.HasWireReasoning(request),
        _ => false,
    };

    internal static bool IsDeepSeek(ProviderConfig provider, ModelConfig model) =>
        provider.Id.Contains("deepseek", StringComparison.OrdinalIgnoreCase)
        || provider.BaseUrl.Contains("deepseek", StringComparison.OrdinalIgnoreCase)
        || model.Id.Contains("deepseek", StringComparison.OrdinalIgnoreCase);
}
