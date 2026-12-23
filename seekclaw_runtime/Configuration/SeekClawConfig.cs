using SeekClaw.Runtime.Providers;
using System.Text.Json.Serialization;

namespace SeekClaw.Runtime.Configuration;

/// <summary>Root of ~/.seekclaw/config.json. All model/provider data is user data — never hard-coded.</summary>
public sealed class SeekClawConfig
{
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public double? Temperature { get; set; }

    private Dictionary<string, ReasoningLevel> _reasoningPreferences = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>New-session reasoning preferences keyed by canonical provider/model reference.</summary>
    [JsonConverter(typeof(UserReasoningPreferencesJsonConverter))]
    public Dictionary<string, ReasoningLevel> ReasoningPreferences
    {
        get => _reasoningPreferences;
        set
        {
            _reasoningPreferences = new(StringComparer.OrdinalIgnoreCase);
            if (value is not null)
                foreach (var (modelRef, level) in value)
                    _reasoningPreferences[modelRef] = level;
        }
    }

    public List<ProviderConfig> Providers { get; set; } = [];
    public RoutingConfig Routing { get; set; } = new();
    public AgentConfig Agent { get; set; } = new();
    public McpConfig Mcp { get; set; } = new();
    public SeekClaw.Runtime.ComputerUse.ComputerUseConfig ComputerUse { get; set; } = new();


    public ProviderConfig? FindProvider(string id) =>
        Providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}

public sealed class ProviderConfig
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>Wire protocol: openai | anthropic. Every OpenAI-compatible service (Ollama, LM Studio, OpenRouter, Azure…) uses "openai".</summary>
    public string Kind { get; set; } = "openai";
    public string BaseUrl { get; set; } = "";
    public string? ApiKey { get; set; }
    public string? Organization { get; set; }
    public string? Proxy { get; set; }
    public int TimeoutSeconds { get; set; } = 120;
    /// <summary>Optional URL used by the Desktop "fetch models" action; defaults to the provider /models endpoint.</summary>
    public string? ModelListUrl { get; set; }
    /// <summary>Opt a custom proxy into OpenCode Go routing and request identity.</summary>
    public bool IsOpenCode { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
    /// <summary>Optional neutral-level to provider wire-value overrides.</summary>
    public Dictionary<string, string>? ReasoningEffortMap { get; set; }
    /// <summary>
    /// Enables provider-native prompt caching hints. OpenAI-compatible providers keep using
    /// their automatic prefix cache; Anthropic requests add explicit cache checkpoints.
    /// Disable this for an Anthropic-compatible endpoint that does not accept cache_control.
    /// </summary>
    public bool PromptCaching { get; set; } = true;
    /// <summary>Optional hard limit for an image request body, in UTF-8 bytes.</summary>
    public int? MaxVisionRequestBytes { get; set; }
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; }
    public List<ModelConfig> Models { get; set; } = [];

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    /// <summary>Returns the API key explicitly stored in the configuration file.</summary>
    public string? ResolveApiKey() => ApiKey;
}

public sealed class ModelConfig : IJsonOnDeserialized
{
    public string Id { get; set; } = "";
    public string? Alias { get; set; }
    public const int DefaultContextWindow = 512_000;
    public const int DefaultMaxOutput = 128_000;
    private const int LegacyContextWindow = 1_000_000;
    private const int LegacyMaxOutput = 128_000;

    private int? _contextWindow;
    private int? _maxOutput;
    private bool? _contextWindowAuto;
    private bool? _maxOutputAuto;

    public int ContextWindow { get => _contextWindow ?? DefaultContextWindow; set => _contextWindow = value; }
    public int MaxOutput { get => _maxOutput ?? DefaultMaxOutput; set => _maxOutput = value; }

    public bool ContextWindowAuto
    {
        get => _contextWindow is not > 0 || _contextWindowAuto == true;
        set => _contextWindowAuto = value;
    }

    public bool MaxOutputAuto
    {
        get => _maxOutput is not > 0 || _maxOutputAuto == true;
        set => _maxOutputAuto = value;
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        // Only persisted values without a mode can be legacy defaults. Check after
        // reading all fields so explicit modes win regardless of JSON property order.
        if (_contextWindow == LegacyContextWindow) _contextWindowAuto ??= true;
        if (_maxOutput == LegacyMaxOutput) _maxOutputAuto ??= true;
    }

    public int? DetectedContextWindow { get; set; }
    public int? DetectedMaxOutput { get; set; }
    [JsonIgnore]
    public int EffectiveContextWindow => ModelCapabilityResolver.ResolveCapacity(this).ContextWindow;
    [JsonIgnore]
    public int EffectiveMaxOutput => ModelCapabilityResolver.ResolveCapacity(this).MaxOutput;
    public ModelCapabilities Capabilities { get; set; } = new();
    /// <summary>Provider-supplied observations; refreshes must keep manual Capabilities intact.</summary>
    public ModelCatalogCapabilities? CatalogCapabilities { get; set; }
    /// <summary>True opts in to Ultra delegation; false disables delegation; null has unknown provenance.</summary>
    public bool? SubAgentEnabled { get; set; }
    /// <summary>USD per 1M tokens.</summary>
    public decimal InputPricePerMTok { get; set; }
    public decimal OutputPricePerMTok { get; set; }
    /// <summary>Free-form routing tags: fast, quality, cheap, offline…</summary>
    public List<string>? Tags { get; set; }
    /// <summary>
    /// Eligible additional-context keys to inject eagerly for this model. When the context
    /// getter is enabled, an absent, null, or empty list defers every eligible key.
    /// </summary>
    public List<string>? InjectedAdditionalContextKeys { get; set; }
}

public sealed class ModelCatalogCapabilities
{
    private string? _openCodeDialect;
    private string? _openCodePlan;

    public string? Protocol { get; set; }
    public string? OpenCodeDialect
    {
        get => _openCodeDialect;
        set => _openCodeDialect = value?.Trim().ToLowerInvariant() switch
        {
            "openai" => "openai",
            "anthropic" => "anthropic",
            "openai-responses" => "openai-responses",
            "gemini" => "gemini",
            _ => null,
        };
    }
    public string? OpenCodePlan
    {
        get => _openCodePlan;
        set => _openCodePlan = value?.Trim().ToLowerInvariant() switch
        {
            "go" => "go",
            "zen" => "zen",
            _ => null,
        };
    }
    public bool? TemperatureSupported { get; set; }
    /// <summary>Fingerprint of the configured route that produced these observations.</summary>
    public string? RouteFingerprint { get; set; }
    public bool? SupportsReasoning { get; set; }
    public bool? ImageInputSupported { get; set; }
    public bool? VisionStreaming { get; set; }
    public List<ReasoningLevel>? SupportedReasoningLevels { get; set; }
    public ReasoningLevel? DefaultReasoningLevel { get; set; }
}

/// <summary>
/// Unified capability model. Business code must branch on these flags,
/// never on provider or model names.
/// </summary>
public sealed class ModelCapabilities
{
    public bool Streaming { get; set; } = true;
    public bool Thinking { get; set; }
    /// <summary>Legacy wire field. Older clients wrote this flag without reliable capability data.</summary>
    public bool Vision { get => true; set { } }
    /// <summary>Explicit image-input declaration. Null falls back to catalog data and legacy compatibility.</summary>
    public bool? ImageInputSupported { get; set; }
    /// <summary>Opt in only when this model and endpoint are known to support image input with SSE.</summary>
    public bool? VisionStreaming { get; set; }
    public bool Image { get; set; }
    public bool ToolCalling { get; set; } = true;
    public bool JsonMode { get; set; }
    public bool Reasoning { get; set; }
    /// <summary>Legacy coarse capability retained for config round-tripping. Resolve exact levels through ModelCapabilityResolver.</summary>
    public ReasoningLevel MaxReasoningLevel { get; set; } = ReasoningLevel.Max;
    /// <summary>Manual exact supported levels. Null delegates resolution to the catalog and built-ins; an empty list disables ordinary levels.</summary>
    public List<ReasoningLevel>? SupportedReasoningLevels { get; set; }
    /// <summary>Initial reasoning level for new sessions. Null uses the session fallback.</summary>
    [JsonConverter(typeof(UserReasoningDefaultJsonConverter))]
    public ReasoningLevel? DefaultReasoningLevel { get; set; }
    public bool Embedding { get; set; }
    public bool Mcp { get; set; } = true;
}

public sealed class RoutingConfig
{
    /// <summary>
    /// When true, a failed model request automatically fails over to the next candidate in
    /// the routing chain. When false, only the active model is tried and the turn stops with
    /// the real error instead of silently switching to another provider/model.
    /// </summary>
    public bool FailoverEnabled { get; set; } = true;

    /// <summary>
    /// Opt-in DeepSeek-specific request optimizations. The policy is intentionally separate from
    /// model selection so it can evolve independently as DeepSeek models/API surface change.
    /// </summary>
    public bool DeepSeekOptimizationEnabled { get; set; }

    /// <summary>Global failover chain, tried in order after the active model fails.</summary>
    public List<string> Fallback { get; set; } = [];

    /// <summary>priority | roundRobin | leastUsed | lowestCost | fastest | sticky</summary>
    public string LoadBalance { get; set; } = "priority";

    public RetryConfig Retry { get; set; } = new();
}

public sealed class RetryConfig
{
    public int MaxAttempts { get; set; } = 3;
    public double BaseDelaySeconds { get; set; } = 1.0;
    public double MaxDelaySeconds { get; set; } = 20.0;
    /// <summary>Consecutive failures before a model's circuit opens.</summary>
    public int CircuitBreakThreshold { get; set; } = 4;
    public double CircuitCooldownSeconds { get; set; } = 60.0;
}

public sealed class AgentConfig
{
    public int MaxSteps { get; set; } = 40;
    /// <summary>
    /// When true, automatically extends the step budget when a turn is still actively executing tools,
    /// driving multi-step tasks to completion without requiring the user to manually send "continue".
    /// </summary>
    public bool AutoExtendSteps { get; set; } = true;
    /// <summary>Maximum total steps permitted for a single turn when auto-extension is enabled.</summary>
    public int MaxTotalSteps { get; set; } = 300;
    public bool AutoVerify { get; set; } = true;
    public int MaxRepairAttempts { get; set; } = 3;
    /// <summary>Personality prompt key: pragmatic | friendly. Defaults to the pragmatic engineering voice.</summary>
    public string Personality { get; set; } = "pragmatic";
    /// <summary>Summarizes older history when the context window would overflow, so a single turn can keep going.</summary>
    public bool EnableContextCompaction { get; set; } = true;
    /// <summary>Opt-in distillation and recall of durable facts across otherwise isolated sessions.</summary>
    public bool EnableCrossSessionMemory { get; set; } = false;
    /// <summary>
    /// Opt-in lazy loading for eligible workspace context through get_additional_context.
    /// Disabled by default so existing prompt composition remains unchanged.
    /// </summary>
    public bool EnableAdditionalContextGetter { get; set; } = false;
    /// <summary>Consecutive output-cap truncations allowed before a turn gives up instead of ending silently.</summary>
    public int MaxOutputContinuations { get; set; } = 6;
    /// <summary>Agent mode: edit | plan | readonly | auto.</summary>
    public string Mode { get; set; } = "edit";
    /// <summary>Prompt key of the main system prompt (relative to prompts/, no extension).</summary>
    public string SystemPrompt { get; set; } = "system/default";
    public int ThinkingBudgetTokens { get; set; } = 16_384;
    public ReasoningLevel ReasoningLevel { get; set; } = ReasoningLevel.High;
    /// <summary>Hard cap safeguard; effective tool output budget adapts to the model context window.</summary>
    public int MaxToolOutputChars { get; set; } = 60_000;
    public int BashTimeoutSeconds { get; set; } = 180;
    /// <summary>Wall-clock budget for one scheduled-task turn; exceeded runs are cancelled and recorded.</summary>
    public int ScheduledTurnTimeoutSeconds { get; set; } = 1_800;
    /// <summary>
    /// Global network access switch. When false, network tools (web_search, web_fetch) are stripped
    /// and the agent prompt enforces offline operation across all workspaces.
    /// </summary>
    public bool NetworkEnabled { get; set; } = true;
    /// <summary>Allows creating or restoring managed Git worktrees for task isolation.</summary>
    public bool EnableWorktrees { get; set; } = true;
    /// <summary>Enables few-shot behavioral boundary calibration examples in the system prompt.</summary>
    public bool EnableCalibration { get; set; } = false;
    /// <summary>Prompt key of the behavioral calibration prompt (relative to prompts/, no extension).</summary>
    public string CalibrationPrompt { get; set; } = "system/calibration";
}

public sealed class McpConfig
{
    public Dictionary<string, McpServerConfig> Servers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class McpServerConfig
{
    /// <summary>stdio | sse | http | streamable-http (websocket reserved).</summary>
    public string Transport { get; set; } = "stdio";
    public string? Command { get; set; }
    public List<string>? Args { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public string? Url { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
    public Dictionary<string, string>? EnvHeaders { get; set; }
    public string? BearerTokenEnv { get; set; }
    public McpOAuthConfig? OAuth { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class McpOAuthConfig
{
    public string? AuthorizationEndpoint { get; set; }
    public string? TokenEndpoint { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecretEnv { get; set; }
    public string? Scope { get; set; }
}

/// <summary>Per-workspace overrides stored in ~/.seekclaw/workspaces/&lt;workspace-key&gt;/config.json.</summary>
public sealed class WorkspaceConfig
{
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public double? Temperature { get; set; }
    public string? Mode { get; set; }
    public string? SystemPrompt { get; set; }
    public string? Personality { get; set; }
    public bool? EnableCalibration { get; set; }
    public string? CalibrationPrompt { get; set; }
    public List<string>? DisabledSkills { get; set; }
    public List<string>? DisabledTools { get; set; }
    public McpConfig? Mcp { get; set; }
    public bool? AutoVerify { get; set; }
    /// <summary>Overrides the auto-detected build/check command used by the verify loop.</summary>
    public string? VerifyCommand { get; set; }
}

/// <summary>Small mutable runtime state persisted in ~/.seekclaw/state.json (round-robin cursors, last session…).</summary>
public sealed class RuntimeState
{
    public Dictionary<string, int> RoundRobinCursors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? LastSessionId { get; set; }
    public Dictionary<string, string> DisabledSkills { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
