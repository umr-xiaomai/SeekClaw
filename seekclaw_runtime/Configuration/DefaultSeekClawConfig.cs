using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Configuration;

/// <summary>
/// Builds the baseline global configuration used when ~/.seekclaw/config.json does not
/// exist yet. The config store serializes this object to JSON on first run, so there is
/// no shipped static template file. Provider and model data are intentionally left empty:
/// users must create their own provider/model entries before the daemon can route work.
/// </summary>
public static class DefaultSeekClawConfig
{
    public static SeekClawConfig Build() => new()
    {
        Providers = [],
        Routing = new RoutingConfig
        {
            FailoverEnabled = true,
            DeepSeekOptimizationEnabled = false,
            Fallback = [],
            LoadBalance = "priority",
            Retry = new RetryConfig
            {
                MaxAttempts = 3,
                BaseDelaySeconds = 1.0,
                MaxDelaySeconds = 20.0,
                CircuitBreakThreshold = 4,
                CircuitCooldownSeconds = 60.0,
            },
        },
        Agent = new AgentConfig
        {
            MaxSteps = 40,
            AutoExtendSteps = true,
            MaxTotalSteps = 300,
            AutoVerify = true,
            MaxRepairAttempts = 3,
            EnableContextCompaction = true,
            EnableCrossSessionMemory = false,
            EnableAdditionalContextGetter = false,
            MaxOutputContinuations = 6,
            SystemPrompt = "system/default",
            ThinkingBudgetTokens = 16_384,
            ReasoningLevel = ReasoningLevel.High,
            MaxToolOutputChars = 60_000,
            BashTimeoutSeconds = 180,
            ScheduledTurnTimeoutSeconds = 1_800,
            EnableCalibration = false,
            CalibrationPrompt = "system/calibration",
        },
        Mcp = new McpConfig(),
    };
}
