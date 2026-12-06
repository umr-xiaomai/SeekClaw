using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SeekClaw.Runtime.Configuration;

namespace SeekClaw.Runtime.Providers;

internal static partial class LlmApiErrors
{
    public static bool IsJson(string? mediaType) => mediaType is not null
        && (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    public static LlmException FromBody(string providerId, int status, string body, TimeSpan? retryAfter)
    {
        JsonNode? payload = null;
        try { payload = JsonNode.Parse(body); }
        catch (JsonException) { }
        return FromPayload($"{providerId} returned HTTP {status}", payload, status,
            status is 408 or 409 or 429 or >= 500, retryAfter, fallback: body);
    }

    public static bool IsErrorPayload(JsonNode? payload) => payload is JsonObject root
        && (root["error"] is not null || ReadString(root["type"]) == "error" || ReadString(root["object"]) == "error"
            || IsContextCode(ReadCode(root["code"])) || IsContextCode(ReadString(root["type"])));

    public static LlmException FromPayload(string prefix, JsonNode? payload, int? status = null,
        bool retryable = false, TimeSpan? retryAfter = null, string? fallback = null)
    {
        var root = payload as JsonObject;
        var nested = root?["error"] as JsonObject;
        var code = ReadCode(nested?["code"]) ?? ReadCode(root?["code"]);
        var type = ReadString(nested?["type"]) ?? ReadString(root?["type"]);
        var parameter = ReadString(nested?["param"]) ?? ReadString(root?["param"]);
        var detail = ReadString(nested?["message"]) ?? ReadString(root?["error"])
            ?? ReadString(root?["message"]) ?? fallback ?? payload?.ToJsonString();
        if (string.IsNullOrWhiteSpace(detail)) detail = "(empty body)";
        if (detail.Length > 400 && fallback == detail) detail = detail[..400];
        return new LlmException($"{prefix}: {detail}", status, retryable)
        {
            ErrorCode = code ?? DeepSeekOptimizationPolicy.ClassifyErrorCode(status, detail),
            ErrorType = type,
            ErrorParameter = parameter,
            RetryAfter = retryAfter,
        };
    }

    internal static LlmException FromResponsePayload(ProviderConfig provider, string prefix, JsonNode? payload,
        int status, bool retryable = false, TimeSpan? retryAfter = null, string? fallback = null)
    {
        if (!OpenCodeRouting.IsActive(provider))
            return FromPayload(prefix, payload, status, retryable, fallback: fallback);

        // The streaming connection can return 200 even when the gateway error frame
        // carries the upstream status. Keep that status for route and quota diagnostics.
        var root = payload as JsonObject;
        var nested = root?["error"] as JsonObject;
        foreach (var node in new[]
        {
            nested?["status"], nested?["status_code"], nested?["statusCode"], nested?["code"],
            root?["status"], root?["status_code"], root?["statusCode"], root?["code"],
        })
            if (int.TryParse(ReadCode(node), out var reported) && reported is >= 400 and <= 599)
            {
                status = reported;
                retryable = reported is 408 or 409 or 429 or >= 500;
                break;
            }

        return OpenCodeRouting.ClassifyError(provider,
            FromPayload(prefix, payload, status, retryable, retryAfter, fallback), payload?.ToJsonString());
    }

    public static bool IsContextOverflow(LlmException failure) =>
        IsContextCode(failure.ErrorCode) || IsContextCode(failure.ErrorType)
        || (failure.StatusCode is null or 200 or 400 or 413 or 422 && IsContextMessage(failure.Message));

    public static LlmContextOverflowException ContextOverflow(ModelInfo candidate, LlmException failure) =>
        new(candidate, failure);

    private static bool IsContextCode(string? code) => code?.Trim().ToLowerInvariant() is
        "context_length_exceeded" or "context_window_exceeded" or "model_context_window_exceeded"
        or "context_window_overflow" or "max_context_length_exceeded" or "prompt_too_long"
        or "input_tokens_exceed_context_window" or "exceed_context_size_error";

    public static bool IsContextMessage(string detail) => ContextOverflowMessage().IsMatch(detail);

    // Some providers use only invalid_request_error and report the real limit in the message.
    // Match explicit prompt/context overflow statements. Generic token and HTTP 413 errors are ambiguous.
    [GeneratedRegex(@"\bprompt is too long\b|\b(?:prompt|input) (?:is )?(?:longer|larger) than (?:the )?(?:model'?s )?(?:maximum )?context (?:window|length)\b|\b(?:exceed(?:s|ed|ing)?|over) (?:the )?(?:model'?s )?(?:(?:maximum|available) )?context (?:window|length|size)\b|\b(?:maximum )?context (?:window|length|size) (?:has been |was |is )?exceeded\b|\bmaximum context length is\s+[\d,]+\s+tokens\b.{0,150}\b(?:requested|resulted in|provided|messages)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ContextOverflowMessage();

    private static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? ReadCode(JsonNode? node) => ReadString(node)
        ?? (node is JsonValue value && (value.TryGetValue<int>(out _) || value.TryGetValue<long>(out _))
            ? value.ToJsonString() : null);
}
