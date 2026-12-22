using System.Text.Json;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Mcp;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Skills;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Projects;

/// <summary>Projects the fixed contributions to the first request of a project turn from local state.</summary>
internal static class ProjectContextUsage
{
    private const string PreviewTurnId = "project-context-usage";

    public static async Task<string> MeasureAsync(SeekClawRuntime runtime, WorkspaceInfo workspace, ModelInfo model,
        CancellationToken ct)
    {
        var budget = ContextRequestBudget.Estimate(new LlmRequest
        {
            Provider = model.Provider,
            Model = model.Model,
            Messages = [],
            MaxTokens = ModelCapabilityResolver.ResolveRequestOutputLimit(model.Provider, model.Model),
        });
        using var prompts = new FilePromptProvider();
        prompts.SetWorkspaceRoot(workspace.PromptsDir);
        var contributions = new PromptRegistry();
        var skills = new SkillManager(runtime.ConfigStore, contributions);
        skills.Attach(workspace);

        // An untouched turn has no activated MCP tools, even with a warm connection pool.
        // Use a private, empty pool so preparation cannot open or retire live connections.
        var mcpTools = new ToolRegistry();
        await using var mcp = new McpManager(runtime.ConfigStore, mcpTools, contributions);
        var mcpPrepared = true;
        var agentConfig = runtime.ConfigStore.Config.Agent;
        var networkEnabled = agentConfig.NetworkEnabled;
        IReadOnlyList<ITool> tools = [];
        if (model.Capabilities.ToolCalling)
        {
            var builtins = runtime.Tools.All.Where(tool => tool is not (McpToolAdapter or McpToolSearchTool)).ToArray();
            try
            {
                await mcp.PrepareAsync(workspace, ct).ConfigureAwait(false);
                mcp.BeginTurn(PreviewTurnId);
                tools = Agent.FilterActiveTools([.. builtins, .. mcpTools.All], agentConfig,
                    workspace, model, networkEnabled, PreviewTurnId);
            }
            catch (Exception ex) when (Unavailable(ex)
                                       || workspace.IsSsh && ex is (ArgumentException or NotSupportedException))
            {
                mcpPrepared = false;
                tools = Agent.FilterActiveTools(builtins, agentConfig, workspace, model, networkEnabled, PreviewTurnId);
            }
        }

        var variables = Agent.BuildSystemPromptVariables(workspace, model, tools, agentConfig, networkEnabled,
            workspace.Config?.AutoVerify ?? agentConfig.AutoVerify);
        var context = new PromptRenderContext
        {
            Variables = variables,
            WorkspaceRoot = workspace.Root,
            Workspace = workspace,
            WorkspaceConfig = workspace.Config,
            ProjectKinds = workspace.ProjectKinds,
            CatalogTokenBudget = ContextPlanner.CatalogTokenBudget(model),
        };
        ct.ThrowIfCancellationRequested();
        var rules = MeasureRules(runtime.Workspaces, workspace, prompts, variables);
        var skillRows = MeasureSkills(skills, context);
        var mcpRows = mcpPrepared
            ? MeasureMcp(mcp, tools, context)
            : null;
        var response = new JsonObject
        {
            ["contextWindow"] = budget.ContextWindow,
            ["safeInputBudget"] = budget.SafeInputBudget,
            ["rules"] = rules,
            ["skills"] = skillRows,
            ["mcp"] = mcpRows,
        };
        if (workspace.IsSsh && (skillRows is null || mcpRows is null))
        {
            var reasons = new JsonObject();
            if (skillRows is null) reasons["skills"] = "Could not estimate Skills from local project state.";
            if (mcpRows is null) reasons["mcp"] = "Could not estimate MCP from local project configuration.";
            response["unavailableReasons"] = reasons;
        }
        return response.ToJsonString();
    }

    private static JsonArray? MeasureRules(IWorkspaceManager workspaces, WorkspaceInfo workspace,
        IPromptProvider prompts, Dictionary<string, string> variables)
    {
        // SSH turns do not inject AGENTS.md. The workspace root is an SSH URI.
        if (workspace.IsSsh) return [];

        try
        {
            var instructions = workspaces.LoadAgentInstructions(workspace);
            if (string.IsNullOrWhiteSpace(instructions))
            {
                // The loader can suppress read errors. A present root rules file that
                // yielded no contribution cannot be distinguished from a read failure.
                try { File.GetAttributes(Path.Combine(workspace.Root, "AGENTS.md")); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return []; }
                return null;
            }
            var template = prompts.TryGet("builtin/agents_md");
            if (string.IsNullOrWhiteSpace(template)) return [];
            variables["agents_md"] = ContextPlanner.FitInjectedText(instructions);
            var rendered = prompts.Render(template.Trim(), variables);
            return [Row("agents-md", "AGENTS.md", ContextRequestBudget.TextTokens(rendered))];
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static JsonArray? MeasureSkills(SkillManager skills, PromptRenderContext context)
    {
        try
        {
            return MeasureCatalog(skills.BuildCatalog(context), "skill:", "skills:index", "Skill index");
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static JsonArray? MeasureMcp(McpManager mcp, IReadOnlyList<ITool> tools, PromptRenderContext context)
    {
        if (tools.OfType<McpToolSearchTool>().FirstOrDefault() is not { } search) return [];
        try
        {
            var definitionTokens = ContextRequestBudget.EstimateToolDefinition(
                new ToolDefinition(search.Name, search.Description, search.ParameterSchema));
            return MeasureCatalog(mcp.BuildCatalog(context), "mcp:server:", "mcp:discovery", "tool_search", definitionTokens);
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static JsonArray MeasureCatalog(ContextPlanner.PromptCatalog? catalog,
        string entryIdPrefix, string sharedId, string sharedLabel, long extraTokens = 0)
    {
        var result = new JsonArray();
        if (catalog is null)
        {
            if (extraTokens > 0) result.Add((JsonNode)Row(sharedId, sharedLabel, extraTokens));
            return result;
        }

        var quarterTokens = ContextRequestBudget.TextQuarterTokens(catalog.Prefix);
        var assigned = (quarterTokens + 3) / 4;
        var prefixTokens = assigned;
        foreach (var entry in catalog.Entries)
        {
            quarterTokens += ContextRequestBudget.TextQuarterTokens(entry.Text);
            var next = (quarterTokens + 3) / 4;
            result.Add((JsonNode)Row(entryIdPrefix + entry.Name, entry.Name, next - assigned));
            assigned = next;
        }
        quarterTokens += ContextRequestBudget.TextQuarterTokens(catalog.Suffix);
        var sharedTokens = (quarterTokens + 3) / 4 - assigned + prefixTokens + extraTokens;
        if (sharedTokens > 0) result.Insert(0, Row(sharedId, sharedLabel, sharedTokens));
        return result;
    }

    private static bool Unavailable(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or McpException;

    private static JsonObject Row(string id, string label, long tokens) => new()
    {
        ["id"] = id,
        ["label"] = label,
        ["tokens"] = tokens,
    };
}
