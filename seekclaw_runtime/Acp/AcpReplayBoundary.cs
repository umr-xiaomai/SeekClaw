using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SeekClaw.Runtime.Acp;

/// <summary>Compares complete text replay across different chunk splits. A missing or non-text
/// transcript cannot establish an interrupted turn's boundary.</summary>
internal sealed class AcpReplayBoundary
{
    internal const string Empty = "acp-text-v1";
    private const int MaxRunLength = 1_000_000;
    private readonly StringBuilder _run = new();
    private string? _digest = Empty;
    private string? _role;

    internal void Observe(JsonElement parameters)
    {
        var update = AcpClient.Get(parameters, "update");
        var role = AcpClient.String(update, "sessionUpdate") switch
        {
            "user_message_chunk" => "user",
            "agent_message_chunk" => "assistant",
            _ => null,
        };
        if (role is null || _digest is null) return;
        var content = AcpClient.Get(update, "content");
        if (AcpClient.String(content, "type") != "text" || AcpClient.String(content, "text") is not { } text)
        {
            _digest = null;
            return;
        }
        if (text.Length == 0) return;
        if (_role != role)
        {
            _digest = Finish();
            _run.Clear();
            _role = role;
        }
        if (_run.Length > MaxRunLength - text.Length) _digest = null;
        else _run.Append(text);
    }

    internal string? Finish() => _role is null ? _digest : Add(_digest, _role, _run.ToString());

    internal static string? Add(string? prefix, string role, string text) =>
        prefix is null || text.Length is 0 or > MaxRunLength ? null :
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{prefix}\0{role}\0{text}")));
}
