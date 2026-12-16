using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Tools.Builtin;

namespace SeekClaw.Runtime.Skills;

public sealed class LoadSkillTool(IPromptProvider prompts, SkillManager skills) : BuiltinTool(prompts)
{
    public override string Name => "load_skill";
    public override bool RequiresWorkspace => false;
    public override JsonObject ParameterSchema => ToolSchema.Object(
        ("name", ToolSchema.String("Name from the skills catalog. Omit to list enabled skills."), false),
        ("file", ToolSchema.String("Optional supporting file relative to the skill directory"), false),
        ("offset", ToolSchema.Integer("List offset, starting at 0. Use the returned nextOffset for more names."), false));

    public override Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (arguments["name"] is { } nameNode
                && (nameNode is not JsonValue value || !value.TryGetValue<string>(out _)))
                return Task.FromResult(ToolResult.Fail("name must be a string."));
            var offset = 0;
            if (arguments["offset"] is { } offsetNode
                && (offsetNode is not JsonValue offsetValue || !offsetValue.TryGetValue<int>(out offset) || offset < 0))
                return Task.FromResult(ToolResult.Fail("offset must be a non-negative integer."));
            var name = GetString(arguments, "name");
            var result = string.IsNullOrWhiteSpace(name) && arguments["file"] is null
                ? ListSkills(context, offset)
                : ToolResult.Ok(skills.Load(context.Workspace, name ?? "", GetString(arguments, "file")));
            return Task.FromResult(result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        { return Task.FromResult(ToolResult.Fail(ex.Message)); }
    }

    private ToolResult ListSkills(ToolContext context, int offset)
    {
        var names = skills.DiscoverLoadable(context.Workspace).Select(skill => skill.Name).ToArray();
        var (page, next, omitted) = ContextPlanner.CatalogPage(names, name => JsonValue.Create(name)!,
            offset, limit: 32, context.MaxOutputChars - 96);
        return ToolResult.Ok(new JsonObject
        {
            ["skills"] = page, ["nextOffset"] = next,
            ["oversizedEntriesOmitted"] = omitted,
        }.ToJsonString(), "Listed skills");
    }
}
