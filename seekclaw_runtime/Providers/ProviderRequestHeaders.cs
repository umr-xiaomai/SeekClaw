using System.Security.Cryptography;
using System.Text;
using SeekClaw.Runtime.Configuration;

namespace SeekClaw.Runtime.Providers;

internal static class ProviderRequestHeaders
{
    private const string SessionHeader = "x-opencode-session";
    private const string SessionPlaceholder = "$SESSION_ID";
    private static readonly string UserAgent = $"SeekClaw/{typeof(ProviderRequestHeaders).Assembly.GetName().Version}";
    private static readonly byte[] ProcessKey = RandomNumberGenerator.GetBytes(32);
    private static readonly HashSet<string> ForbiddenNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade", "HTTP2-Settings",
    };

    internal static void Apply(HttpRequestMessage message, ProviderConfig provider, string? sessionId = null,
        string? purpose = null, bool includeSession = true)
    {
        var managed = OpenCodeRouting.IsActive(provider);
        var hasConversation = !string.IsNullOrWhiteSpace(sessionId);
        string? opaqueId = null;
        if (provider.Headers is { Count: > 0 } customHeaders)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rawName, rawValue) in customHeaders)
            {
                var (name, value) = Normalize(rawName, rawValue);
                if (!names.Add(name)) throw new LlmException($"Provider header '{name}' is duplicated", retryable: false);
                if (managed && (name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
                    || name.Equals(SessionHeader, StringComparison.OrdinalIgnoreCase))) continue;
                if (message.Headers.NonValidated.Contains(name) || message.Content?.Headers.NonValidated.Contains(name) == true)
                    continue;

                var expanded = value;
                if (value.Contains(SessionPlaceholder, StringComparison.Ordinal))
                {
                    if (!includeSession && !hasConversation) continue;
                    opaqueId ??= CreateSessionId(sessionId, purpose);
                    expanded = value.Replace(SessionPlaceholder, opaqueId, StringComparison.Ordinal);
                }
                if (!message.Headers.TryAddWithoutValidation(name, expanded))
                    message.Content?.Headers.TryAddWithoutValidation(name, expanded);
            }
        }

        if (!managed) return;
        message.Headers.Remove("User-Agent");
        message.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        message.Headers.Remove(SessionHeader);
        if (includeSession)
            message.Headers.TryAddWithoutValidation(SessionHeader, opaqueId ?? CreateSessionId(sessionId, purpose));
    }

    internal static (string Name, string Value) Normalize(string rawName, string? rawValue)
    {
        var name = rawName.Trim();
        if (name.Length == 0 || rawName.Any(char.IsControl) || !name.All(IsTokenCharacter))
            throw new LlmException("Provider header names must be nonempty HTTP tokens without control characters", retryable: false);
        if (ForbiddenNames.Contains(name))
            throw new LlmException($"Provider header '{name}' cannot be configured", retryable: false);
        if (rawValue is null || rawValue.Any(char.IsControl))
            throw new LlmException($"Provider header '{name}' must have a string value without control characters", retryable: false);
        return (name, rawValue.Trim());
    }

    private static bool IsTokenCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) || "!#$%&'*+-.^_`|~".Contains(character);

    private static string CreateSessionId(string? sessionId, string? purpose)
    {
        // Conversation identities survive process restarts. Sessionless requests share an identity
        // only within the current process and purpose (e.g. title generation or compaction).
        var hash = string.IsNullOrWhiteSpace(sessionId)
            ? HMACSHA256.HashData(ProcessKey, Encoding.UTF8.GetBytes(purpose ?? ""))
            : SHA256.HashData(Encoding.UTF8.GetBytes("SeekClaw/session/" + sessionId));
        return "ses_" + Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }
}
