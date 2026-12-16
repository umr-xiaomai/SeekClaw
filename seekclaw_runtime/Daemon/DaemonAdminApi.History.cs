using System.Text.Json.Nodes;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;

namespace SeekClaw.Runtime.Daemon;

internal sealed partial class DaemonAdminApi
{
    private const int ToolHistoryInlineChars = 8192;

    private string GetSessionHistory(JsonObject parameters, JsonNode history)
    {
        if (history is not JsonObject options)
            throw new DaemonRequestException("params.history must be an object");
        var before = HistoryString(options, "before");
        var after = HistoryString(options, "after");
        var version = HistoryString(options, "version");
        var includeTimeline = options["includeTimeline"] is JsonValue flag && flag.TryGetValue<bool>(out var enabled) && enabled;
        if (before is not null && after is not null)
            throw new DaemonRequestException("Specify one history cursor at a time");
        var limit = HistoryIndex(options, "limit", 64);
        if (limit is < 1 or > 128)
            throw new DaemonRequestException("params.history.limit must be between 1 and 128");

        if (runtime.Sessions is not SessionStore store)
        {
            var legacy = (JsonObject)parameters.DeepClone();
            legacy.Remove("history");
            return GetSession(legacy);
        }

        var workspace = SessionWorkspace(parameters);
        var id = RequiredString(parameters, "id");
        DesktopHistoryPage page;
        try
        {
            page = store.ReadDesktopHistory(workspace, id, limit, before, after, version, includeTimeline)
                ?? throw new DaemonRequestException($"Session not found: {id}");
        }
        catch (ArgumentException ex)
        {
            throw new DaemonRequestException(ex.Message);
        }

        var messages = new JsonArray();
        foreach (var row in page.Messages)
            messages.Add((JsonNode)SerializeSessionMessage(row.Message, page.Session.Header.CreatedAt,
                page.Tokens.Write("message", row.Id), row.Index));
        var response = SessionResponse(workspace, page.Session, messages, page.ModelRef);
        var metadata = new JsonObject
        {
            ["version"] = page.Tokens.Write("version", page.Tail),
            ["before"] = page.Before is { } beforeAnchor ? page.Tokens.Write("before", beforeAnchor.Row, beforeAnchor.Index) : null,
            ["after"] = page.Tokens.Write("after", page.After.Row, page.After.Index),
            ["moreAfter"] = page.HasMoreAfter,
            ["reset"] = page.Reset,
        };
        if (page.EarlierTurns is { } earlier)
        {
            var previews = new JsonArray();
            foreach (var prompt in earlier)
            {
                var preview = new JsonObject
                {
                    ["historyMessageId"] = page.Tokens.Write("message", prompt.Id),
                    ["text"] = prompt.Text,
                    ["timestamp"] = prompt.Timestamp.ToUnixTimeMilliseconds(),
                };
                if (prompt.HasImages) preview["hasImages"] = true;
                if (prompt.HasFiles) preview["hasFiles"] = true;
                previews.Add((JsonNode)preview);
            }
            metadata["earlierTurns"] = previews;
        }
        response["history"] = metadata;
        return response.ToJsonString();
    }

    public string GetSessionHistoryDetail(JsonObject parameters)
    {
        var workspace = SessionWorkspace(parameters);
        var id = RequiredString(parameters, "id");
        var reference = RequiredString(parameters, "messageId");
        var kind = RequiredString(parameters, "kind");
        ChatMessage? message;
        try
        {
            message = (runtime.Sessions as SessionStore)?.ReadDesktopHistoryDetail(workspace, id, reference);
        }
        catch (ArgumentException ex)
        {
            throw new DaemonRequestException(ex.Message);
        }
        if (message is null)
            throw new DaemonRequestException("History message no longer exists in this session");

        var index = HistoryIndex(parameters, "index", -1);
        var payload = kind switch
        {
            "image" when message.Images is { } images && (uint)index < (uint)images.Count =>
                new JsonObject { ["data"] = images[index].Data },
            "toolInput" when message.ToolCalls is { } calls && (uint)index < (uint)calls.Count =>
                new JsonObject { ["input"] = calls[index].ArgumentsJson },
            "toolResult" when message.Role == ChatRole.Tool =>
                new JsonObject
                {
                    ["output"] = message.Text,
                    ["content"] = message.ToolContent?.DeepClone(),
                    ["structuredContent"] = message.ToolStructuredContent?.DeepClone(),
                    ["metadata"] = message.ToolMetadata?.DeepClone(),
                },
            "diff" when message.Role == ChatRole.Tool && message.ToolDiff is { } diff =>
                new JsonObject { ["diff"] = diff },
            _ => throw new DaemonRequestException("History detail does not exist in this message"),
        };
        return payload.ToJsonString();
    }

    private static string? HistoryString(JsonObject parameters, string key)
    {
        if (parameters[key] is null) return null;
        if (parameters[key] is JsonValue value && value.TryGetValue<string>(out var text)
            && text.Length is > 0 and <= 95)
            return text;
        throw new DaemonRequestException($"Invalid history {key}");
    }

    private static int HistoryIndex(JsonObject parameters, string key, int fallback)
    {
        if (parameters[key] is null) return fallback;
        if (parameters[key] is JsonValue value && value.TryGetValue<int>(out var number)) return number;
        throw new DaemonRequestException($"Invalid history {key}");
    }

    private static bool HasDeferredToolResult(ChatMessage message) =>
        (long)message.Text.Length + (message.ToolContent?.ToJsonString().Length ?? 0)
        + (message.ToolStructuredContent?.ToJsonString().Length ?? 0)
        + (message.ToolMetadata?.ToJsonString().Length ?? 0) > ToolHistoryInlineChars;

    private static (int Added, int Removed) ToolHistoryDiffStats(string diff)
    {
        var added = 0;
        var removed = 0;
        var lines = diff.AsSpan();
        foreach (var range in lines.Split('\n'))
        {
            var line = lines[range];
            if (line.StartsWith("+") && !line.StartsWith("+++")) added++;
            else if (line.StartsWith("-") && !line.StartsWith("---")) removed++;
        }
        return (added, removed);
    }
}
