using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Coordination;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.SubAgents;

public sealed class SubAgentRunner(
    ISubAgentRegistry registry,
    IFileLockCoordinator fileLocks,
    ILlmHttpFactory httpFactory,
    CircuitBreaker circuitBreaker,
    ILlmClientFactory? clientFactory = null,
    RuntimeTaskServices? taskServices = null,
    IConfigStore? configStore = null,
    IProviderManager? providerManager = null)
{
    public async Task<SubAgentTaskResult> ExecuteSubTaskAsync(
        SubAgentTaskRequest request,
        ToolContext context,
        CancellationToken ct)
    {
        if (taskServices is not null)
        {
            var stopwatch = Stopwatch.StartNew();
            JsonObject task;
            try
            {
                task = await StartCoreAsync(request, context, synchronous: true, ct).ConfigureAwait(false);
            }
            catch (SubAgentBusyException ex)
            {
                return new SubAgentTaskResult(false, "", ex.Message, stopwatch.Elapsed);
            }

            var parent = Parent(context);
            var id = task["id"]!.GetValue<string>();
            try
            {
                await taskServices.SubAgents.WaitForCurrentRunAsync(parent, id, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await taskServices.SubAgents.CancelAsync(parent, id, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            task = taskServices.SubAgents.Get(parent, id);
            stopwatch.Stop();
            return new SubAgentTaskResult(task["status"]?.GetValue<string>() == "completed",
                task["output"]?.GetValue<string>() ?? "", task["error"]?.GetValue<string>(), stopwatch.Elapsed)
            {
                ModelRef = task["model"]?.GetValue<string>(),
            };
        }
        return await RunSessionAsync(request, context, null, null, synchronous: true, ct).ConfigureAwait(false);
    }

    public static string Parent(ToolContext context) => string.IsNullOrWhiteSpace(context.SessionId) ? context.Owner : context.SessionId;

    public Task<System.Text.Json.Nodes.JsonObject> StartAsync(SubAgentTaskRequest request, ToolContext context, CancellationToken ct) =>
        StartCoreAsync(request, context, synchronous: false, ct);

    private async Task<System.Text.Json.Nodes.JsonObject> StartCoreAsync(
        SubAgentTaskRequest request, ToolContext context, bool synchronous, CancellationToken ct)
    {
        if (taskServices is null) throw new InvalidOperationException("Persistent sub-agent services are unavailable.");
        if (context.SubAgentDepth >= 1) throw new InvalidOperationException("Sub-agents cannot delegate further tasks.");
        if (request.Isolated && context.Mode.RequiresProcessIsolation())
            throw new InvalidOperationException("Creating a sub-agent worktree requires a process sandbox in this approval mode.");
        var definition = registry.Resolve(request.Role) ?? throw new ArgumentException("Unknown sub-agent role.");
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Task);
        var ultra = context.ReasoningSelection == ReasoningLevel.Ultra;
        var route = ResolveRoute(context, request.ModelOverride ?? (ultra ? null : definition.DefaultModelOverride), ultra);
        var sessions = new SessionStore(taskServices.Database);
        var storageWorkspace = context.SessionWorkspace ?? context.Workspace;
        var parent = Parent(context);
        var networkEnabled = context.NetworkEnabled && context.Agent.NetworkEnabled;
        var automatic = synchronous && ultra && !request.Isolated && request.Name is not null
            && context.ToolBatchId?.StartsWith(Agent.UltraToolBatchPrefix, StringComparison.Ordinal) == true;
        AgentSession? createdSession = null;
        try
        {
            return await taskServices.SubAgents.StartAsync(parent, route.Model.Provider.Id, ultra, async startupToken =>
            {
                var reusable = automatic ? FindAutomaticWorker(sessions, parent, storageWorkspace, context.Workspace,
                    request, route.Model.Ref, context.Workspace.Config?.Mode ?? context.Agent.Mode, networkEnabled) : null;
                var session = reusable?.Session ?? (createdSession = sessions.Create(storageWorkspace, networkEnabled: networkEnabled,
                    parentSessionId: parent));
                var parentSession = request.InheritContext && !string.IsNullOrWhiteSpace(context.SessionId)
                    ? sessions.Load(storageWorkspace, context.SessionId) : null;
                var inheritedContext = SubAgentContextBuilder.Build(parentSession?.Messages ?? [], request.Task, request.Context);
                if (!automatic && inheritedContext is not null) sessions.Append(session, ChatMessage.User(inheritedContext));
                var runInput = automatic && inheritedContext is not null
                    ? request.Task + "\n\n" + inheritedContext
                    : request.Task;
                if (request.Isolated)
                    await taskServices.Worktrees.CreateAsync(context.Workspace.Root, session.Header.Id, ct: startupToken).ConfigureAwait(false);
                var id = reusable?.Record["id"]!.GetValue<string>() ?? Guid.NewGuid().ToString("N");
                var record = reusable?.Record ?? new JsonObject
                {
                    ["id"] = id, ["sessionId"] = session.Header.Id, ["workspace"] = storageWorkspace.Root,
                    ["sessionWorkspace"] = storageWorkspace.Root, ["sessionGlobal"] = storageWorkspace.IsGlobal,
                    ["executionWorkspace"] = context.Workspace.Root,
                    ["role"] = request.Role, ["name"] = request.Name, ["model"] = route.Model.Ref,
                    ["ultra"] = ultra, ["pinnedModel"] = route.PinModel,
                    ["mode"] = context.Workspace.Config?.Mode ?? context.Agent.Mode,
                    ["networkEnabled"] = networkEnabled,
                };
                var previousRunId = reusable?.Record["runId"]?.GetValue<string>();
                var correlation = RunCorrelation.Create(context);
                correlation.Write(record, request.Task);
                // Capture the small immutable permission/configuration context; no child depends on its parent's DI lifetime.
                return new SubAgentTaskManager.StartPlan(record, async (steering, token) =>
                {
                    var result = await RunSessionAsync(request, context, session, id, synchronous, token, steering, route, correlation, runInput).ConfigureAwait(false);
                    return new AgentTurnResult(result.Output, token.IsCancellationRequested, result.Error)
                    {
                        InvokedModelRef = result.ModelRef,
                    };
                }, previousRunId);
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            if (createdSession is not null)
                try { sessions.Delete(storageWorkspace, createdSession.Header.Id); } catch { }
            throw;
        }
    }

    private (JsonObject Record, AgentSession Session)? FindAutomaticWorker(SessionStore sessions, string parent,
        WorkspaceInfo storageWorkspace, WorkspaceInfo workspace, SubAgentTaskRequest request, string modelRef,
        string? mode, bool networkEnabled)
    {
        var storageKey = SeekClawDatabase.PathKey(storageWorkspace.Root);
        var executionKey = SeekClawDatabase.PathKey(workspace.Root);
        var permissionMode = AgentModeExtensions.Parse(mode);
        var busy = false;
        foreach (var record in taskServices!.SubAgents.ListRecords(parent))
        {
            if (record["batchId"]?.GetValue<string>()?.StartsWith(Agent.UltraToolBatchPrefix, StringComparison.Ordinal) != true
                || record["runId"]?.GetValue<string>() is null
                || record["role"]?.GetValue<string>() != request.Role
                || record["name"]?.GetValue<string>() != request.Name
                || !string.Equals(record["model"]?.GetValue<string>(), modelRef, StringComparison.OrdinalIgnoreCase)
                || record["pinnedModel"]?.GetValue<bool>() != true
                || record["networkEnabled"]?.GetValue<bool>() != networkEnabled
                || record["sessionGlobal"]?.GetValue<bool>() != storageWorkspace.IsGlobal
                || AgentModeExtensions.Parse(record["mode"]?.GetValue<string>()) != permissionMode
                || record["workspace"]?.GetValue<string>() is not { } storedRoot || SeekClawDatabase.PathKey(storedRoot) != storageKey
                || record["executionWorkspace"]?.GetValue<string>() is not { } executionRoot || SeekClawDatabase.PathKey(executionRoot) != executionKey
                || record["sessionId"]?.GetValue<string>() is not { } sessionId)
                continue;
            if (record["status"]?.GetValue<string>() == "running" && ProcessIdentity.IsAlive(record))
            {
                busy = true;
                continue;
            }
            if (sessions.Load(storageWorkspace, sessionId) is { Header.Archived: false } session
                && session.Header.ParentSessionId == parent && session.Header.NetworkEnabled == networkEnabled)
                return (record, session);
        }
        if (busy) throw new SubAgentBusyException("The automatic Ultra worker is already running.");
        return null;
    }

    public async Task<System.Text.Json.Nodes.JsonObject> SendAsync(string id, string instruction, ToolContext context,
        CancellationToken ct, string? modelOverride = null)
    {
        if (taskServices is null) throw new InvalidOperationException("Persistent sub-agent services are unavailable.");
        if (context.SubAgentDepth >= 1) throw new InvalidOperationException("Sub-agents cannot control sibling tasks.");
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);
        var record = taskServices.SubAgents.Get(Parent(context), id);
        var storageWorkspace = context.SessionWorkspace ?? context.Workspace;
        var legacy = record["executionWorkspace"] is null;
        var storedRoot = record["workspace"]!.GetValue<string>();
        if (!string.Equals(
                SeekClawDatabase.PathKey(storedRoot), SeekClawDatabase.PathKey(storageWorkspace.Root), StringComparison.Ordinal)
            && !(legacy && string.Equals(SeekClawDatabase.PathKey(storedRoot), SeekClawDatabase.PathKey(context.Workspace.Root), StringComparison.Ordinal)))
            throw new InvalidOperationException("Sub-agent workspace changed; return to the original workspace before resuming.");
        // Older versions stored children directly under the effective worktree.
        // Keep that scope readable instead of duplicating or moving their history.
        if (legacy && SeekClawDatabase.PathKey(storedRoot) != SeekClawDatabase.PathKey(storageWorkspace.Root))
            storageWorkspace = context.Workspace;
        var parent = Parent(context);
        SubAgentModelRouting.Route route;
        bool ultra;
        while (true)
        {
            record = taskServices.SubAgents.Get(parent, id);
            ultra = context.ReasoningSelection == ReasoningLevel.Ultra || record["ultra"]?.GetValue<bool>() == true;
            var currentModel = record["model"]?.GetValue<string>();
            route = ResolveRoute(context, modelOverride ?? currentModel, ultra);
            if (record["status"]?.GetValue<string>() != "running") break;
            var runningMode = AgentModeExtensions.Parse(record["mode"]?.GetValue<string>());
            if (context.Mode.RequiresProcessIsolation()
                && (!runningMode.RequiresProcessIsolation() || context.Mode == AgentMode.Manual && runningMode == AgentMode.Guardrail))
                throw new InvalidOperationException("This running sub-agent has broader permissions. Stop it before resuming it in the current approval mode.");

            // Guidance cannot change a live route. Finish its current work before starting a
            // re-routed continuation, including when Ultra requires pinning a previously unpinned child.
            var sameModel = string.Equals(currentModel, route.Model.Ref, StringComparison.OrdinalIgnoreCase);
            var legacySteering = currentModel is null && modelOverride is null && !ultra;
            if (legacySteering || (sameModel && (!route.PinModel || record["pinnedModel"]?.GetValue<bool>() == true)))
            {
                var queued = await taskServices.SubAgents.TrySteerAsync(parent, id, instruction, ct).ConfigureAwait(false);
                if (queued is not null) return queued;
            }
            else
            {
                await taskServices.SubAgents.WaitForCurrentRunAsync(parent, id, ct).ConfigureAwait(false);
            }
        }
        // A route change may have waited for the previous run. Reserve only after it
        // has finished, using the provider of the newly validated route.
        return await taskServices.SubAgents.StartAsync(parent, route.Model.Provider.Id, ultra, _ =>
        {
            var session = new SessionStore(taskServices.Database).Load(storageWorkspace, record["sessionId"]!.GetValue<string>())
                ?? throw new InvalidOperationException("Sub-agent session is missing.");
            var request = new SubAgentTaskRequest(
                record["role"]!.GetValue<string>(),
                instruction,
                route.Model.Ref,
                Name: record["name"]?.GetValue<string>());
            // Preserve the original ceiling if the parent has gained broader permissions since spawning.
            var mode = AgentModeExtensions.Parse(record["mode"]?.GetValue<string>());
            var current = AgentModeExtensions.Parse(context.Workspace.Config?.Mode ?? context.Agent.Mode);
            var limitedMode = mode.IsReadOnly() ? mode : current.IsReadOnly() ? current
                : mode == AgentMode.Manual || current == AgentMode.Manual ? AgentMode.Manual
                : mode == AgentMode.Guardrail || current == AgentMode.Guardrail ? AgentMode.Guardrail
                : mode == AgentMode.Edit || current == AgentMode.Edit ? AgentMode.Edit
                : mode == AgentMode.Auto || current == AgentMode.Auto ? AgentMode.Auto : current;
            var config = CloneConfig(context.Workspace.Config);
            config.Mode = limitedMode.ToModeString();
            var workspace = new WorkspaceInfo { Root = record["executionWorkspace"]?.GetValue<string>() ?? storedRoot,
                ProjectKinds = context.Workspace.ProjectKinds, Config = config,
                IsGlobal = context.Workspace.IsGlobal,
                ConfigurationRoot = context.Workspace.ConfigurationRoot ?? (context.SessionWorkspace ?? context.Workspace).Root,
                ProjectStateDirectory = context.Workspace.ProjectStateDirectory ?? (context.SessionWorkspace ?? context.Workspace).SeekClawDir };
            var limitedContext = new ToolContext { Workspace = workspace, Events = context.Events, Agent = context.Agent,
                SessionId = context.SessionId, Owner = context.Owner, Coordinator = context.Coordinator,
                SessionWorkspace = storageWorkspace, NetworkEnabled = context.NetworkEnabled && (record["networkEnabled"]?.GetValue<bool>() ?? false),
                ApprovalGate = context.ApprovalGate, SubAgentDepth = context.SubAgentDepth,
                CanReadSession = context.CanReadSession,
                InvokedModel = context.InvokedModel, ReasoningSelection = context.ReasoningSelection };
            session.Header.NetworkEnabled &= record["networkEnabled"]?.GetValue<bool>() ?? false;
            record["model"] = route.Model.Ref;
            record["ultra"] = ultra;
            record["pinnedModel"] = route.PinModel;
            var correlation = RunCorrelation.Create(context);
            correlation.Write(record, request.Task);
            var plan = new SubAgentTaskManager.StartPlan(record, async (steering, token) =>
            {
                var result = await RunSessionAsync(request, limitedContext, session, id, synchronous: false, token, steering, route, correlation).ConfigureAwait(false);
                return new AgentTurnResult(result.Output, token.IsCancellationRequested, result.Error)
                {
                    InvokedModelRef = result.ModelRef,
                };
            });
            return Task.FromResult(plan);
        }, ct).ConfigureAwait(false);
    }

    private SubAgentModelRouting.Route ResolveRoute(ToolContext context, string? requested, bool ultra)
    {
        var settings = configStore ?? new ConfigStore();
        var models = new ModelRegistry(settings);
        var primary = context.InvokedModel ?? providerManager?.ResolveActive(context.Workspace.Config);
        if (primary is null)
        {
            var workspace = context.Workspace.Config;
            var providerId = workspace?.Provider ?? settings.Config.Provider;
            var modelId = workspace?.Model ?? settings.Config.Model;
            var reference = modelId is not null && !string.IsNullOrWhiteSpace(providerId)
                && !modelId.StartsWith(providerId + "/", StringComparison.OrdinalIgnoreCase)
                    ? $"{providerId}/{modelId}" : modelId;
            primary = reference is not null && models.Resolve(reference) is { Provider.Enabled: true } configured
                ? configured
                : models.All().FirstOrDefault();
        }
        if (primary is null) throw new InvalidOperationException("No active model is available for the sub-agent.");
        return SubAgentModelRouting.Resolve(models, primary, requested, ultra, circuitBreaker);
    }

    private sealed record RunCorrelation(string? BatchId, string? SourceToolId, string RunId)
    {
        internal static RunCorrelation Create(ToolContext context)
        {
            var sourceToolId = string.IsNullOrWhiteSpace(context.CallId) ? null : context.CallId;
            return new(context.ToolBatchId, sourceToolId, sourceToolId ?? Guid.NewGuid().ToString("N"));
        }

        internal void Write(JsonObject record, string task)
        {
            record["batchId"] = BatchId;
            record["sourceToolId"] = SourceToolId;
            record["runId"] = RunId;
            record["task"] = task;
        }
    }

    private async Task<SubAgentTaskResult> RunSessionAsync(SubAgentTaskRequest request, ToolContext context,
        AgentSession? savedSession, string? persistentId, bool synchronous, CancellationToken ct,
        AgentSteeringQueue? steering = null, SubAgentModelRouting.Route? route = null, RunCorrelation? correlation = null,
        string? runInput = null)
    {
        if (context.SubAgentDepth >= 1)
        {
            return new SubAgentTaskResult(false, "", "Sub-agents cannot invoke further sub-agents (maximum delegation depth reached).");
        }

        var def = registry.Resolve(request.Role);
        if (def is null)
        {
            var valid = string.Join(", ", registry.All.Select(r => $"'{r.Role}'"));
            return new SubAgentTaskResult(false, "", $"Unknown sub-agent role '{request.Role}'. Supported roles: {valid}.");
        }

        var subAgentId = persistentId ?? Guid.NewGuid().ToString("N")[..8];
        var childOwner = $"{context.Owner}/subagent-{subAgentId}";
        var coordinator = context.Coordinator ?? fileLocks;
        var stopwatch = Stopwatch.StartNew();
        string? invokedModelRef = null;
        string? streamedModelRef = null;
        var childSessionId = savedSession?.Header.Id;
        correlation ??= RunCorrelation.Create(context);

        void Publish(SubAgentActivityEvent activity)
        {
            activity = activity with
            {
                BatchId = correlation.BatchId,
                SourceToolId = correlation.SourceToolId,
                RunId = correlation.RunId,
                Detached = !synchronous,
            };
            context.Events.Publish(activity);
            if (!synchronous) taskServices?.SubAgents.PublishDetached(Parent(context), activity);
        }

        void Complete(bool success, string summary, bool cancelled = false, string? output = null) =>
            Publish(new SubAgentCompletedEvent(subAgentId, def.Role, success, summary, stopwatch.Elapsed, request.Name)
            {
                ChildSessionId = childSessionId,
                ModelRef = invokedModelRef ?? streamedModelRef,
                Output = OutputPreview(output),
                Cancelled = cancelled,
            });

        try
        {
            var ultra = context.ReasoningSelection == ReasoningLevel.Ultra;
            route ??= ResolveRoute(context, request.ModelOverride ?? (ultra ? null : def.DefaultModelOverride), ultra);
            var childScope = new SubAgentScope(context.SubAgentDepth + 1, subAgentId, def.Role)
            {
                PinnedModel = route.PinModel ? route.Model : null,
                PrimaryModelRef = route.PrimaryModelRef,
                CanReadSession = context.CanReadSession,
            };
            await using var isolatedRuntime = SeekClawRuntime.CreateIsolated(
                context.Workspace,
                coordinator,
                childOwner,
                childScope,
                services =>
                {
                    services.AddSingleton(httpFactory);
                    services.AddSingleton(circuitBreaker);
                    taskServices?.ShareWith(services);
                    if (configStore is not null) services.AddSingleton<IConfigStore>(new TaskConfigStore(configStore));
                    if (clientFactory is not null)
                    {
                        services.AddSingleton(clientFactory);
                    }
                    if (context.ApprovalGate is not null)
                    {
                        services.AddSingleton(context.ApprovalGate);
                    }
                    if (savedSession is null) services.AddSingleton<ISessionStore>(new InMemorySessionStore());
                });

            await isolatedRuntime.Mcp.PrepareAsync(context.Workspace, ct).ConfigureAwait(false);

            // Filter after MCP registration, so role restrictions cover remote tools too.
            var allowMcpDiscovery = def.AllowedTools?.Any(name => name.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase)) == true;
            isolatedRuntime.Tools.RetainOnly(tool =>
            {
                if (tool.Name is "invoke_subagent" or "subagent")
                    return false;
                if (!def.AllowMutating && tool.Mutating)
                    return false;
                if (def.AllowedTools is { Count: > 0 } && !def.AllowedTools.Contains(tool.Name)
                    && !(allowMcpDiscovery && tool.Name == "tool_search"))
                    return false;
                return true;
            });

            // 2. Configure system prompt, mode, and max steps
            isolatedRuntime.ConfigStore.Config.Agent.SystemPrompt = def.PromptKey;
            isolatedRuntime.ConfigStore.Config.Agent.MaxSteps = def.MaxSteps;
            var parentMode = AgentModeExtensions.Parse(context.Workspace.Config?.Mode ?? context.Agent.Mode);
            isolatedRuntime.ConfigStore.Config.Agent.Mode = def.AllowMutating
                ? parentMode.ToModeString()
                : parentMode.RequiresProcessIsolation() ? "manual" : "readonly";
            isolatedRuntime.ConfigStore.Config.Agent.AutoVerify = false;
            // Workspace overrides must not replace the specialist prompt or raise its permission ceiling.
            var childConfig = CloneConfig(context.Workspace.Config);
            childConfig.Mode = isolatedRuntime.ConfigStore.Config.Agent.Mode;
            childConfig.SystemPrompt = def.PromptKey; childConfig.AutoVerify = false;
            var childWorkspace = new WorkspaceInfo { Root = context.Workspace.Root,
                ProjectKinds = context.Workspace.ProjectKinds, Config = childConfig, IsGlobal = context.Workspace.IsGlobal,
                ConfigurationRoot = context.Workspace.ConfigurationRoot, ProjectStateDirectory = context.Workspace.ProjectStateDirectory };

            isolatedRuntime.ConfigStore.Config.Provider = route.Model.Provider.Id;
            isolatedRuntime.ConfigStore.Config.Model = route.Model.Ref;
            childConfig.Provider = route.Model.Provider.Id;
            childConfig.Model = route.Model.Ref;

            var session = savedSession ?? isolatedRuntime.Sessions.Create(
                childWorkspace,
                networkEnabled: context.NetworkEnabled && context.Agent.NetworkEnabled);
            if (savedSession is null && SubAgentContextBuilder.Build([], request.Task, request.Context) is { } background)
                isolatedRuntime.Sessions.Append(session, ChatMessage.User(background));

            childSessionId = session.Header.Id;
            Publish(new SubAgentStartedEvent(subAgentId, def.Role, request.Task, route.Model.Ref, childSessionId, request.Name));

            void Progress(string status, string? detail = null, string? kind = null, string? delta = null,
                string? modelRef = null, SubAgentToolActivity? tool = null) =>
                Publish(new SubAgentProgressEvent(subAgentId, def.Role, status, detail, kind, delta, childSessionId, request.Name)
                {
                    ModelRef = modelRef,
                    Tool = tool,
                });

            // 4. Forward events from isolated runtime to parent event bus for live UI updates
            using var childSubscription = isolatedRuntime.Events.Subscribe();
            var forwardTask = Task.Run(async () =>
            {
                var activeTools = new Dictionary<string, SubAgentToolActivity>(StringComparer.Ordinal);
                try
                {
                    await foreach (var evt in childSubscription.Reader.ReadAllAsync().ConfigureAwait(false))
                    {
                        switch (evt)
                        {
                            case ModelInvocationStartedEvent model:
                                streamedModelRef = $"{model.ProviderId}/{model.ModelId}";
                                Progress("Thinking", kind: "model", delta: streamedModelRef, modelRef: streamedModelRef);
                                break;
                            case AssistantTextDeltaEvent text:
                                Progress("Responding", kind: "text", delta: text.Delta);
                                break;
                            case ThinkingDeltaEvent thinking:
                                Progress("Thinking", kind: "thinking", delta: thinking.Delta);
                                break;
                            case AssistantStreamResetEvent reset:
                                Progress("Retrying", kind: "stream_reset", delta: reset.ModelRef);
                                break;
                            case AssistantMessageCompletedEvent message:
                                Progress("Responding", kind: "message_done", delta: message.Text);
                                break;
                            case UserSteerEvent guidance:
                                Progress("Guidance received", kind: "guidance", delta: guidance.Instruction);
                                break;
                            case ToolCallStartedEvent tool:
                                var started = new SubAgentToolActivity(tool.CallId, tool.ToolName, tool.ArgumentSummary,
                                    tool.ArgumentsJson, null, "running");
                                activeTools[tool.CallId] = started;
                                Progress($"Using {tool.ToolName}", tool.ArgumentSummary, "tool_start", tool: started);
                                break;
                            case ToolCallProgressEvent tool:
                                if (activeTools.TryGetValue(tool.CallId, out var running))
                                    Progress($"Using {running.Name}", tool.Message, "tool_progress", tool: running);
                                break;
                            case ToolCallCompletedEvent tool:
                                activeTools.Remove(tool.CallId, out var pending);
                                var completed = new SubAgentToolActivity(tool.CallId, tool.ToolName,
                                    pending?.Detail ?? tool.ResultSummary, pending?.Input, tool.Output,
                                    tool.Success ? "done" : "error", pending?.FilePath, pending?.Diff);
                                Progress($"Used {tool.ToolName}", tool.ResultSummary, "tool_done", tool: completed);
                                break;
                            case StatusEvent status:
                                Progress(status.Status, status.Detail);
                                break;
                            case WorkflowEvent wf:
                                Progress(wf.Label, wf.Detail);
                                break;
                            case FileDiffEvent diff:
                                var changed = activeTools.GetValueOrDefault(diff.CallId)
                                    ?? new SubAgentToolActivity(diff.CallId, null, null, null, null, "running");
                                changed = changed with { FilePath = diff.FilePath, Diff = diff.UnifiedDiff };
                                activeTools[diff.CallId] = changed;
                                Progress("Edited file", diff.FilePath, "file_diff", tool: changed);
                                break;
                            case UsageRecordedEvent usage:
                                context.Events.Publish(usage);
                                break;
                        }
                    }
                }
                catch (OperationCanceledException) { }
            });

            // 5. Create in-memory session and execute turn. The forwarding task must be
            // stopped in every path, including unexpected exceptions, or it keeps the
            // isolated event subscription and its parent callback alive after cancellation.
            AgentTurnResult turnResult;
            try
            {
                turnResult = await isolatedRuntime.Agent.RunTurnAsync(
                    session,
                    childWorkspace,
                    runInput ?? request.Task,
                    ct,
                    steering: steering,
                    turnRequestId: synchronous ? context.TurnRequestId : null,
                    sessionStorageWorkspace: context.SessionWorkspace ?? context.Workspace,
                    subAgentRunId: correlation.RunId).ConfigureAwait(false);
                invokedModelRef = turnResult.InvokedModelRef;
                if (turnResult.Maintenance is { } maintenance) await maintenance.ConfigureAwait(false);
            }
            finally
            {
                // A transport failure or cancellation can end a turn before its
                // next boundary. Retain accepted guidance for a later resume rather
                // than silently dropping it; the task still keeps its failure status.
                try
                {
                    steering?.Complete();
                    foreach (var message in steering?.Drain() ?? [])
                    {
                        isolatedRuntime.Sessions.Append(session, message);
                        Progress("Guidance retained", kind: "guidance", delta: message.Text);
                    }
                }
                finally
                {
                    childSubscription.Dispose();
                    try { await forwardTask.ConfigureAwait(false); } catch { }
                }
            }

            stopwatch.Stop();

            if (turnResult.Cancelled)
            {
                Complete(false, "Sub-agent was cancelled", cancelled: true, output: turnResult.Text);
                return new SubAgentTaskResult(false, "", "Sub-agent execution was cancelled.", stopwatch.Elapsed) { ModelRef = invokedModelRef };
            }

            if (turnResult.Error is not null)
            {
                Complete(false, turnResult.Error, output: turnResult.Text);
                return new SubAgentTaskResult(false, "", turnResult.Error, stopwatch.Elapsed) { ModelRef = invokedModelRef };
            }

            var output = string.IsNullOrWhiteSpace(turnResult.Text)
                ? $"Sub-agent [{def.Role}] completed the task."
                : turnResult.Text;

            Complete(true, $"Completed in {stopwatch.Elapsed.TotalSeconds:0.1}s", output: turnResult.Text);

            return new SubAgentTaskResult(true, output, null, stopwatch.Elapsed) { ModelRef = invokedModelRef };
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            Complete(false, "Sub-agent was cancelled", cancelled: true);
            return new SubAgentTaskResult(false, "", "Sub-agent execution was cancelled.", stopwatch.Elapsed) { ModelRef = invokedModelRef };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            Complete(false, ex.Message);
            return new SubAgentTaskResult(false, "", $"Sub-agent error: {ex.Message}", stopwatch.Elapsed) { ModelRef = invokedModelRef };
        }
        finally
        {
            coordinator.ReleaseAll(childOwner);
        }
    }

    private static string? OutputPreview(string? output)
    {
        const int limit = 8_192;
        if (string.IsNullOrWhiteSpace(output)) return null;
        if (output.Length <= limit) return output;
        var end = char.IsHighSurrogate(output[limit - 2]) ? limit - 2 : limit - 1;
        return output[..end] + "…";
    }

    private static WorkspaceConfig CloneConfig(WorkspaceConfig? config) => config is null ? new WorkspaceConfig()
        : System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(config, SeekClawJsonContext.Default.WorkspaceConfig),
            SeekClawJsonContext.Default.WorkspaceConfig)!;
}
