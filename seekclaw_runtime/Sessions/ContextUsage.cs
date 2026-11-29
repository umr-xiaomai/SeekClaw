using System.Text.Json.Serialization;

namespace SeekClaw.Runtime.Sessions;

/// <summary>Window occupancy of one main-model request, including its response when reported.</summary>
public sealed record ContextUsage(string ModelRef, int ContextWindow, long UsedTokens, bool Estimated,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ToolContextUsage? ToolContext = null)
{
    /// <summary>Session binding or effective primary route captured when this snapshot was created.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BoundModelRef { get; init; }
}

/// <summary>Sent tool definitions, prior calls in the projection, and estimated tokens for definitions, calls and results.</summary>
public sealed record ToolContextUsage(int ToolCount, int CallCount, long Tokens);
