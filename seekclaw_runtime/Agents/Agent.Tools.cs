using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Coordination;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Goals;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.SubAgents;
using SeekClaw.Runtime.Tools.Builtin;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Agents;

public sealed partial class Agent
{
    private readonly record struct ToolExecution(ChatMessage Message, bool ToolMutated);

    private AgentMode ResolveSessionMode(AgentSession session, WorkspaceInfo workspace) =>
        AgentModeExtensions.ResolveApprovalMode(subAgentScope is { Depth: > 0 } ? null : session.Header.ApprovalMode,
            workspace.Config?.Mode, configStore.Config.Agent.Mode);

    private async Task<ToolExecution> ExecuteToolAsync(
        ToolCallRequest call,
        WorkspaceInfo workspace,
        WorkspaceInfo sessionWorkspace,
        ModelInfo model,
        ReasoningLevel reasoningSelection,
        AgentSession session,
        bool networkEnabled,
        string? turnRequestId,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<string>>? askUser,
        CancellationToken ct,
        GoalExecution? goal,
        IReadOnlyList<ITool> advertisedTools,
        string? toolBatchId,
        SubAgentTurnBudget? subAgentBudget = null,
        SemaphoreSlim? serializedApprovals = null,
        UltraTurn? ultra = null)
    {
        var sessionId = session.Header.Id;
        var parsedArguments = ToolArguments.Parse(call.ArgumentsJson);
        var effectiveArgumentsJson = parsedArguments.Obj is not null ? parsedArguments.Json : call.ArgumentsJson;
        var tool = toolRegistry.Resolve(call.Name);
        var argsSummary = SummarizeArguments(effectiveArgumentsJson);
        events.Publish(new ToolCallStartedEvent(call.Id, call.Name, argsSummary)
        {
            ArgumentsJson = effectiveArgumentsJson,
            ToolBatchId = toolBatchId,
        });

        if (tool is null)
        {
            var message = UiToolRouting.IsBrowser(call.Name)
                ? $"The conversation browser is unavailable. {UiToolRouting.NoBrowserFallback}"
                : $"Unknown tool: {call.Name}";
            events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, message, TimeSpan.Zero));
            return new ToolExecution(ChatMessage.ToolResult(call.Id, call.Name, message, false), false);
        }

        if (!model.Capabilities.ToolCalling)
        {
            const string message = "Tool execution denied: the active model does not support tool calling.";
            events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, message, TimeSpan.Zero));
            return new ToolExecution(ChatMessage.ToolResult(call.Id, call.Name, message, false), false);
        }

        if (tool is Mcp.McpToolAdapter adapter
            && (!adapter.IsLoaded(sessionId) || !advertisedTools.Any(advertised => advertised.Name.Equals(tool.Name, StringComparison.OrdinalIgnoreCase))))
        {
            const string message = "The MCP tool schema was not loaded for this request. Use tool_search first.";
            events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, message, TimeSpan.Zero));
            return new ToolExecution(ChatMessage.ToolResult(call.Id, call.Name, message, false), false);
        }

        if (workspace.Config?.DisabledTools is { Count: > 0 } disabled
            && IsToolDisabled(tool, disabled))
        {
            var message = $"Tool execution denied: '{tool.Name}' is disabled in this workspace.";
            if (UiToolRouting.IsBrowser(tool.Name)) message += " " + UiToolRouting.NoBrowserFallback;
            events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, message, TimeSpan.Zero));
            return new ToolExecution(ChatMessage.ToolResult(call.Id, call.Name, message, false), false);
        }

        if (tool.Name is InvokeSubAgentTool.ToolName or "subagent" or UltraWaitTool.ToolName
            && !advertisedTools.Any(advertised => advertised.Name.Equals(tool.Name, StringComparison.OrdinalIgnoreCase)))
        {
            var message = tool is UltraWaitTool ? "Waiting requires an active Ultra parent turn."
                : "Sub-agent tools are unavailable for this request. Continue directly.";
            events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, message, TimeSpan.Zero));
            return new ToolExecution(ChatMessage.ToolResult(call.Id, call.Name, message, false), false);
        }

        var mode = ResolveSessionMode(session, workspace);
        if (mode.IsReadOnly() && tool.Mutating)
        {
            var message = $"Tool execution denied: '{tool.Name}' is not allowed in {mode.ToDisplayString()}. Switch mode via '/mode edit' or '/mode auto' to allow file mutations.";
            events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, message, TimeSpan.Zero));
            return new ToolExecution(ChatMessage.ToolResult(call.Id, call.Name, message, false), false);
        }

        if (tool.RequiresNetwork && !networkEnabled)
        {
            var message = "Tool execution denied: network access is disabled for this conversation.";
            if (UiToolRouting.IsBrowser(tool.Name)) message += " " + UiToolRouting.NoBrowserFallback;
            events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, message, TimeSpan.Zero));
            return new ToolExecution(ChatMessage.ToolResult(call.Id, call.Name, message, false), false);
        }

        events.Publish(new StatusEvent(tool.StatusLabel, argsSummary));

        // Best-effort repair of truncated / trailing-garbage arguments, then execute with
        // the recovered object. Unrecoverable arguments become an explicit tool error so the
        // model regenerates the call instead of the provider rejecting the whole request.
        if (parsedArguments.Obj is null)
        {
            var message = "Invalid tool arguments: the model produced arguments that are not valid JSON. Regenerate the tool call with valid JSON arguments.";
            events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, message, TimeSpan.Zero));
            return new ToolExecution(ChatMessage.ToolResult(call.Id, call.Name, message, false), false);
        }
        var arguments = parsedArguments.Obj;
        string? approvedWritePath = null;
        if (mode.RequiresProcessIsolation())
        {
            if (NeedsUnisolatedProcess(tool, arguments, workspace))
            {
                const string message = "Tool execution denied: this approval mode requires process isolation, which this runtime does not provide.";
                events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, message, TimeSpan.Zero));
                return new ToolExecution(ChatMessage.ToolResult(call.Id, call.Name, message, false), false);
            }

            if (tool is WriteFileTool or EditFileTool)
            {
                if (TextArgument(arguments, "path") is not { } path || string.IsNullOrWhiteSpace(path))
                {
                    const string message = "path is required.";
                    events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, message, TimeSpan.Zero));
                    return new ToolExecution(ChatMessage.ToolResult(call.Id, call.Name, message, false), false);
                }
                try
                {
                    if (mode == AgentMode.Manual || !IsWorkspacePath(workspace, path))
                        approvedWritePath = WorkspacePathGuard.ResolveUnrestricted(workspace.WorkingDirectory, path);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, ex.Message, TimeSpan.Zero));
                    return new ToolExecution(ChatMessage.ToolResult(call.Id, call.Name, ex.Message, false), false);
                }
            }
        }

        if (RequiresApproval(mode, tool, arguments, approvedWritePath))
        {
            var approvalArgumentsJson = effectiveArgumentsJson;
            if (approvedWritePath is not null)
            {
                var approvalArguments = new JsonObject { ["path"] = approvedWritePath };
                foreach (var (key, value) in arguments)
                    if (key != "path") approvalArguments[key] = value?.DeepClone();
                approvalArgumentsJson = approvalArguments.ToJsonString();
            }

            ToolApprovalDecision decision;
            try
            {
                if (serializedApprovals is not null)
                    await serializedApprovals.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    decision = await approvalGate.RequestAsync(new ToolApprovalRequest(
                        sessionId,
                        turnRequestId,
                        call.Id,
                        tool.Name,
                        approvalArgumentsJson,
                        approvedWritePath ?? argsSummary,
                        mode,
                        tool.Mutating,
                        tool.RequiresNetwork || tool is Mcp.McpToolSearchTool,
                        tool.Name.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
                    {
                        SingleUse = approvedWritePath is not null || tool.RequiresNetwork || tool is Mcp.McpToolSearchTool,
                    }, ct).ConfigureAwait(false);
                }
                finally
                {
                    serializedApprovals?.Release();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                decision = ToolApprovalDecision.Deny($"Approval channel failed: {ex.Message}");
            }

            if (!decision.Approved)
            {
                var message = $"Tool execution denied: {decision.Reason ?? "the user rejected this action."}";
                if (UiToolRouting.IsBrowser(tool.Name)) message += " " + UiToolRouting.NoBrowserFallback;
                events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, message, TimeSpan.Zero));
                return new ToolExecution(ChatMessage.ToolResult(call.Id, call.Name, message, false), false);
            }
        }

        var context = new ToolContext
        {
            Workspace = workspace,
            Events = events,
            Agent = configStore.Config.Agent,
            ApprovalMode = mode,
            MaxOutputChars = ContextPlanner.ToolOutputBudget(model.Model, configStore.Config.Agent),
            CallId = call.Id,
            ToolBatchId = toolBatchId,
            SessionId = sessionId,
            CanReadSession = tool.Name is ReadSessionTool.ToolName or InvokeSubAgentTool.ToolName or "subagent"
                ? subAgentScope is { Depth: > 0 } ? subAgentScope.CanReadSession : SessionHistory.CreateAccess(session)
                : null,
            GoalExecution = goal,
            Ultra = ultra,
            TurnRequestId = turnRequestId,
            AskUser = askUser,
            SessionWorkspace = sessionWorkspace,
            NetworkEnabled = networkEnabled,
            Coordinator = fileLocks,
            Owner = lockScope.Owner,
            SubAgentDepth = subAgentScope?.Depth ?? 0,
            InvokedModel = model,
            ReasoningSelection = reasoningSelection,
            SubAgentBudget = subAgentBudget,
            ApprovalGate = approvalGate,
            ApprovedWritePath = approvedWritePath,
        };

        var stopwatch = Stopwatch.StartNew();
        ToolResult result;
        try
        {
            ct.ThrowIfCancellationRequested();
            result = await tool.ExecuteAsync(arguments, context, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (tool is UltraWaitTool)
                events.Publish(new ToolCallCompletedEvent(call.Id, call.Name, false, "Wait cancelled.", stopwatch.Elapsed));
            throw;
        }
        catch (Exception ex)
        {
            result = ToolResult.Fail($"{tool.Name} crashed: {ex.Message}");
        }
        stopwatch.Stop();

        events.Publish(new ToolCallCompletedEvent(
            call.Id, call.Name, result.Success,
            result.Summary ?? Firstline(result.Output), stopwatch.Elapsed)
        {
            Output = result.Output,
            Content = result.Content?.DeepClone().AsArray(),
            StructuredContent = result.StructuredContent?.DeepClone(),
            Metadata = result.Metadata?.DeepClone().AsObject(),
            Widgets = result.Widgets,
        });

        var filePath = result.FilePath is null
            ? null
            : Path.IsPathRooted(result.FilePath)
                ? Path.GetRelativePath(workspace.Root, result.FilePath)
                : result.FilePath;
        return new ToolExecution(
            ChatMessage.ToolResult(call.Id, call.Name, result.Output, result.Success, result.Diff, filePath, result.Images,
                result.Content, result.StructuredContent, result.Metadata, result.Widgets),
            (result.Mutated ?? tool.Mutating) && result.Success);
    }

    internal static bool IsToolDisabled(ITool tool, IReadOnlyCollection<string> disabled) =>
        disabled.Contains(tool.Name, StringComparer.OrdinalIgnoreCase)
        || (tool is ExecCommandTool or WriteStdinTool
            && disabled.Contains(CommandSessionTool.ToolName, StringComparer.OrdinalIgnoreCase))
        || (tool is BashTool && VendoredPowerShell.IsRequired
            && (disabled.Contains(BashTool.LegacyName, StringComparer.OrdinalIgnoreCase)
                || disabled.Contains(BashTool.PowerShellName, StringComparer.OrdinalIgnoreCase)));

    private static bool NeedsUnisolatedProcess(ITool tool, JsonObject arguments, WorkspaceInfo workspace) => tool switch
    {
        BashTool or ExecCommandTool => true,
        WriteStdinTool => !WriteStdinTool.IsPoll(arguments),
        CommandSessionTool => TextArgument(arguments, "action") is "start" or "write",
        Mcp.McpToolAdapter adapter => !adapter.RequiresNetwork,
        ReadFileTool or WriteFileTool or EditFileTool or ListDirTool or GlobTool or GrepTool => workspace.IsSsh,
        Scheduling.ScheduleTool => TextArgument(arguments, "action") is "upsert" or "resume",
        _ => false,
    };

    private static bool RequiresApproval(AgentMode mode, ITool tool, JsonObject arguments, string? approvedWritePath)
    {
        if (!mode.RequiresProcessIsolation()) return false;
        if (tool is WriteFileTool or EditFileTool) return approvedWritePath is not null;
        if (tool is WriteStdinTool or CommandSessionTool) return false;
        if (tool is Mcp.McpToolSearchTool)
            return !string.IsNullOrWhiteSpace(TextArgument(arguments, "query"))
                || !string.IsNullOrWhiteSpace(TextArgument(arguments, "server"));

        return tool.Mutating || tool.RequiresNetwork
            || tool.Name.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase)
            || tool.Name is "invoke_subagent" or "subagent"
            || (mode == AgentMode.Manual && tool.Name is ("capture_screen" or "computer_inspect"));
    }

    private static string? TextArgument(JsonObject arguments, string name) =>
        arguments[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool IsWorkspacePath(WorkspaceInfo workspace, string path)
    {
        if (!Path.IsPathRooted(path))
        {
            try { WorkspacePathGuard.Resolve(workspace.WorkingDirectory, path); return true; }
            catch (UnauthorizedAccessException) { return false; }
        }
        try
        {
            foreach (var root in workspace.AllWorkspaceFolders())
            {
                if (SeekClaw.Runtime.Ssh.SshPath.IsSshPath(root) || !Directory.Exists(root)) continue;
                var relative = Path.GetRelativePath(root, Path.GetFullPath(path));
                try
                {
                    WorkspacePathGuard.Resolve(root, relative);
                    return true;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or IOException) { }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        return false;
    }

    // ---------------------------------------------------------------- misc

    public static string SummarizeArguments(string argumentsJson)
    {
        try
        {
            if (ToolArguments.Parse(argumentsJson).Obj is { } obj)
            {
                if (obj.TryGetPropertyValue("command", out var cmd) && cmd is not null)
                    return cmd.ToString().Trim().ReplaceLineEndings(" ");
                if (obj.TryGetPropertyValue("cmd", out var c) && c is not null)
                    return c.ToString().Trim().ReplaceLineEndings(" ");
                if (obj.TryGetPropertyValue("path", out var p) && p is not null)
                    return p.ToString();
                if (obj.TryGetPropertyValue("file_path", out var fp) && fp is not null)
                    return fp.ToString();
                if (obj.TryGetPropertyValue("file", out var f) && f is not null)
                    return f.ToString();
                if (obj.TryGetPropertyValue("directory", out var dir) && dir is not null)
                    return dir.ToString();
                if (obj.TryGetPropertyValue("dir", out var d) && d is not null)
                    return d.ToString();
                if (obj.TryGetPropertyValue("pattern", out var pat) && pat is not null)
                    return pat.ToString();
                if (obj.TryGetPropertyValue("query", out var q) && q is not null)
                    return q.ToString();

                var parts = obj
                    .Where(kv => kv.Value is JsonValue)
                    .Take(3)
                    .Select(kv =>
                    {
                        var value = kv.Value!.ToString();
                        if (value.Length > 60) value = value[..60] + "…";
                        return $"{kv.Key}: {value.ReplaceLineEndings(" ")}";
                    });
                return string.Join(", ", parts);
            }
        }
        catch (JsonException) { }
        return "";
    }

    private static string Firstline(string text)
    {
        var line = text.AsSpan().TrimStart();
        var newline = line.IndexOf('\n');
        var result = newline >= 0 ? line[..newline] : line;
        return result.Length > 160 ? string.Concat(result[..160], "…") : result.ToString();
    }
}
