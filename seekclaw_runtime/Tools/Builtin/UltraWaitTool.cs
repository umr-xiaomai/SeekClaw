using System.Text.Json.Nodes;
using SeekClaw.Runtime.Prompts;

namespace SeekClaw.Runtime.Tools.Builtin;

internal sealed class UltraWaitTool(IPromptProvider prompts) : BuiltinTool(prompts)
{
    internal const string ToolName = "ultra_wait";
    internal const int MaxDurationMs = 12 * 60 * 60 * 1000;
    public override string Name => ToolName;
    public override string StatusLabel => "Waiting";
    public override bool RequiresWorkspace => false;
    public override JsonObject ParameterSchema => ToolSchema.Object(
        ("duration_ms", new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxDurationMs }, true),
        ("session_id", ToolSchema.String("Optional running foreground exec_command from this turn. Wake when it exits."), false),
        ("reason", ToolSchema.String("What external condition will you check after waking?"), true));

    public override async Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct)
    {
        if (context.Ultra is not { } ultra || context.SubAgentDepth != 0)
            return ToolResult.Fail("Waiting requires an active Ultra parent turn.");
        if (arguments["duration_ms"] is not JsonValue duration || !duration.TryGetValue<int>(out var milliseconds)
            || milliseconds is < 1 or > MaxDurationMs || arguments["reason"] is not JsonValue reason
            || !reason.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
            return ToolResult.Fail($"Supply a reason and an integer duration_ms between 1 and {MaxDurationMs}.");

        var id = GetString(arguments, "session_id");
        var command = id is null ? null : ultra.CommandCompletion(id);
        if (arguments["session_id"] is not null && command is null)
            return ToolResult.Fail("Supply a foreground command session from this Ultra turn or omit session_id.");
        var outcome = await ultra.WaitAsync(TimeSpan.FromMilliseconds(milliseconds), command, ct).ConfigureAwait(false);
        return ToolResult.Ok($"{outcome} UTC {ultra.ReadClock().Now:O}");
    }
}
