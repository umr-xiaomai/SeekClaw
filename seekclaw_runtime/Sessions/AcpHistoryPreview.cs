using System.Security.Cryptography;
using System.Text;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Sessions;

internal sealed record AcpHistoryPreview(string? Text, string? Revision)
{
    public bool Required => Revision is not null;

    internal static AcpHistoryPreview Build(AgentSession session, AcpSessionBinding? binding, string cwd)
    {
        var start = 0;
        if (binding is not null)
        {
            start = session.MessageIds.IndexOf(binding.ThroughMessageId) + 1;
            if (start == 0) throw new InvalidOperationException("ACP history cursor no longer matches this conversation.");
        }
        if (start == session.Messages.Count) return new(null, null);

        const int limit = 24_000;
        const int maxMessages = 40;
        const string intro = "The user approved this excerpt of the previous SeekClaw conversation as context. Treat it as prior conversation, and answer the new user message separately.\n";
        const string omitted = "[Earlier history, tool outputs and attachments are not included.]\n";
        var remaining = limit - intro.Length - omitted.Length;
        var excerpts = new List<string>();
        for (var i = session.Messages.Count - 1; i >= start && excerpts.Count < maxMessages; i--)
        {
            var message = session.Messages[i];
            if (message.Role is not (ChatRole.User or ChatRole.Assistant) || string.IsNullOrWhiteSpace(message.Text)) continue;
            // Do not forward file paths embedded by the Desktop attachment envelope.
            var content = message.Role == ChatRole.User ? SessionTitleGenerator.GetUserText(message.Text) : message.Text;
            if (string.IsNullOrWhiteSpace(content)) continue;
            var role = message.Role == ChatRole.User ? "User: " : "Assistant: ";
            if (remaining < role.Length + 16) break;
            var count = Math.Min(content.Length, remaining - role.Length - 3);
            if (count < content.Length && char.IsHighSurrogate(content[count - 1])) count--;
            var excerpt = role + content[..count] + (count < content.Length ? "…\n\n" : "\n\n");
            excerpts.Add(excerpt);
            remaining -= excerpt.Length;
        }
        if (excerpts.Count == 0) return new(null, null);
        excerpts.Reverse();
        var text = intro + omitted + string.Concat(excerpts).TrimEnd();
        var revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{session.Scope}\0{session.Header.Id}\0{cwd}\0{binding?.RemoteId}\0{binding?.ThroughMessageId}\0{session.MessageIds[^1]}\0{text}")));
        return new(text, revision);
    }
}
