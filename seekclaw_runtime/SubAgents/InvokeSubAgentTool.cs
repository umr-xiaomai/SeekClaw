using System.Text.Json.Nodes;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Tools.Builtin;

namespace SeekClaw.Runtime.SubAgents;

public sealed class InvokeSubAgentTool(
    IPromptProvider prompts,
    SubAgentRunner runner) : BuiltinTool(prompts)
{
    internal const string ToolName = "invoke_subagent";
    public override string Name => ToolName;
    public override string StatusLabel => "Deploying sub-agent";
    public override bool Mutating => false;
    public override bool RequiresWorkspace => true;

    internal int ConcurrencyLimit(string parent) => runner.ConcurrencyLimit(parent);

    public override JsonObject ParameterSchema => ToolSchema.Object(
        ("role", ToolSchema.String("Specialist role of the sub-agent: 'researcher', 'coder', 'tester', or 'general'"), true),
        ("task", ToolSchema.String("Clear, self-contained task description and instructions for the sub-agent"), true),
        ("name", ToolSchema.String("Optional short display name for the sub-agent (e.g. 'Demo explainer')"), false),
        ("inherit_context", ToolSchema.Boolean("Include selected parent requirements and relevant results; defaults to true"), false),
        ("context", ToolSchema.String("Optional concise background to include with the delegated task"), false),
        ("model", ToolSchema.String("Optional model override in 'provider/model' format (e.g. 'openai/gpt-4o-mini'). Omit to use the model that requested delegation."), false)
    );

    public override async Task<ToolResult> ExecuteAsync(
        JsonObject arguments, ToolContext context, CancellationToken ct)
    {
        if (context.SubAgentDepth >= 1)
        {
            return ToolResult.Fail("Sub-agents cannot invoke further sub-agents. Maximum delegation depth reached.");
        }

        var role = GetString(arguments, "role")?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(role))
            return ToolResult.Fail("The 'role' argument is required (e.g. 'researcher', 'coder', 'tester', 'general').");

        var task = GetString(arguments, "task")?.Trim();
        if (string.IsNullOrWhiteSpace(task))
            return ToolResult.Fail("The 'task' argument is required with concrete instructions.");

        var name = GetString(arguments, "name")?.Trim();
        if (string.IsNullOrWhiteSpace(name)) name = null;

        var model = GetString(arguments, "model")?.Trim();

        var request = new SubAgentTaskRequest(role, task, model, Name: name,
            InheritContext: arguments["inherit_context"]?.GetValue<bool>() ?? true, Context: GetString(arguments, "context"));
        var result = await runner.ExecuteSubTaskAsync(request, context, ct).ConfigureAwait(false);

        if (!result.Success)
        {
            return ToolResult.Fail(result.Error ?? "Sub-agent failed to complete the task.");
        }

        var summary = $"SubAgent [{role}] completed ({result.Elapsed.TotalSeconds:0.1}s)";
        if (result.ModelRef is { } modelRef) summary += $" using {modelRef}";
        return ToolResult.Ok(result.Output, summary: summary);
    }
}
