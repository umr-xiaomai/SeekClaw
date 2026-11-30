using System.Text.Json.Serialization;

namespace SeekClaw.Runtime.Acp;

internal sealed record AcpQuotaSnapshot(
    [property: JsonPropertyName("groups")] IReadOnlyList<AcpQuotaGroup> Groups,
    [property: JsonPropertyName("detail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null);

internal sealed record AcpQuotaGroup(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("models")] IReadOnlyList<string> Models,
    [property: JsonPropertyName("limits")] IReadOnlyList<AcpQuotaLimit> Limits);

internal sealed record AcpQuotaLimit(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("remainingPercent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? RemainingPercent,
    [property: JsonPropertyName("resetsAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ResetsAt,
    [property: JsonPropertyName("disabled"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Disabled);
