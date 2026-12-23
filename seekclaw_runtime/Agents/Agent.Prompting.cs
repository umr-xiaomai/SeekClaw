using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Mcp;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.SubAgents;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Tools.Builtin;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Agents;

public sealed partial class Agent
{
    // ---------------------------------------------------------------- prompt composition

    private async Task<string> ComposeSystemPromptAsync(
        WorkspaceInfo workspace, ModelInfo model, IReadOnlyList<ITool> tools, bool networkEnabled, string sessionId, CancellationToken ct,
        AgentMode? approvalMode = null)
    {
        var memory = workspaceManager.LoadMemory(workspace);
        var agentsMd = workspaceManager.LoadAgentInstructions(workspace);
        var autoVerify = ShouldVerify(workspace, configStore.Config.Agent);
        var variables = BuildSystemPromptVariables(workspace, model, tools, configStore.Config.Agent,
            networkEnabled, autoVerify, memory, approvalMode);
        if (!string.IsNullOrWhiteSpace(agentsMd))
            variables["agents_md"] = ContextPlanner.FitInjectedText(agentsMd);
        if (configStore.Config.Agent.EnableCrossSessionMemory)
        {
            // The current conversation already contains these facts. Reinjecting its
            // new memories ahead of history would invalidate the cached prefix.
            var crossSessionMemory = memoryStore.ListRecent(40, excludeSessionId: sessionId)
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
            Workspace = workspace,
            ProjectKinds = workspace.ProjectKinds,
            WorkspaceConfig = workspace.Config,
            CatalogTokenBudget = ContextPlanner.CatalogTokenBudget(model),
            EnableAdditionalContextGetter = configStore.Config.Agent.EnableAdditionalContextGetter
                && tools.Any(tool => tool is GetAdditionalContextTool),
            InjectedAdditionalContextKeys = model.Model.InjectedAdditionalContextKeys ?? [],
        };
        var basePrompt = await promptComposer.ComposeAsync(context, ct).ConfigureAwait(false);
        return UiToolRouting.AppendInstructions(basePrompt, tools);
    }

    internal static Dictionary<string, string> BuildSystemPromptVariables(WorkspaceInfo workspace, ModelInfo model,
        IReadOnlyList<ITool> tools, AgentConfig config, bool networkEnabled, bool autoVerify, string? memory = null,
        AgentMode? approvalMode = null)
    {
        var mode = approvalMode ?? AgentModeExtensions.Parse(workspace.Config?.Mode ?? config.Mode);
        var personality = workspace.Config?.Personality ?? config.Personality;
        return PromptVariables.Build(workspace, model, tools.Select(t => t.Name).ToList(),
            memory is null ? "" : ContextPlanner.FitInjectedText(memory), mode.ToModeString(), networkEnabled,
            autoVerify, string.IsNullOrWhiteSpace(personality) ? "pragmatic" : personality);
    }

    private string AddUltraCommanderInstructions(string systemPrompt, ModelInfo model, IReadOnlyList<ITool> tools, string sessionId)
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

        var concurrency = SubAgentConcurrencyLimit(sessionId);
        prompt += "\n" + $$"""
            Delegate only when it saves time or context or materially improves confidence. Good candidates include bulk file reading,
            code search, and independent verification. Use one child if one suffices; otherwise choose the fewest needed, up to
            {{SubAgentTurnBudget.MaxStarts(concurrency)}} new sub-agents per turn and {{concurrency}} at a time in this session.
            There is no minimum. Do not create overlapping tasks or fill unused slots.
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

    private static string AddUltraPersistenceInstructions(string prompt, IReadOnlyList<ITool> tools)
    {
        // Absolute deadlines belong to the per-request UltraClock, outside the cached prompt.
        prompt += "\n\n" + """
            # Persistent execution
            Keep ownership of the requested outcome through implementation, integration and verification. Work on independent
            steps while delegated tasks run. Collect their results and resolve conflicts before reporting completion.
            Treat progress messages as updates, not stopping points. When a check fails, diagnose it, try a different
            approach and rerun the relevant checks. Keep any plan current. Honor changes of direction, stop requests,
            approvals, and the user's limits. Report a concrete blocker when further work needs the user.
            Answer simple requests directly. Finish as soon as the requested outcome is verified. Do not invent more work.
            The rolling 24-hour planning window refreshes every 12 hours.
            """;
        if (tools.Any(tool => tool is Tools.Builtin.UltraWaitTool))
            prompt += "\nFor an external condition, use ultra_wait alone between checks instead of polling in a tight loop.";
        if (tools.Any(tool => tool is SubAgentControlTool))
            prompt += "\nWhen you have independent work, use subagent spawn, continue in parallel and collect results with status or wait.";
        return prompt;
    }

    internal static IReadOnlyList<ITool> FilterActiveTools(IReadOnlyList<ITool> tools, AgentConfig config,
        WorkspaceInfo workspace, ModelInfo model, bool networkEnabled, string sessionId, AgentMode? approvalMode = null,
        bool ultra = false)
    {
        var mode = approvalMode ?? AgentModeExtensions.Parse(workspace.Config?.Mode ?? config.Mode);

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

        if (!config.EnableAdditionalContextGetter)
            available = available.Where(tool => tool is not GetAdditionalContextTool).ToList();

        // The complete tool schema is part of the provider's cached prompt prefix. MCP
        // discovery order is not a semantic concern, so canonicalize it for cache stability.
        return available.Where(tool => tool switch
            {
                Tools.Builtin.UltraWaitTool => ultra,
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
