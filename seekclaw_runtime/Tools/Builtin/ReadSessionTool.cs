using System.Text.Json.Nodes;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Sessions;

namespace SeekClaw.Runtime.Tools.Builtin;

internal sealed class ReadSessionTool(IPromptProvider prompts, ISessionHistoryReader histories,
    ISessionHistoryReader? centralHistory = null) : BuiltinTool(prompts)
{
    internal const string ToolName = "read_session";
    public override string Name => ToolName;
    public override bool RequiresWorkspace => false;
    public override string StatusLabel => "Reading conversation";
    protected override string DefaultDescription => "Read the user and assistant text of another saved conversation by its exact SeekClaw session ID supplied by the user. Use next_cursor to continue.";
    public override JsonObject ParameterSchema { get; } = ToolSchema.Object(
        ("session_id", ToolSchema.String("Exact session ID supplied by the user, such as an ID copied from the conversation sidebar."), true),
        ("cursor", ToolSchema.String("Optional next_cursor returned for this session. Omit for the first page."), false));

    public override Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Execute(arguments, context, ct));
    }

    private ToolResult Execute(JsonObject arguments, ToolContext context, CancellationToken ct)
    {
        if (arguments["session_id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var id)
            || !SessionHistory.IsValidId(id))
            return ToolResult.Fail("Invalid session ID. Pass the complete ID copied from the SeekClaw conversation sidebar.");
        if (context.CanReadSession?.Invoke(id!) != true)
            return ToolResult.Fail("This session ID was not supplied in a user message. Ask the user for the exact ID.");

        SessionHistoryCursor? cursor = null;
        if (arguments["cursor"] is { } value)
        {
            if (value is not JsonValue cursorValue || !cursorValue.TryGetValue<string>(out var text)
                || text is null || !SessionHistoryCursor.TryParse(text, out var parsed))
                return ToolResult.Fail("Invalid cursor. Use next_cursor from the preceding page or omit it to start over.");
            cursor = parsed;
        }

        // JSON can expand a byte to six characters. Leave room for the envelope
        // and bound the row count for models with a small tool output budget.
        var budget = Math.Min(context.MaxOutputChars, 16_000);
        var textBudget = (budget - 1_600) / 6;
        if (textBudget < 4) return ToolResult.Fail("The model's output budget is too small to read this conversation.");
        var page = histories.ReadHistory(id!, cursor, textBudget, ct);
        if (page.Status == SessionHistoryStatus.NotFound && centralHistory is not null)
            page = centralHistory.ReadHistory(id!, cursor, textBudget, ct);

        if (page.Status != SessionHistoryStatus.Found)
            return ToolResult.Fail(page.Status switch
            {
                SessionHistoryStatus.NotFound => "No saved conversation matches this exact ID. It may have been deleted.",
                SessionHistoryStatus.Ambiguous => "This ID matches more than one saved conversation. The conversation cannot be selected by ID alone.",
                _ => "The cursor no longer matches this conversation. Start again without a cursor.",
            });

        var entries = new JsonArray();
        foreach (var message in page.Messages)
        {
            entries.Add((JsonNode)new JsonObject
            {
                ["role"] = message.Role,
                ["text"] = message.Text,
                ["continued"] = message.Continued,
            });
        }
        var output = new JsonObject
        {
            ["session_id"] = id,
            ["messages"] = entries,
            ["next_cursor"] = page.NextCursor?.ToString(),
        };
        return ToolResult.Ok(output.ToJsonString(), page.Messages.Count == 0
            ? "No user or assistant text is saved in this conversation."
            : "Read saved conversation text");
    }
}
