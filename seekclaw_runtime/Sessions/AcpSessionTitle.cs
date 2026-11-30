using System.Buffers;
using System.Globalization;
using System.Text;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Sessions;

internal static class AcpSessionTitle
{
    internal static string? FromFirstTurn(IReadOnlyList<ChatMessage> messages)
    {
        ChatMessage? firstInput = null;
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.User)
            {
                // Old transcripts lack turn markers, so the next user message is the boundary.
                // In a marked turn, unmarked user messages can be internal directives.
                if (firstInput is not null)
                {
                    if (message.StartsTurn || !firstInput.StartsTurn) break;
                    continue;
                }

                firstInput = message;
                if (Prefix(SessionTitleGenerator.GetUserText(message.Text)) is { } inputTitle) return inputTitle;
            }
            else if (firstInput is not null && message.Role == ChatRole.Assistant && message.ErrorMessage is null
                && message.FinishReason is not ("error" or "cancelled") && Prefix(message.Text) is { } replyTitle)
            {
                return replyTitle;
            }
        }
        return null;
    }

    private static string? Prefix(string text)
    {
        const int limit = 42;
        var title = new StringBuilder();
        var count = 0;
        var spacePending = false;
        var remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            var length = StringInfo.GetNextTextElementLength(remaining);
            var element = remaining[..length];
            remaining = remaining[length..];

            // Inspect only the leading scalar. Preserve combining marks and joiners in a visible cluster.
            if (Rune.DecodeFromUtf16(element, out var first, out _) != OperationStatus.Done) continue;
            if (Rune.IsWhiteSpace(first))
            {
                spacePending = count > 0;
                continue;
            }
            if (Rune.GetUnicodeCategory(first) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                continue;

            var nextCount = count + (spacePending ? 2 : 1);
            if (nextCount > limit) return title.Append('…').ToString();
            if (spacePending) title.Append(' ');
            title.Append(element);
            count = nextCount;
            spacePending = false;
        }
        return count == 0 ? null : title.ToString();
    }
}
