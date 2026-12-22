using System.Globalization;
using System.Text;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Sessions;

internal interface ISessionHistoryReader
{
    SessionHistoryPage ReadHistory(string sessionId, SessionHistoryCursor? cursor, int byteBudget, CancellationToken ct);
}

internal enum SessionHistoryStatus { Found, NotFound, Ambiguous, InvalidCursor }
internal sealed record SessionHistoryEntry(string Role, string Text, bool Continued);
internal sealed record SessionHistoryPage(SessionHistoryStatus Status, IReadOnlyList<SessionHistoryEntry> Messages,
    SessionHistoryCursor? NextCursor = null);

internal readonly record struct SessionHistoryCursor(long MessageId, int ByteOffset)
{
    public override string ToString() => FormattableString.Invariant($"{MessageId}:{ByteOffset}");

    public static bool TryParse(string text, out SessionHistoryCursor cursor)
    {
        cursor = default;
        var parts = text.AsSpan();
        var separator = parts.IndexOf(':');
        if (separator < 1
            || !long.TryParse(parts[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id < 1
            || !int.TryParse(parts[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
            return false;
        cursor = new(id, offset);
        return true;
    }
}

internal static class SessionHistory
{
    public const int PageEntries = 24;
    // Older transcripts stored these runtime messages with a user role.
    public const string ScheduledRunPrefix = ">>> [Scheduled run:";

    internal static IReadOnlyList<string> InternalUserPrefixes { get; } =
    [
        ScheduledRunPrefix,
        ">>> [System Directive:",
        ">>> [output truncated]",
        ">>> [Delegated context]",
        ">>> [Context compaction]",
        "The automatic verification step",
        "System: [Memory Recall]",
        "System: [Error]",
    ];

    public static bool IsValidId(string? id) => id is { Length: > 0 and <= 128 }
        && id.Any(char.IsAsciiLetterOrDigit) && id.All(ch => IsIdCharacter(ch) || ch == '.');

    /// <summary>True for the private prompt a scheduled run sends; hidden from user-visible turns.</summary>
    public static bool IsScheduledRun(string? text) =>
        text is not null && text.TrimStart().StartsWith(ScheduledRunPrefix, StringComparison.Ordinal);

    public static bool IsDirective(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        foreach (var prefix in InternalUserPrefixes)
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }

    // Accept bare or Markdown-quoted IDs, but not a substring of a longer ID.
    public static bool MentionsId(string text, string id)
    {
        var from = 0;
        while (from < text.Length)
        {
            var start = text.IndexOf(id, from, StringComparison.Ordinal);
            if (start < 0) return false;
            var end = start + id.Length;
            if (!IsAdjacentIdCharacter(text, start - 1, -1) && !IsAdjacentIdCharacter(text, end, 1))
                return true;
            from = start + 1;
        }
        return false;
    }

    private static bool IsIdCharacter(char ch) => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_';

    private static bool IsAdjacentIdCharacter(string text, int index, int direction)
    {
        if ((uint)index >= text.Length) return false;
        if (IsIdCharacter(text[index])) return true;
        if (text[index] != '.') return false;
        do { index += direction; } while ((uint)index < text.Length && text[index] == '.');
        return (uint)index < text.Length && IsIdCharacter(text[index]);
    }

    public static Func<string, bool> CreateAccess(AgentSession source)
    {
        var userInputs = source.Messages
            .Where(message => message.Role == ChatRole.User && message.StartsTurn && !IsDirective(message.Text))
            .Select(message => message.Text).ToArray();
        return id => userInputs.Any(text => MentionsId(text, id));
    }

    internal sealed record Row(long Id, string Role, byte[] Slice, int ByteLength);

    public static SessionHistoryPage BuildPage(IEnumerable<Row> rows, SessionHistoryCursor? cursor, int byteBudget)
    {
        var messages = new List<SessionHistoryEntry>();
        var validateCursor = cursor.HasValue;
        foreach (var row in rows)
        {
            var offset = cursor is { } start && row.Id == start.MessageId ? start.ByteOffset : 0;
            if (validateCursor)
            {
                if (row.Id != cursor!.Value.MessageId || offset >= row.ByteLength || row.Slice.Length == 0
                    || IsContinuationByte(row.Slice[0]))
                    return new(SessionHistoryStatus.InvalidCursor, []);
                validateCursor = false;
            }

            if (messages.Count >= PageEntries || byteBudget < 4)
                return new(SessionHistoryStatus.Found, messages, new(row.Id, offset));

            var length = Math.Min(byteBudget, row.ByteLength - offset);
            // A sliced row includes one look-ahead byte. Back up to the start of
            // the character when the requested limit falls inside a UTF-8 rune.
            if (length < row.Slice.Length)
                while (length > 0 && IsContinuationByte(row.Slice[length])) length--;
            messages.Add(new(row.Role, Encoding.UTF8.GetString(row.Slice, 0, length), offset > 0));
            byteBudget -= length;
            if (offset + length < row.ByteLength)
                return new(SessionHistoryStatus.Found, messages, new(row.Id, offset + length));
        }
        return validateCursor ? new(SessionHistoryStatus.InvalidCursor, []) : new(SessionHistoryStatus.Found, messages);
    }

    private static bool IsContinuationByte(byte value) => (value & 0xc0) == 0x80;
}
