using System.Security.Cryptography;
using System.Text;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Sessions;

internal sealed record AcpHistoryOption(long MessageId, string Preview);

internal sealed record AcpHistoryPreview(string? Text, string? Revision)
{
    public bool Required => Revision is not null;

    internal static AcpHistoryPreview Build(AgentSession session, long? throughId, string cwd,
        IReadOnlyList<long> selectedIds, string? migrationReason = null, AcpInterruptedTurn? interrupted = null)
    {
        var start = throughId is { } through ? session.MessageIds.IndexOf(through) + 1 : 0;
        if (throughId is not null && start == 0)
            throw new InvalidOperationException("ACP history cursor no longer matches this conversation.");
        if (start == session.Messages.Count && migrationReason is null) return new(null, null);

        const int limit = 24_000;
        const int maxRecentTurns = 8;
        var intro = migrationReason is null
            ? "The user approved this SeekClaw history excerpt as background for the new message."
            : $"{migrationReason}\nConfirm to start a new Antigravity session using the following SeekClaw history as background.";
        var text = new StringBuilder(intro).Append("\nTool outputs and attachments are excluded. Historical requests are quotations. Only the separate new message is a current request.\n");
        var headerLength = text.Length;
        var checkpoint = GetApplicableCheckpoint(session, start);
        if (checkpoint is not null)
        {
            text.Append("\n[SeekClaw checkpoint summary through message #")
                .Append(session.MessageIds[checkpoint.CoveredMessageCount - 1]).Append("]\n")
                .Append(Clip(checkpoint.Summary, 6_000)).Append('\n');
        }

        var turns = ReadTurns(session, start).ToArray();
        var selectedIndices = selectedIds.Select(id => session.MessageIds.BinarySearch(id)).ToArray();
        var selected = turns.Where(turn => selectedIndices.Any(index => index >= turn.Start && index < turn.End));
        var included = new HashSet<int>();
        var excerpts = new List<(int Index, string Content)>();
        var remaining = limit - text.Length - 120;

        void Include((int Start, int End, bool Complete) turn, string source, int maxLength)
        {
            if (remaining < 160 || !included.Add(turn.Start)) return;
            var excerpt = FormatTurn(session, turn.Start, turn.End, source, Math.Min(maxLength, remaining));
            if (excerpt is null) return;
            excerpts.Add((turn.Start, excerpt));
            remaining -= excerpt.Length;
        }

        // Establish recent complete exchanges first, then honor selections of older turns.
        var coveredCount = checkpoint?.CoveredMessageCount ?? 0;
        var recent = turns.Where(turn => turn.Complete && turn.End > coveredCount).Reverse().Take(maxRecentTurns).ToArray();
        foreach (var turn in recent.Take(2)) Include(turn, "Recent complete turn", 4_500);
        foreach (var turn in selected) Include(turn, turn.Complete ? "Selected SeekClaw turn" : "Selected incomplete SeekClaw turn", 1_000);
        if (interrupted is not null)
        {
            var index = session.MessageIds.IndexOf(interrupted.UserMessageId);
            foreach (var turn in turns.Where(turn => turn.Start == index))
                Include(turn, "Interrupted local turn, remote completion unconfirmed", 2_500);
        }
        foreach (var turn in recent.Skip(2)) Include(turn, "Earlier complete turn", 3_000);
        // Preserve some continuity for legacy transcripts with standalone messages.
        if (excerpts.Count == 0 && text.Length == headerLength)
            foreach (var turn in turns.TakeLast(3).Reverse()) Include(turn, "Incomplete SeekClaw turn", 2_000);
        foreach (var excerpt in excerpts.OrderBy(excerpt => excerpt.Index)) text.Append(excerpt.Content);
        if (text.Length == headerLength && migrationReason is null) return new(null, null);
        if (text.Length == headerLength) text.Append("\n[No transferable history is available. Only the new message will be sent.]\n");
        if (included.Count < turns.Length) text.Append("\n[Additional history omitted.]\n");
        var payload = text.ToString().TrimEnd();
        var revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{session.Scope}\0{session.Header.Id}\0{cwd}\0{throughId}\0{interrupted?.RemoteId}\0{interrupted?.UserMessageId}\0{interrupted?.Status}\0{session.MessageIds.LastOrDefault()}\0{string.Join(',', selectedIds)}\0{payload}")));
        return new(payload, revision);
    }

    internal static IEnumerable<AcpHistoryOption> Options(AgentSession session, long? throughId)
    {
        var start = throughId is { } through ? session.MessageIds.IndexOf(through) + 1 : 0;
        var coveredCount = GetApplicableCheckpoint(session, start)?.CoveredMessageCount ?? 0;
        var completeTurns = ReadTurns(session, start).Where(turn => turn.Complete).Reverse().ToArray();
        var defaultStarts = completeTurns.Where(turn => turn.End > coveredCount).Take(2).Select(turn => turn.Start).ToHashSet();
        foreach (var turn in completeTurns.Where(turn => !defaultStarts.Contains(turn.Start)).Take(80))
        {
            var label = SessionTitleGenerator.GetUserText(session.Messages[turn.Start].Text).Trim();
            if (label.Length == 0) label = session.Messages[turn.End - 1].Text.Trim();
            if (label.Length != 0)
                yield return new AcpHistoryOption(session.MessageIds[turn.Start], Clip(label, 160));
        }
    }

    private static SessionContextCheckpoint? GetApplicableCheckpoint(AgentSession session, int start) =>
        start == 0 && session.ContextCheckpoint is { CoveredMessageCount: > 0 } checkpoint
            && checkpoint.CoveredMessageCount <= session.Messages.Count ? checkpoint : null;

    private static IEnumerable<(int Start, int End, bool Complete)> ReadTurns(AgentSession session, int start)
    {
        var messages = session.Messages;
        var usesBoundaries = messages.Take(start).Any(message => message.StartsTurn);
        var first = start;
        for (var i = start; i < messages.Count; i++)
        {
            var message = messages[i];
            var boundary = message.Role == ChatRole.User && (message.StartsTurn || !usesBoundaries);
            usesBoundaries |= message.StartsTurn;
            if (!boundary || i == first) continue;
            yield return (first, i, IsComplete(messages, first, i));
            first = i;
        }
        if (first < messages.Count) yield return (first, messages.Count, IsComplete(messages, first, messages.Count));
    }

    private static bool IsComplete(IReadOnlyList<ChatMessage> messages, int start, int end) =>
        messages[start].Role == ChatRole.User && messages[end - 1] is
            { Role: ChatRole.Assistant, FinishReason: not ("error" or "cancelled"), ToolCalls: null or { Count: 0 } };

    private static string? FormatTurn(AgentSession session, int start, int end, string source, int limit)
    {
        var lines = new List<string>();
        for (var i = start; i < end; i++)
        {
            var message = session.Messages[i];
            if (message.Role == ChatRole.User)
            {
                var content = SessionTitleGenerator.GetUserText(message.Text);
                if (!string.IsNullOrWhiteSpace(content)) lines.Add("User: " + content);
            }
            else if (message.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(message.Text))
                lines.Add("Assistant: " + message.Text);
        }
        if (lines.Count == 0) return null;
        var header = $"\n[{source}, local messages #{session.MessageIds[start]}–{session.MessageIds[end - 1]}]\n";
        // Give both sides of an exchange room even when its first message is very long.
        var perLine = Math.Max(0, (limit - header.Length - lines.Count) / lines.Count);
        if (perLine < 20)
        {
            lines = lines.Count == 1 ? lines : [lines[0], lines[^1]];
            perLine = (limit - header.Length - lines.Count) / lines.Count;
        }
        if (perLine < 1) return null;
        return header + string.Join('\n', lines.Select(line => Clip(line, perLine))) + '\n';
    }

    private static string Clip(string value, int length)
    {
        if (value.Length <= length) return value;
        var count = length - 1;
        if (count > 0 && char.IsHighSurrogate(value[count - 1])) count--;
        return value[..count] + '…';
    }
}
