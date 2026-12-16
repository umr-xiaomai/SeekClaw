using System.Text.Json.Nodes;
using SeekClaw.Runtime.Configuration;

namespace SeekClaw.Runtime.Providers;

public static class OpenCodeRouting
{
    private const string Host = "opencode.ai";
    private const string Go = "go";
    private const string Zen = "zen";
    internal const string QuotaCode = "opencode_go_quota";
    private const string ZenBillingCode = "opencode_zen_billing";

    private static readonly (string Api, string Kind)[] Dialects =
    [
        ("chat-completions", "openai"), ("messages", "anthropic"),
        ("responses", "openai-responses"), ("generate-content", "gemini"),
    ];

    public static bool IsActive(ProviderConfig provider) => Plan(provider) is not null;

    public static bool IsOfficial(ProviderConfig provider) =>
        OfficialPlan(provider.BaseUrl) is not null && Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var uri)
            && IsOfficialAuthority(uri);

    internal static bool CanSendCatalogHeaders(ProviderConfig provider, Uri catalog)
    {
        if (!IsActive(provider)) return true;
        var source = new Uri(provider.BaseUrl);
        return source.Scheme == catalog.Scheme && source.IdnHost.Equals(catalog.IdnHost, StringComparison.OrdinalIgnoreCase)
            && source.Port == catalog.Port && catalog.UserInfo.Length == 0;
    }

    internal static string? Plan(ProviderConfig provider) => provider.IsOpenCode ? Go : OfficialPlan(provider.BaseUrl);

    public static void ValidateProvider(ProviderConfig provider)
    {
        if (!IsActive(provider)) return;

        var baseUri = RequireHttpUrl(provider.BaseUrl, "base URL");
        ValidatePlan(provider, baseUri, "base URL");
        if (Uri.TryCreate(provider.ModelListUrl, UriKind.Absolute, out var modelListUri))
            ValidatePlan(provider, modelListUri, "model list URL");
    }

    public static string ResolveKind(ProviderConfig provider, ModelConfig model)
    {
        if (!IsActive(provider)) return provider.Kind;
        ValidateProvider(provider);
        var kind = KindForCapabilities(provider, model);
        if (kind is "openai" or "anthropic" or "openai-responses" or "gemini") return kind;
        throw new LlmException($"Unsupported OpenCode provider kind '{provider.Kind}'.", retryable: false);
    }

    internal static string KindForCapabilities(ProviderConfig provider, ModelConfig model) =>
        Catalog(provider, model)?.OpenCodeDialect ?? provider.Kind.Trim().ToLowerInvariant();

    public static string ModelId(ProviderConfig provider, ModelConfig model)
    {
        var id = model.Id;
        if (!IsActive(provider) || string.IsNullOrWhiteSpace(provider.Id)) return id;
        var prefix = provider.Id + "/";
        return id.Length > prefix.Length && id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? id[prefix.Length..]
            : id;
    }

    public static string ResolveEndpoint(ProviderConfig provider, ModelConfig model)
    {
        var kind = ResolveKind(provider, model);
        var suffix = kind.ToLowerInvariant() switch
        {
            "anthropic" => "messages",
            "openai-responses" => "responses",
            "gemini" => $"models/{Uri.EscapeDataString(ModelId(provider, model))}:streamGenerateContent",
            _ => "chat/completions",
        };
        if (!IsActive(provider))
            return kind.ToLowerInvariant() switch
            {
                "anthropic" => LlmUrl.JoinV1(provider.BaseUrl, suffix),
                "gemini" => AppendCustom(provider.BaseUrl, suffix, "v1beta", "alt=sse"),
                _ => LlmUrl.Join(provider.BaseUrl, suffix),
            };

        var query = kind == "gemini" ? "alt=sse" : null;
        if (OfficialPlan(provider.BaseUrl) is null)
            return AppendCustom(provider.BaseUrl, suffix, kind == "gemini" ? "v1beta" : "v1", query);

        var family = kind switch { "anthropic" => "anthropic/v1", "gemini" => "google/v1beta", _ => "openai/v1" };
        return LlmUrl.Join(OfficialRoot(Plan(provider)!), $"{family}/{suffix}") + (query is null ? "" : "?" + query);
    }

    public static string ResolveModelListEndpoint(ProviderConfig provider, string? url)
    {
        if (!IsActive(provider))
            return !string.IsNullOrWhiteSpace(url) ? url.Trim()
                : provider.Kind.Equals("anthropic", StringComparison.OrdinalIgnoreCase)
                    ? LlmUrl.JoinV1(provider.BaseUrl, "models") : LlmUrl.Join(provider.BaseUrl, "models");

        ValidateProvider(provider);
        var explicitUrl = string.IsNullOrWhiteSpace(url) ? provider.ModelListUrl : url;
        if (!string.IsNullOrWhiteSpace(explicitUrl))
        {
            var uri = RequireHttpUrl(explicitUrl, "model list URL");
            ValidatePlan(provider, uri, "model list URL");
            return OfficialPlan(uri.AbsoluteUri) is not null && uri.AbsolutePath.StartsWith("/zen/", StringComparison.Ordinal)
                ? LlmUrl.Join(OfficialRoot(Plan(provider)!), "v1/models")
                : explicitUrl.Trim();
        }

        return OfficialPlan(provider.BaseUrl) is not null
            ? LlmUrl.Join(OfficialRoot(Plan(provider)!), "v1/models")
            : AppendCustom(provider.BaseUrl, "models", provider.Kind.Equals("gemini", StringComparison.OrdinalIgnoreCase) ? "v1beta" : "v1");
    }

    internal static ModelCatalogCapabilities? Catalog(ProviderConfig provider, ModelConfig model) =>
        Plan(provider) is { } plan && model.CatalogCapabilities is { } catalog
            && string.Equals(catalog.OpenCodePlan, plan, StringComparison.OrdinalIgnoreCase) ? catalog : null;

    public static bool AllowsTemperature(LlmRequest request) => Catalog(request.Provider, request.Model)?.TemperatureSupported != false;

    public static int? ClampMaxOutput(ProviderConfig provider, ModelConfig model, int? requested) =>
        Catalog(provider, model) is not null && model.DetectedMaxOutput is > 0 and var limit && requested is { } count
            ? Math.Min(count, limit) : requested;

    internal static ModelCatalogCapabilities ParseCatalog(ProviderConfig provider, JsonObject? model)
    {
        var api = model?["api"] as JsonObject;
        var recommended = ReadString(model?["recommended_api"]);
        // A dialect must be advertised with the expected base on the same plan. The
        // advertised URL is checked as metadata and is never used as a request target.
        var plan = Plan(provider)!;
        bool IsAdvertised((string Api, string Kind) entry)
        {
            if (api?[entry.Api] is not JsonObject route) return false;
            var baseUrl = ReadString(route["base_url"]);
            return baseUrl is null || string.Equals(OfficialPlan(baseUrl), plan, StringComparison.Ordinal)
                && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && IsOfficialAuthority(uri)
                && string.Equals(uri.AbsolutePath.TrimEnd('/'), new Uri(OfficialRoot(plan)).AbsolutePath + "/" +
                    (entry.Kind switch { "anthropic" => "anthropic/v1", "gemini" => "google/v1beta", _ => "openai/v1" }), StringComparison.Ordinal);
        }
        var dialect = Dialects.Where(IsAdvertised)
            .OrderByDescending(entry => entry.Api == recommended)
            .ThenByDescending(entry => recommended == "interactions" && entry.Api == "generate-content")
            .Select(entry => entry.Kind).FirstOrDefault();
        var capabilities = model?["capabilities"] as JsonObject;
        var reasoning = capabilities?["reasoning"] as JsonObject;
        var reasoningSupported = ReadBoolean(reasoning?["supported"]);
        var effort = (reasoning?["effort"] as JsonArray)?.Select(ReadString)
            .Select(value => ReasoningLevelExtensions.TryParse(value, out var level) && level.IsOrdinary() ? (ReasoningLevel?)level : null)
            .OfType<ReasoningLevel>().Distinct().ToList();
        if (reasoningSupported == false) effort = [];
        else if (ReadBoolean(reasoning?["toggle"]) == true && effort is { Count: > 0 } && !effort.Contains(ReasoningLevel.None))
            effort.Add(ReasoningLevel.None);

        var input = (model?["modalities"] as JsonObject)?["input"] as JsonArray;
        return new ModelCatalogCapabilities
        {
            OpenCodePlan = plan,
            OpenCodeDialect = dialect,
            Protocol = dialect,
            TemperatureSupported = ReadBoolean(capabilities?["temperature"]),
            SupportsReasoning = reasoningSupported,
            SupportedReasoningLevels = effort,
            ImageInputSupported = input is null ? null : input.Select(ReadString).Any(value => value is not null
                && (value.Equals("image", StringComparison.OrdinalIgnoreCase) || value.StartsWith("image/", StringComparison.OrdinalIgnoreCase))),
        };
    }

    public static LlmException CreateError(ProviderConfig provider, int status, string body, TimeSpan? retryAfter) =>
        CreateError(provider, status, body, new LlmRetryTiming(retryAfter, null));

    internal static LlmException CreateError(ProviderConfig provider, int status, string body, LlmRetryTiming retryAfter) =>
        ClassifyError(provider, LlmApiErrors.FromBody(provider.Id, status, body, retryAfter), body);

    internal static LlmException ClassifyError(ProviderConfig provider, LlmException error, string? raw = null)
    {
        var plan = Plan(provider);
        if (plan is null
            || (plan == Go && error.ErrorCode?.StartsWith("opencode_go_", StringComparison.Ordinal) == true)
            || (plan == Zen && error.ErrorCode == ZenBillingCode)
            || LlmApiErrors.IsContextOverflow(error)) return error;
        var detail = $"{error.ErrorCode} {error.ErrorType} {error.Message} {raw}".ToLowerInvariant();
        var status = error.StatusCode;
        var (code, help, retryable) = detail switch
        {
            _ when plan == Zen && status is (401 or 402)
                && ContainsAny(detail, "insufficientbalance", "insufficient_balance", "insufficient balance", "balance required", "insufficient credits") =>
                (ZenBillingCode, "OpenCode Zen balance is insufficient. If you have a Go subscription, check whether your base URL points to the Zen billing endpoint and switch to the OpenCode Go endpoint", false),
            _ when plan != Go => (null, null, error.Retryable),
            _ when ContainsAny(detail, "missingsessionid", "missing_session_id", "missing session id", "x-opencode-session is required") =>
                ("opencode_go_session", "OpenCode Go requires the x-opencode-session header. Check that the proxy forwards it", false),
            _ when detail.Contains("hosted outside europe and the united states", StringComparison.Ordinal) =>
                ("opencode_go_region", "If your workspace permits global hosting, choose Global under Settings > Privacy > Regions", false),
            _ when ContainsAny(detail, "privacy", "data retention", "zero data retention", "data policy") =>
                ("opencode_go_privacy", "Check the workspace data controls under Settings > Privacy", false),
            _ when ContainsAny(detail, "missing model", "model_not_found", "model not found", "model is required", "unknown model", "model id is required", "model id not found", "invalid model id", "model_not_supported", "invalid_model", "model does not exist", "modelid is required", "model id missing") =>
                ("opencode_go_model", "Check the model ID against the OpenCode Go catalog", false),
            _ when status is 402 || ContainsAny(detail, "insufficient_balance", "insufficient balance", "balance required", "insufficient credits", "payment required") =>
                ("opencode_go_billing", "Check the Go subscription and route. Zen balance is billed separately", false),
            _ when ContainsAny(detail, "insufficient_quota", "quota_exceeded", "quotaexceeded")
                || (!LlmApiErrors.IsShortRateWindow(detail)
                    && ContainsAny(detail, "quota exhausted", "quota exceeded", "quota has been exceeded", "usage limit", "usage quota", "monthly limit", "weekly limit", "rolling limit", "subscription limit", "spending limit", "limit exceeded for", "exceeded your go limit")) =>
                (QuotaCode, "OpenCode Go usage quota exhausted. Check the reset time or select another configured Go model", false),
            _ when (status is 403 or null or 200) && ContainsAny(detail, "free-tier", "free tier", "free model", "freemodel", "only available from within opencode", "only available in opencode", "only available through opencode", "only available to opencode") =>
                ("opencode_go_free_tier", "Free-tier chat models require the OpenCode client. Select a paid Go model for API access", false),
            _ when status == 404 || ContainsAny(detail, "not entitled", "entitlement", "not available on", "subscription required", "wrong route", "wrong plan", "unsupported endpoint", "not supported at this endpoint") =>
                ("opencode_go_route", "Check the OpenCode Go plan entitlement and the configured model route", false),
            _ when status == 403 =>
                ("opencode_go_route", "Check the OpenCode Go entitlement and model route. Free-tier chat models require the OpenCode client", false),
            _ when status is 429 || ContainsAny(detail, "rate_limit", "rate limit", "too many requests", "throttl", "overloaded_error") =>
                ("opencode_go_throttled", "OpenCode Go is throttling requests", true),
            _ => (null, null, error.Retryable),
        };
        return code is null ? error : new LlmException($"{help}. {error.Message}", status, retryable, error)
        {
            ErrorCode = code,
            ErrorType = error.ErrorType,
            ErrorParameter = error.ErrorParameter,
            RetryAfter = error.RetryAfter,
            RetryAt = error.RetryAt,
        };
    }

    private static bool ContainsAny(string text, params string[] fragments) => fragments.Any(text.Contains);

    internal static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool? ReadBoolean(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    private static string OfficialRoot(string plan) => $"https://{Host}/inference" + (plan == Go ? "/go" : "");

    private static string? OfficialPlan(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)
            || !uri.IdnHost.TrimEnd('.').Equals(Host, StringComparison.OrdinalIgnoreCase)) return null;
        var path = Uri.UnescapeDataString(uri.AbsolutePath).TrimEnd('/');
        if (IsPlanPath(path, "/zen/go") || IsPlanPath(path, "/inference/go")) return Go;
        if (IsPlanPath(path, "/zen") || IsPlanPath(path, "/inference")) return Zen;
        return null;
    }

    private static bool IsPlanPath(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);

    private static bool IsOfficialAuthority(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
        && uri.UserInfo.Length == 0 && uri.IdnHost.Equals(Host, StringComparison.OrdinalIgnoreCase);

    private static Uri RequireHttpUrl(string url, string role) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri : throw new LlmException($"Invalid OpenCode {role}. Use an absolute HTTP or HTTPS URL.", retryable: false);

    private static void ValidatePlan(ProviderConfig provider, Uri uri, string role)
    {
        if (OfficialPlan(uri.AbsoluteUri) is not { } target) return;
        if (!IsOfficialAuthority(uri))
            throw new LlmException($"OpenCode {role} must use https://{Host} with the standard HTTPS port.", retryable: false);
        if (Plan(provider) != target)
            throw new LlmException($"OpenCode {role} uses the {target} plan while provider '{provider.Id}' is configured for {Plan(provider)}.", retryable: false);
    }

    private static string AppendCustom(string url, string suffix, string version, string? query = null)
    {
        var uri = RequireHttpUrl(url, "base URL");
        var endpoint = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (uri.AbsolutePath == "/") endpoint = LlmUrl.Join(endpoint, version);
        return LlmUrl.Join(endpoint, suffix) + uri.Query + (query is null ? "" : (uri.Query.Length > 0 ? "&" : "?") + query);
    }
}
