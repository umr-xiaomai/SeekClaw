using System.Diagnostics;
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
            var task = await StartCoreAsync(request, context, synchronous: true, ct).ConfigureAwait(false);
            var id = task["id"]!.GetValue<string>();
            try
            {
                while (task["status"]?.GetValue<string>() == "running")
                {
                    if (ct.IsCancellationRequested)
                    {
                        await taskServices.SubAgents.CancelAsync(Parent(context), id, CancellationToken.None).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                    }
                    task = await taskServices.SubAgents.WaitAsync(Parent(context), id, 1000, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await taskServices.SubAgents.CancelAsync(Parent(context), id, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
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
        var definition = registry.Resolve(request.Role) ?? throw new ArgumentException("Unknown sub-agent role.");
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Task);
        var ultra = context.ReasoningSelection == ReasoningLevel.Ultra;
        var route = ResolveRoute(context, request.ModelOverride ?? (ultra ? null : definition.DefaultModelOverride), ultra);
        var sessions = new SessionStore(taskServices.Database);
        var storageWorkspace = context.SessionWorkspace ?? context.Workspace;
        var session = sessions.Create(storageWorkspace, networkEnabled: context.NetworkEnabled && context.Agent.NetworkEnabled,
            parentSessionId: Parent(context));
        var id = Guid.NewGuid().ToString("N");
        try
        {
            var parent = request.InheritContext && !string.IsNullOrWhiteSpace(context.SessionId)
                ? sessions.Load(context.SessionWorkspace ?? context.Workspace, context.SessionId) : null;
            var inheritedContext = SubAgentContextBuilder.Build(parent?.Messages ?? [], request.Task, request.Context);
            if (inheritedContext is not null) sessions.Append(session, ChatMessage.User(inheritedContext));
            if (request.Isolated)
                await taskServices.Worktrees.CreateAsync(context.Workspace.Root, session.Header.Id, ct: ct).ConfigureAwait(false);
            var record = new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = id, ["sessionId"] = session.Header.Id, ["workspace"] = storageWorkspace.Root,
                ["sessionWorkspace"] = storageWorkspace.Root, ["sessionGlobal"] = storageWorkspace.IsGlobal,
                ["executionWorkspace"] = context.Workspace.Root,
                ["role"] = request.Role, ["name"] = request.Name, ["model"] = route.Model.Ref,
                ["ultra"] = ultra, ["pinnedModel"] = route.PinModel,
                ["mode"] = context.Workspace.Config?.Mode ?? context.Agent.Mode,
                ["networkEnabled"] = context.NetworkEnabled && context.Agent.NetworkEnabled,
            };
            // Capture the small immutable permission/configuration context; no child depends on its parent's DI lifetime.
            return await taskServices.SubAgents.StartAsync(Parent(context), record, async (steering, token) =>
            {
                var result = await RunSessionAsync(request, context, session, id, synchronous, token, steering, route).ConfigureAwait(false);
                return new AgentTurnResult(result.Output, token.IsCancellationRequested, result.Error)
                {
                    InvokedModelRef = result.ModelRef,
                };
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            try { sessions.Delete(storageWorkspace, session.Header.Id); } catch { }
            throw;
        }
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
            : mode == AgentMode.Edit || current == AgentMode.Edit ? AgentMode.Edit : current;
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
            InvokedModel = context.InvokedModel, ReasoningSelection = context.ReasoningSelection };
        session.Header.NetworkEnabled &= record["networkEnabled"]?.GetValue<bool>() ?? false;
        record["model"] = route.Model.Ref;
        record["ultra"] = ultra;
        record["pinnedModel"] = route.PinModel;
        return await taskServices.SubAgents.StartAsync(parent, record, async (steering, token) =>
        {
            var result = await RunSessionAsync(request, limitedContext, session, id, synchronous: false, token, steering, route).ConfigureAwait(false);
            return new AgentTurnResult(result.Output, token.IsCancellationRequested, result.Error)
            {
                InvokedModelRef = result.ModelRef,
            };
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

    private async Task<SubAgentTaskResult> RunSessionAsync(SubAgentTaskRequest request, ToolContext context,
        AgentSession? savedSession, string? persistentId, bool synchronous, CancellationToken ct,
        AgentSteeringQueue? steering = null, SubAgentModelRouting.Route? route = null)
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

        try
        {
            var ultra = context.ReasoningSelection == ReasoningLevel.Ultra;
            route ??= ResolveRoute(context, request.ModelOverride ?? (ultra ? null : def.DefaultModelOverride), ultra);
            var childScope = new SubAgentScope(context.SubAgentDepth + 1, subAgentId, def.Role)
            {
                PinnedModel = route.PinModel ? route.Model : null,
                PrimaryModelRef = route.PrimaryModelRef,
            };
            context.Events.Publish(new SubAgentStartedEvent(
                subAgentId, def.Role, request.Task, route.Model.Ref, savedSession?.Header.Id, request.Name));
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
                : "readonly";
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

            // Keep child streams under the parent's routing envelope. Consumers can
            // inspect the child without mixing its tokens into the parent's answer.
            void Progress(string status, string? detail = null, string? kind = null, string? delta = null) =>
                context.Events.Publish(new SubAgentProgressEvent(
                    subAgentId, def.Role, status, detail, kind, delta, session.Header.Id, request.Name));

            // 4. Forward events from isolated runtime to parent event bus for live UI updates
            using var childSubscription = isolatedRuntime.Events.Subscribe();
            using var forwardCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var forwardTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var evt in childSubscription.Reader.ReadAllAsync(forwardCts.Token).ConfigureAwait(false))
                    {
                        switch (evt)
                        {
                            case ModelInvocationStartedEvent model:
                                Progress("Thinking", kind: "model", delta: $"{model.ProviderId}/{model.ModelId}");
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
                                Progress($"Using {tool.ToolName}", tool.ArgumentSummary, "tool_start");
                                break;
                            case ToolCallCompletedEvent tool:
                                Progress($"Used {tool.ToolName}", tool.ResultSummary, "tool_done");
                                break;
                            case StatusEvent status:
                                Progress(status.Status, status.Detail);
                                break;
                            case WorkflowEvent wf:
                                Progress(wf.Label, wf.Detail);
                                break;
                            case FileDiffEvent diff:
                                context.Events.Publish(diff);
                                break;
                            case UsageRecordedEvent usage:
                                context.Events.Publish(usage);
                                break;
                        }
                    }
                }
                catch (OperationCanceledException) { }
            }, forwardCts.Token);

            // 5. Create in-memory session and execute turn. The forwarding task must be
            // stopped in every path, including unexpected exceptions, or it keeps the
            // isolated event subscription and its parent callback alive after cancellation.
            AgentTurnResult turnResult;
            try
            {
                turnResult = await isolatedRuntime.Agent.RunTurnAsync(
                    session,
                    childWorkspace,
                    request.Task,
                    ct,
                    steering: steering,
                    turnRequestId: synchronous ? context.TurnRequestId : null,
                    sessionStorageWorkspace: context.SessionWorkspace ?? context.Workspace).ConfigureAwait(false);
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
                    // Drain terminal deltas before publishing completion. Cancellation
                    // still interrupts the reader through the linked token.
                    childSubscription.Dispose();
                    try { await forwardTask.ConfigureAwait(false); } catch { }
                }
            }

            stopwatch.Stop();

            if (turnResult.Cancelled)
            {
                context.Events.Publish(new SubAgentCompletedEvent(
                    subAgentId, def.Role, false, "Sub-agent was cancelled", stopwatch.Elapsed, request.Name));
                return new SubAgentTaskResult(false, "", "Sub-agent execution was cancelled.", stopwatch.Elapsed) { ModelRef = invokedModelRef };
            }

            if (turnResult.Error is not null)
            {
                context.Events.Publish(new SubAgentCompletedEvent(
                    subAgentId, def.Role, false, turnResult.Error, stopwatch.Elapsed, request.Name));
                return new SubAgentTaskResult(false, "", turnResult.Error, stopwatch.Elapsed) { ModelRef = invokedModelRef };
            }

            var output = string.IsNullOrWhiteSpace(turnResult.Text)
                ? $"Sub-agent [{def.Role}] completed the task."
                : turnResult.Text;

            context.Events.Publish(new SubAgentCompletedEvent(
                subAgentId, def.Role, true, $"Completed in {stopwatch.Elapsed.TotalSeconds:0.1}s", stopwatch.Elapsed, request.Name));

            return new SubAgentTaskResult(true, output, null, stopwatch.Elapsed) { ModelRef = invokedModelRef };
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            context.Events.Publish(new SubAgentCompletedEvent(
                subAgentId, def.Role, false, "Sub-agent was cancelled", stopwatch.Elapsed, request.Name));
            return new SubAgentTaskResult(false, "", "Sub-agent execution was cancelled.", stopwatch.Elapsed) { ModelRef = invokedModelRef };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            context.Events.Publish(new SubAgentCompletedEvent(
                subAgentId, def.Role, false, ex.Message, stopwatch.Elapsed, request.Name));
            return new SubAgentTaskResult(false, "", $"Sub-agent error: {ex.Message}", stopwatch.Elapsed) { ModelRef = invokedModelRef };
        }
        finally
        {
            coordinator.ReleaseAll(childOwner);
        }
    }

    private static WorkspaceConfig CloneConfig(WorkspaceConfig? config) => config is null ? new WorkspaceConfig()
        : System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(config, SeekClawJsonContext.Default.WorkspaceConfig),
            SeekClawJsonContext.Default.WorkspaceConfig)!;
}
