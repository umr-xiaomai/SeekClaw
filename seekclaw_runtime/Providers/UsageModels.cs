using System.Text.Json.Serialization;
using SeekClaw.Runtime.Sessions;

namespace SeekClaw.Runtime.Providers;

/// <summary>One LLM invocation, appended to ~/.seekclaw/usage.jsonl.</summary>
public sealed class UsageEntry
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public long InputTokens { get; set; }
    public long TotalInputTokens { get; set; }
    public long CachedInputTokens { get; set; }
    public long CacheCreationInputTokens { get; set; }
    public long OutputTokens { get; set; }
    public decimal Cost { get; set; }
    public double ElapsedMs { get; set; }
    public double? TtftMs { get; set; }
    public double? FirstTextMs { get; set; }
    public double? FirstToolMs { get; set; }
    public double? OutputElapsedMs { get; set; }
    public bool Success { get; set; }

    // Event-only metadata. The existing global usage log continues storing aggregate source counters.
    [JsonIgnore]
    internal ContextUsage? ContextUsage { get; init; }
    [JsonIgnore]
    internal MainRequestUsage? RequestUsage { get; init; }
}

/// <summary>Metrics for one successful main-model request, correlated by the enclosing turn event.</summary>
public sealed record MainRequestUsage(int Step, long? TotalInputTokens, long? OutputTokens, long? CachedInputTokens,
    long? CacheCreationInputTokens, long? ReasoningTokens, double ElapsedMs)
{
    public double? TtftMs { get; init; }
    public double? OutputElapsedMs { get; init; }
}

/// <summary>Aggregated statistics for a provider/model pair.</summary>
public sealed class UsageAggregate
{
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public long Calls { get; set; }
    public long Failures { get; set; }
    public long InputTokens { get; set; }
    public long TotalInputTokens { get; set; }
    public long CachedInputTokens { get; set; }
    public long CacheCreationInputTokens { get; set; }
    public long OutputTokens { get; set; }
    public decimal Cost { get; set; }
    public double AvgLatencyMs { get; set; }

    public long TotalTokens => TotalInputTokens + OutputTokens;
    public double SuccessRate => Calls == 0 ? 1.0 : (double)(Calls - Failures) / Calls;
}
