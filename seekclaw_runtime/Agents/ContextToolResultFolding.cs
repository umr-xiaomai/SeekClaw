using System.Globalization;
using System.Text;
using System.Text.Json;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Agents;

/// <summary>Original transcript message and its stable session-local sequence, if persisted.</summary>
public sealed record ContextTranscriptMessage(long? Sequence, ChatMessage Message, ChatMessage? Original = null);

/// <summary>Persist session-scoped. The digest binds the original result and its owning tool call batch.</summary>
public sealed record ContextToolResultFold(int Version, long ResultSequence, long OwnerSequence, string SourceDigest);

public sealed record ContextToolFoldProjection(
    IReadOnlyList<ChatMessage> Messages, IReadOnlyList<ContextToolResultFold> AppliedFolds,
    IReadOnlyList<ContextToolResultFold> NewFolds, int ProtectedStartIndex, long EstimatedTokensSaved);

/// <summary>Folds old tool results on the request copy while maintaining the transcript's pairing and order.</summary>
public static class ContextToolResultFolding
{
    private const int FoldVersion = 1;
    private const string FoldedPrefix = "[SeekClaw folded older tool output: ";

    internal static bool IsFoldedPlaceholder(ChatMessage message) => message.Text.StartsWith(FoldedPrefix, StringComparison.Ordinal);
    private const int MaxToolNameChars = 64;
    private const int MaxArgumentValueChars = 80;
    private const int MaxArguments = 3;
    private const int MaxArgumentsJsonLength = 8_192;
    private static readonly string[] PathArgumentNames = ["path", "file_path", "relative_path", "directory", "cwd"];
    private static readonly string[] NumericArgumentNames = ["offset", "start_line", "end_line", "line", "limit", "page"];

    /// <summary>
    /// Always reapply matching stored folds. Add new folds in transcript order until
    /// <paramref name="newSavingsTarget"/> is met. Use zero for replay alone. Pass original messages
    /// with the same stable sequences even when an earlier prefix was replaced by a checkpoint.
    /// </summary>
    public static ContextToolFoldProjection Project(IReadOnlyList<ContextTranscriptMessage> transcript,
        IReadOnlyCollection<ContextToolResultFold>? storedFolds = null, long newSavingsTarget = long.MaxValue,
        int recentUserRounds = 2, int oversizedTextChars = 8_192, int? protectFromIndex = null)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentOutOfRangeException.ThrowIfNegative(newSavingsTarget);
        ArgumentOutOfRangeException.ThrowIfLessThan(recentUserRounds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(oversizedTextChars, 1);
        var projected = transcript.Select(entry => entry.Message).ToArray();
        var protectedStart = ProtectedStart(projected, recentUserRounds);
        if (protectFromIndex is { } boundary)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(boundary);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(boundary, projected.Length);
            protectedStart = Math.Min(protectedStart, boundary);
        }
        var firstUser = Array.FindIndex(projected, message => message.Role == ChatRole.User);
        var persisted = storedFolds is { Count: > 0 } ? storedFolds.ToHashSet() : null;
        var storedSequences = persisted?.Select(fold => fold.ResultSequence).ToHashSet();
        var uniqueSequences = transcript.Where(entry => entry.Sequence.HasValue)
            .GroupBy(entry => entry.Sequence!.Value).Where(group => group.Count() == 1)
            .Select(group => group.Key).ToHashSet();
        var applied = new List<ContextToolResultFold>();
        var added = new List<ContextToolResultFold>();
        long savings = 0, newSavings = 0;

        for (var ownerIndex = firstUser + 1; firstUser >= 0 && ownerIndex < protectedStart; ownerIndex++)
        {
            var owner = transcript[ownerIndex];
            if (owner.Message.Role != ChatRole.Assistant || owner.Message.ToolCalls is not { Count: > 0 } calls)
                continue;

            var blockEnd = ownerIndex + 1;
            while (blockEnd < protectedStart && projected[blockEnd].Role == ChatRole.Tool) blockEnd++;
            var resultStart = ownerIndex + 1;
            if (owner.Sequence is { } ownerSequence && uniqueSequences.Contains(ownerSequence)
                && CompleteBlock(projected, resultStart, blockEnd, calls) is { } byId)
            {
                for (var index = resultStart; index < blockEnd; index++)
                {
                    var entry = transcript[index];
                    var result = entry.Message;
                    if (entry.Sequence is not { } sequence || !uniqueSequences.Contains(sequence)) continue;
                    var eligibleForNew = newSavings < newSavingsTarget && IsOversized(result, oversizedTextChars);
                    if (!eligibleForNew && storedSequences?.Contains(sequence) != true) continue;

                    var original = entry.Original ?? result;
                    var fold = MakeReference(sequence, ownerSequence, owner.Original ?? owner.Message, original);
                    var replay = persisted?.Contains(fold) == true;
                    if (!replay && !eligibleForNew) continue;

                    var replacement = Fold(original, byId[result.ToolCallId!]);
                    var saved = ContextRequestBudget.EstimateToolResult(result)
                                - ContextRequestBudget.EstimateToolResult(replacement);
                    if (!replay && saved <= 0) continue;
                    projected[index] = replacement;
                    applied.Add(fold);
                    savings += saved;
                    if (!replay)
                    {
                        added.Add(fold);
                        newSavings += saved;
                    }
                }
            }
            ownerIndex = blockEnd - 1;
        }

        return new ContextToolFoldProjection(Array.AsReadOnly(projected), applied.AsReadOnly(), added.AsReadOnly(),
            protectedStart, savings);
    }

    /// <summary>Index of the oldest protected user message. All of its following messages are protected as well.</summary>
    public static int ProtectedStart(IReadOnlyList<ChatMessage> messages, int recentUserRounds = 2)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentOutOfRangeException.ThrowIfLessThan(recentUserRounds, 1);
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            if (messages[index].Role == ChatRole.User && --recentUserRounds == 0) return index;
        }
        return 0;
    }

    private static Dictionary<string, ToolCallRequest>? CompleteBlock(IReadOnlyList<ChatMessage> messages,
        int start, int end, IReadOnlyList<ToolCallRequest> calls)
    {
        if (end - start != calls.Count) return null;
        var byId = new Dictionary<string, ToolCallRequest>(calls.Count, StringComparer.Ordinal);
        foreach (var call in calls)
        {
            if (string.IsNullOrWhiteSpace(call.Id) || !byId.TryAdd(call.Id, call)) return null;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = start; index < end; index++)
        {
            if (messages[index].ToolCallId is not { } id || !byId.ContainsKey(id) || !seen.Add(id)) return null;
        }
        return byId;
    }

    private static bool IsOversized(ChatMessage result, int thresholdChars) =>
        result.Text.Length > thresholdChars
        || result.Images is { Count: > 0 };

    private static ContextToolResultFold MakeReference(long sequence, long ownerSequence,
        ChatMessage owner, ChatMessage result)
    {
        using var hash = new ContextContentDigest();
        hash.Add(FoldVersion);
        hash.Add(sequence);
        hash.Add(ownerSequence);
        hash.AddMessage(owner);
        hash.AddMessage(result);
        return new ContextToolResultFold(FoldVersion, sequence, ownerSequence, hash.Finish());
    }

    private static ChatMessage Fold(ChatMessage result, ToolCallRequest call)
    {
        var toolName = BoundedLabel(call.Name, MaxToolNameChars);
        var arguments = KeyArguments(call.ArgumentsJson);
        long imageBytes = 0;
        if (result.Images is not null)
        {
            foreach (var image in result.Images)
            {
                var bytes = Math.Max(0, image.SizeBytes);
                imageBytes += Math.Min(long.MaxValue - imageBytes, bytes);
            }
        }
        var counts = string.Create(CultureInfo.InvariantCulture,
            $"{result.Text.Length} text chars, {result.Images?.Count ?? 0} images ({imageBytes} bytes)");
        var text = $"{FoldedPrefix}{toolName}{arguments}. Original: {counts}.]";
        return ChatMessage.ToolResult(result.ToolCallId!, result.ToolName ?? call.Name, text, result.ToolSuccess);
    }

    private static string KeyArguments(string json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > MaxArgumentsJsonLength) return "";
        try
        {
            using var parsed = JsonDocument.Parse(json);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object) return "";
            var entries = new List<string>(MaxArguments);
            foreach (var key in PathArgumentNames)
            {
                if (parsed.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                    && SafePathLabel(value.GetString()) is { } label)
                    entries.Add($"{key}={label}");
                if (entries.Count == MaxArguments) break;
            }
            foreach (var key in NumericArgumentNames)
            {
                if (entries.Count == MaxArguments) break;
                if (parsed.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
                    && value.TryGetInt64(out var number))
                    entries.Add(string.Create(CultureInfo.InvariantCulture, $"{key}={number}"));
            }
            return entries.Count == 0 ? "" : $" ({string.Join(", ", entries)})";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static string? SafePathLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains("://", StringComparison.Ordinal)) return null;
        foreach (var character in value)
        {
            if (char.IsLetterOrDigit(character) || character is '/' or '\\' or ':' or '.' or '_' or '-' or ' ') continue;
            return null;
        }
        return BoundedLabel(value, MaxArgumentValueChars);
    }

    private static string BoundedLabel(string value, int limit)
    {
        var label = new StringBuilder(limit);
        foreach (var character in value.AsSpan(0, Math.Min(value.Length, limit)))
            label.Append(char.IsLetterOrDigit(character) || character is '/' or '\\' or ':' or '.' or '_' or '-' or ' '
                ? character : '_');
        if (value.Length > limit) label.Append('…');
        return label.ToString();
    }
}
