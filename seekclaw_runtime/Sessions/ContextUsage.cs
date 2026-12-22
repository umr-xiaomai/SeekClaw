using System.Text.Json.Serialization;

namespace SeekClaw.Runtime.Sessions;

/// <summary>Window occupancy of one main-model request, including its response when reported.</summary>
public sealed record ContextUsage(string ModelRef, int ContextWindow, long UsedTokens, bool Estimated,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ToolContextUsage? ToolContext = null)
{
    /// <summary>Session binding or effective primary route captured when this snapshot was created.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BoundModelRef { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ContextHistoryUsage? History { get; init; }
    /// <summary>Input tokens available before automatic compaction includes the output reserve and safety margin.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SafeInputBudget { get; init; }
    /// <summary>Output tokens reserved inside the raw context window for the model reply.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OutputReserve { get; init; }
}

/// <summary>History included in the most recent successful main-model request.</summary>
public sealed record ContextHistoryUsage(int OriginalMessages, int Summaries, int ToolResults, int Images,
    int OmittedImages, IReadOnlyList<ContextImageOmission> ImageOmissions)
{
    public bool Equals(ContextHistoryUsage? other) => other is not null
        && OriginalMessages == other.OriginalMessages && Summaries == other.Summaries
        && ToolResults == other.ToolResults && Images == other.Images && OmittedImages == other.OmittedImages
        && ImageOmissions.SequenceEqual(other.ImageOmissions);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(OriginalMessages);
        hash.Add(Summaries);
        hash.Add(ToolResults);
        hash.Add(Images);
        hash.Add(OmittedImages);
        foreach (var omission in ImageOmissions) hash.Add(omission);
        return hash.ToHashCode();
    }
}

public sealed record ContextImageOmission(string Reason, int Count);

/// <summary>Sent tool definitions, prior calls in the projection, and estimated tokens for definitions, calls and results.</summary>
public sealed record ToolContextUsage(int ToolCount, int CallCount, long Tokens);
