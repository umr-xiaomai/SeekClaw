using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Mcp;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.SubAgents;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Agents;

public sealed partial class Agent
{
    // ---------------------------------------------------------------- prompt composition

    private async Task<string> ComposeSystemPromptAsync(
        WorkspaceInfo workspace, ModelInfo model, IReadOnlyList<ITool> tools, bool networkEnabled, CancellationToken ct)
    {
        var memory = workspaceManager.LoadMemory(workspace);
        var agentsMd = workspaceManager.LoadAgentInstructions(workspace);
        var autoVerify = ShouldVerify(workspace, configStore.Config.Agent);
        var variables = BuildSystemPromptVariables(workspace, model, tools, configStore.Config.Agent,
            networkEnabled, autoVerify, memory);
        if (!string.IsNullOrWhiteSpace(agentsMd))
            variables["agents_md"] = ContextPlanner.FitInjectedText(agentsMd);
        if (configStore.Config.Agent.EnableCrossSessionMemory)
        {
            var crossSessionMemory = memoryStore.ListRecent(40)
                .Reverse()
                .Select(entry => $"- {entry.Content}")
                .ToList();
            if (crossSessionMemory.Count > 0)
                variables["cross_session_memory"] = ContextPlanner.FitInjectedText(
                    string.Join("\n", crossSessionMemory));
        }
        var context = new PromptRenderContext
        {
            Variables = variables,
            WorkspaceRoot = workspace.Root,
            ProjectKinds = workspace.ProjectKinds,
            WorkspaceConfig = workspace.Config,
        };
        var basePrompt = await promptComposer.ComposeAsync(context, ct).ConfigureAwait(false);
        return UiToolRouting.AppendInstructions(basePrompt, tools);
    }

    internal static Dictionary<string, string> BuildSystemPromptVariables(WorkspaceInfo workspace, ModelInfo model,
        IReadOnlyList<ITool> tools, AgentConfig config, bool networkEnabled, bool autoVerify, string? memory = null)
    {
        var mode = AgentModeExtensions.Parse(workspace.Config?.Mode ?? config.Mode);
        var personality = workspace.Config?.Personality ?? config.Personality;
        return PromptVariables.Build(workspace, model, tools.Select(t => t.Name).ToList(),
            memory is null ? "" : ContextPlanner.FitInjectedText(memory), mode.ToModeString(), networkEnabled,
            autoVerify, string.IsNullOrWhiteSpace(personality) ? "pragmatic" : personality);
    }

    private string AddUltraCommanderInstructions(string systemPrompt, ModelInfo model, IReadOnlyList<ITool> tools)
    {
        const string instructions = """
            # Commander mode
            First understand the user's goal. Answer greetings, thanks, simple questions, and small focused tasks directly.
            For complex work, identify the smallest useful set of independent assignments before delegating.
            """;
        var prompt = systemPrompt + "\n\n" + instructions;
        if (SubAgentModelRouting.CanDisplayRef(model.Ref))
            prompt += $"\nThe model serving this request is {model.Ref}.";
        if (!tools.Any(tool => tool.Name is InvokeSubAgentTool.ToolName or "subagent"))
            return prompt + "\nSub-agent tools are unavailable for this request. Continue directly.";

        prompt += "\n" + $$"""
            Delegate only when it saves time or context or materially improves confidence. Good candidates include bulk file reading,
            code search, and independent verification. Use one child if one suffices; otherwise choose the fewest needed, up to
            {{SubAgentTurnBudget.MaxStarts}} new sub-agents per turn. There is no minimum. Do not create overlapping tasks or fill unused slots.
            When available, use parallel invoke_subagent calls for independent work that you need to wait for, within existing permissions
            and concurrency limits. Give each child a focused assignment and ask for concise findings. Verify and integrate the results;
            use existing results or continue directly rather than adding workers without a concrete reason.
            """;

        var alternatives = SubAgentModelRouting.Alternatives(modelRegistry, model, circuitBreaker);
        if (alternatives.Count == 0) return prompt;
        var lines = alternatives.Select(candidate =>
        {
            var alias = candidate.Model.Alias;
            // Aliases are optional labels. Keep each entry to one short line.
            return !string.IsNullOrWhiteSpace(alias) && alias.Length <= 48 && !alias.Any(char.IsControl)
                ? $"- {candidate.Ref} ({alias})"
                : $"- {candidate.Ref}";
        });
        return prompt + "\n\nOptional child model IDs on the current provider (omit the model to use the current model):\n"
            + string.Join("\n", lines);
    }

    private IReadOnlyList<ITool> ActiveTools(WorkspaceInfo workspace, ModelInfo model, bool networkEnabled, string sessionId) =>
        FilterActiveTools(toolRegistry.All, configStore.Config.Agent, workspace, model, networkEnabled, sessionId);

    internal static IReadOnlyList<ITool> FilterActiveTools(IReadOnlyList<ITool> tools, AgentConfig config,
        WorkspaceInfo workspace, ModelInfo model, bool networkEnabled, string sessionId)
    {
        var rawMode = workspace.Config?.Mode ?? config.Mode;
        var mode = AgentModeExtensions.Parse(rawMode);

        var disabled = workspace.Config?.DisabledTools;
        var available = disabled is not { Count: > 0 }
            ? tools
            : tools.Where(t => !IsToolDisabled(t, disabled)).ToList();

        // The per-session "联网" toggle controls every network tool together
        // (web_search + web_fetch); when off the model never sees them.
        if (!networkEnabled)
            available = available.Where(tool => !tool.RequiresNetwork).ToList();

        if (!ModelCapabilityResolver.SupportsImageInput(model.Provider, model.Model))
            available = available.Where(tool => !tool.RequiresVision).ToList();

        if (mode.IsReadOnly())
        {
            available = available.Where(t => !t.Mutating).ToList();
        }

        // The complete tool schema is part of the provider's cached prompt prefix. MCP
        // discovery order is not a semantic concern, so canonicalize it for cache stability.
        return available.Where(tool => tool switch
            {
                Browser.BrowserTool browser => !string.IsNullOrWhiteSpace(sessionId) && browser.IsAvailable,
                Execution.ExecCommandTool or Tools.Builtin.BashTool => !mode.RequiresProcessIsolation(),
                McpToolAdapter adapter => adapter.IsLoaded(sessionId)
                    && (!mode.RequiresProcessIsolation() || adapter.RequiresNetwork),
                McpToolSearchTool search => search.IsAvailable(workspace, networkEnabled),
                _ => true,
            })
            .OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
    }
}
