using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SeekClaw.Runtime.Configuration;

namespace SeekClaw.Runtime.Providers;

internal readonly record struct LlmRetryTiming(TimeSpan? Delay, DateTimeOffset? Deadline);

internal static partial class LlmApiErrors
{
    public static bool IsJson(string? mediaType) => mediaType is not null
        && (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    public static LlmException FromBody(string providerId, int status, string body, TimeSpan? retryAfter) =>
        FromBody(providerId, status, body, new LlmRetryTiming(retryAfter, null));

    public static LlmException FromBody(string providerId, int status, string body, LlmRetryTiming retryAfter)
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
        bool retryable = false, LlmRetryTiming retryAfter = default, string? fallback = null)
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
        var quotaExhausted = IsQuotaExhaustion(status, code, type, detail);
        return new LlmException($"{prefix}: {detail}", status, retryable && !quotaExhausted)
        {
            ErrorCode = code ?? (quotaExhausted ? "QUOTA" : status == 429 ? "RATE_LIMIT"
                : DeepSeekOptimizationPolicy.ClassifyErrorCode(status, detail)),
            ErrorType = type,
            ErrorParameter = parameter,
            RetryAfter = retryAfter.Delay,
            RetryAt = retryAfter.Deadline,
        };
    }

    internal static LlmException FromResponsePayload(ProviderConfig provider, string prefix, JsonNode? payload,
        int status, bool retryable = false, LlmRetryTiming retryAfter = default, string? fallback = null)
    {
        if (!OpenCodeRouting.IsActive(provider))
            return FromPayload(prefix, payload, status, retryable, retryAfter, fallback);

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

    internal static bool IsQuotaExhaustion(LlmException failure) =>
        IsQuotaExhaustion(failure.StatusCode, failure.ErrorCode, failure.ErrorType, failure.Message);

    private static bool IsQuotaExhaustion(int? status, string? code, string? type, string detail)
    {
        static bool IsQuotaCode(string? value) => value?.Trim().ToLowerInvariant() is
            "insufficient_quota" or "quota_exceeded" or "opencode_go_quota"
            or "billing_hard_limit_reached" or "insufficient_balance";
        return IsQuotaCode(code) || IsQuotaCode(type)
            || (status == 429 && !IsRateLimitCode(code) && !IsRateLimitCode(type)
                && (code?.Equals("quota", StringComparison.OrdinalIgnoreCase) == true
                    || type?.Equals("quota", StringComparison.OrdinalIgnoreCase) == true
                    || (!IsShortRateWindow(detail) && QuotaExhaustionMessage().IsMatch(detail))));
    }

    [GeneratedRegex(@"\b(?:insufficient[_ ]quota|quota (?:has been )?(?:exhausted|exceeded)|exceeded your current quota|billing hard limit|insufficient balance|insufficient credits)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuotaExhaustionMessage();

    internal static bool IsShortRateWindow(string detail) => ShortRateWindow().IsMatch(detail);

    [GeneratedRegex(@"\b(?:(?:per[ -]+|each +)(?:second|minute|hour)|(?:requests?|tokens?)/\s*(?:second|minute|hour)|rpm|tpm|rps|tps)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShortRateWindow();

    internal static bool IsRateLimitFailure(LlmException failure) =>
        failure.ContainsRateLimitFailure || failure.StatusCode == 429 || IsQuotaExhaustion(failure)
        || IsRateLimitCode(failure.ErrorCode) || IsRateLimitCode(failure.ErrorType);

    private static bool IsRateLimitCode(string? value) => value?.Trim().ToLowerInvariant() is
        "rate_limit" or "rate_limit_error" or "rate_limit_exceeded" or "opencode_go_throttled";

    internal static string UserMessage(LlmException failure)
    {
        if (failure.ContainsRateLimitFailure || RateLimitHint(failure) is not { } hint) return failure.Message;
        return hint + "\n" + failure.Message;
    }

    internal static string? RateLimitHint(LlmException failure)
    {
        if (!IsRateLimitFailure(failure)) return null;
        var quotaExhausted = IsQuotaExhaustion(failure);
        var help = failure.ContainsRateLimitFailure
            ? "模型请求因限流或额度不足失败，请检查供应商或切换模型。"
            : quotaExhausted
            ? "模型服务额度已耗尽，请检查账户额度或切换模型。"
            : "模型服务暂时限流，请稍后重试或切换模型。";
        if (failure.RetryAt is { } retryAt)
            help += $"服务商建议重试时间：{retryAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture)}。";
        return help;
    }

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
