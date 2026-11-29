using System.Text;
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
            MaxTokens = model.Capacity.MaxOutput,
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
            WorkspaceConfig = workspace.Config,
            ProjectKinds = workspace.ProjectKinds,
        };
        ct.ThrowIfCancellationRequested();
        var rules = MeasureRules(runtime.Workspaces, workspace, prompts, variables);
        var skillRows = await MeasureSkillsAsync(skills, workspace, contributions, context, prompts, ct).ConfigureAwait(false);
        var mcpRows = mcpPrepared
            ? await MeasureMcpAsync(tools, contributions, context, prompts, ct).ConfigureAwait(false)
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

    private static async Task<JsonArray?> MeasureSkillsAsync(SkillManager skills, WorkspaceInfo workspace,
        IPromptRegistry registry, PromptRenderContext context, IPromptProvider prompts, CancellationToken ct)
    {
        try
        {
            var text = await ResolveAsync(registry, "skills", context, ct).ConfigureAwait(false);
            if (text is null) return [];
            var rendered = prompts.Render(text, context.Variables);

            // Attribute the actual index to individual names only when it can be split
            // exactly. A capped index can contain partial lines at both cut points.
            var entries = skills.Discover(workspace).Where(skill => skill.Enabled && File.Exists(skill.PromptFile)).ToArray();
            var pieces = entries.Select(skill => new PromptPiece("skill:" + skill.Name, skill.Name,
                "\n- " + skill.Name + ": " + (skill.Manifest.Description ?? "Reusable workflow"))).ToArray();
            var suffix = string.Concat(pieces.Select(piece => piece.Text)).TrimEnd();
            if (pieces.Length == 0 || !text.EndsWith(suffix, StringComparison.Ordinal))
                return [Row("skills:index", "Skill index", ContextRequestBudget.TextTokens(rendered))];
            pieces[^1] = pieces[^1] with { Text = pieces[^1].Text.TrimEnd() };
            return SplitPrompt(text[..^suffix.Length], pieces, "", text, prompts, context, "skills:index", "Skill index");
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static async Task<JsonArray?> MeasureMcpAsync(IReadOnlyList<ITool> tools, IPromptRegistry registry,
        PromptRenderContext context, IPromptProvider prompts, CancellationToken ct)
    {
        if (tools.OfType<McpToolSearchTool>().FirstOrDefault() is not { } search) return [];
        try
        {
            var definitionTokens = ContextRequestBudget.EstimateToolDefinition(
                new ToolDefinition(search.Name, search.Description, search.ParameterSchema));
            var catalog = await ResolveAsync(registry, "mcp:catalog", context, ct).ConfigureAwait(false);
            if (catalog is null) return [Row("mcp:discovery", "tool_search", definitionTokens)];

            // The real contribution serializes an ordered, capped array of server names.
            var arrayStart = catalog.IndexOf('[');
            if (arrayStart < 0) return null;
            var pieces = ReadCatalogPieces(catalog[arrayStart..], out var catalogSuffix);
            return SplitPrompt(catalog[..(arrayStart + 1)], pieces, catalogSuffix, catalog, prompts, context,
                "mcp:discovery", "tool_search", definitionTokens);
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static PromptPiece[] ReadCatalogPieces(string arrayAndSuffix, out string suffix)
    {
        var utf8 = Encoding.UTF8.GetBytes(arrayAndSuffix);
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("Expected an MCP server name array.");

        var pieces = new List<PromptPiece>();
        var offset = (int)reader.BytesConsumed;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String) throw new JsonException("Expected an MCP server name.");
            var name = reader.GetString()!;
            var end = (int)reader.BytesConsumed;
            pieces.Add(new PromptPiece("mcp:server:" + name, name, Encoding.UTF8.GetString(utf8.AsSpan(offset, end - offset))));
            offset = end;
        }
        if (reader.TokenType != JsonTokenType.EndArray) throw new JsonException("Incomplete MCP server name array.");
        suffix = Encoding.UTF8.GetString(utf8.AsSpan(offset));
        return [.. pieces];
    }

    private sealed record PromptPiece(string Id, string Label, string Text);

    private static JsonArray SplitPrompt(string prefix, PromptPiece[] pieces, string suffix, string original,
        IPromptProvider prompts, PromptRenderContext context, string sharedId, string sharedLabel, long extraTokens = 0)
    {
        string Render(string text) => prompts.Render(text, context.Variables);
        var rendered = Render(original);
        var result = new JsonArray();
        var reconstructed = new StringBuilder(Render(prefix));
        var previous = ContextRequestBudget.TextTokens(reconstructed.ToString());
        var assigned = 0L;
        foreach (var piece in pieces)
        {
            reconstructed.Append(Render(piece.Text));
            var next = ContextRequestBudget.TextTokens(reconstructed.ToString());
            result.Add((JsonNode)Row(piece.Id, piece.Label, next - previous));
            assigned += next - previous;
            previous = next;
        }
        var total = ContextRequestBudget.TextTokens(rendered) + extraTokens;
        if (!string.Equals(rendered, reconstructed.Append(Render(suffix)).ToString(), StringComparison.Ordinal))
            return [Row(sharedId, sharedLabel, total)];
        if (total > assigned) result.Insert(0, Row(sharedId, sharedLabel, total - assigned));
        return result;
    }

    private static async ValueTask<string?> ResolveAsync(IPromptRegistry registry, string id,
        PromptRenderContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var text = await registry.All.Single(contribution => contribution.Id == id).Resolver(context, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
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
