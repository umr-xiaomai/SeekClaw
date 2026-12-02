using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Acp;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Daemon;

public sealed partial class DaemonServer
{
    private sealed record AcpProbe(string? ConfiguredPath, string? ResolvedPath, string? Version, string? Detail);
    private readonly SemaphoreSlim _acpSettingsGate = new(1, 1);
    private volatile AcpProbe? _acpProbe;
    private readonly ConcurrentDictionary<ActiveTurn, byte> _acpTurns = new();
    private readonly SemaphoreSlim _acpDiscoveryGate = new(1, 1);
    private readonly ConcurrentDictionary<CancellationTokenSource, byte> _acpDiscoveries = new();

    internal Func<string?, CancellationToken, Task<(string? Path, string? Version)>>? AcpProbeOverride { get; set; }
    internal Func<string, string, Func<JsonElement, CancellationToken, Task>,
        Func<JsonElement, CancellationToken, Task<string?>>, AcpClient>? AcpClientOverride { get; set; }

    private JsonObject AcpStatusJson()
    {
        var status = BackendGate.ReadStatus();
        var path = status.Settings.ExecutablePath;
        var probe = _acpProbe;
        if (probe?.ConfiguredPath != path) probe = null;
        if (status.Settings.Enabled && (probe?.ResolvedPath is null ||
            (AcpProbeOverride is null && !File.Exists(probe.ResolvedPath))))
        {
            var resolved = AcpExecutable.Resolve(path);
            probe = new(path, resolved, null, resolved is null ? MissingAcpDetail : null);
        }
        return AcpStatusJson(status, path, probe);
    }

    private const string MissingAcpDetail = "Antigravity CLI was not found. Install agy or select its executable or directory.";

    private static JsonObject AcpStatusJson(ExecutionBackendStatus status, string? path, AcpProbe? probe) => new()
    {
        ["enabled"] = status.Settings.Enabled,
        ["available"] = probe?.ResolvedPath is not null,
        ["executablePath"] = path,
        ["resolvedExecutablePath"] = probe?.ResolvedPath,
        ["version"] = probe?.Version,
        ["switching"] = status.IsSwitching,
        ["detail"] = probe?.Detail,
    };

    private async Task<AcpProbe> ProbeAcpAsync(string? path, CancellationToken ct)
    {
        string? resolved;
        string? version;
        if (AcpProbeOverride is { } probe)
            (resolved, version) = await probe(path, ct).ConfigureAwait(false);
        else
        {
            resolved = AcpExecutable.Resolve(path);
            version = resolved is null ? null : await AcpExecutable.ProbeVersionAsync(resolved, Path.GetTempPath(), ct).ConfigureAwait(false);
        }
        var detail = resolved is null ? MissingAcpDetail
            : version is null ? "Antigravity CLI did not report a valid version." : null;
        return new(path, resolved, version, detail);
    }

    private static string? ReadAcpPath(JsonObject parameters)
    {
        if (parameters["executablePath"] is null) return null;
        if (TryGetString(parameters, "executablePath") is not { } path)
            throw new DaemonRequestException("executablePath must be a string or null.");
        path = path.Trim();
        if (path.Length == 0) return null;
        if (path.Contains('\0') || !Path.IsPathFullyQualified(path))
            throw new DaemonRequestException("Choose an absolute path to the Antigravity executable or directory.");
        return Path.GetFullPath(path);
    }

    private async Task<string> ExplicitProbeAcpAsync(JsonObject parameters, CancellationToken ct)
    {
        var status = BackendGate.ReadStatus();
        var path = parameters.ContainsKey("executablePath") ? ReadAcpPath(parameters) : status.Settings.ExecutablePath;
        var probe = await ProbeAcpAsync(path, ct).ConfigureAwait(false);
        status = BackendGate.ReadStatus();
        if (path == status.Settings.ExecutablePath) _acpProbe = probe;
        return AcpStatusJson(status, status.Settings.ExecutablePath, probe).ToJsonString();
    }

    private async Task<string> UpdateAcpAsync(JsonObject parameters, CancellationToken ct)
    {
        await _acpSettingsGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool? enabled = null;
            if (parameters.ContainsKey("enabled"))
            {
                if (parameters["enabled"] is not JsonValue value || !value.TryGetValue<bool>(out var requestedEnabled))
                    throw new DaemonRequestException("enabled must be a boolean.");
                enabled = requestedEnabled;
            }
            var changePath = parameters.ContainsKey("executablePath");
            var path = changePath ? ReadAcpPath(parameters) : null;
            AcpProbe? probe = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var updating = BackendGate.UpdateAsync(current => new(enabled ?? current.Enabled,
                changePath ? path : current.ExecutablePath), async (next, token) =>
            {
                if (!next.Enabled) return;
                probe = await ProbeAcpAsync(next.ExecutablePath, token).ConfigureAwait(false);
                if (probe.Version is null) throw new DaemonRequestException(probe.Detail ?? MissingAcpDetail);
            }, timeout.Token);
            try
            {
                var announced = false;
                while (!updating.IsCompleted)
                {
                    if (BackendGate.ReadStatus().IsSwitching)
                    {
                        // Disabling ACP also stops its in-flight turns. A stuck worker must not
                        // prevent the user from returning to SeekClaw indefinitely.
                        foreach (var discovery in _acpDiscoveries.Keys)
                        {
                            try { discovery.Cancel(); }
                            catch (ObjectDisposedException) { }
                        }
                        if (enabled == false)
                            foreach (var turn in _acpTurns.Keys) turn.TryCancel();
                        if (!announced)
                        {
                            announced = true;
                            await PublishAcpStatusAsync().ConfigureAwait(false);
                        }
                        if (enabled != false) break;
                    }
                    await Task.WhenAny(updating, Task.Delay(30, timeout.Token)).ConfigureAwait(false);
                }
                await updating.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_shutdown.IsCancellationRequested)
            {
                throw new DaemonRequestException("The previous backend is still running. Stop or finish active work and try again.");
            }
            finally
            {
                if (updating.IsCompletedSuccessfully && probe is not null) _acpProbe = probe;
                await PublishAcpStatusAsync().ConfigureAwait(false);
            }
            return AcpStatusJson().ToJsonString();
        }
        finally { _acpSettingsGate.Release(); }
    }

    private Task PublishAcpStatusAsync() => BroadcastAsync(0, "acp.changed", "", _shutdown.Token, AcpStatusJson());

    private const string AcpHistoryConfirmation = "Antigravity history changed or requires confirmation. Review the current history preview and send again.";
    private const string AcpHistoryConfirmationCode = "acp_history_confirmation_required";

    private async Task<string> PreviewAcpHistoryAsync(JsonObject parameters, CancellationToken ct)
    {
        var id = TryGetString(parameters, "sessionId");
        if (string.IsNullOrWhiteSpace(id)) throw new DaemonRequestException("params.sessionId is required.");
        using var lease = await BackendGate.EnterAcpAsync(ct).ConfigureAwait(false);
        var workspace = ResolveWorkspace(parameters);
        var session = AcpSessions.Load(workspace, id) ?? throw new DaemonRequestException("Conversation not found.");
        using var sessionLease = await TryAcquireAcpSessionAsync(session, ct).ConfigureAwait(false);
        using var worktreeLease = await AcquireAcpWorktreeAsync(workspace, session, ct).ConfigureAwait(false);
        session = AcpSessions.Load(workspace, id) ?? throw new DaemonRequestException("Conversation not found.");
        var cwd = ResolveAcpDirectory(workspace, session);
        var state = AcpSessions.ReadAcpResumeState(session);
        var selected = ReadAcpHistorySelection(parameters);
        var preview = BuildAcpHistory(session, cwd, state, selected);
        if (GetAcpReplayExpectation(session, cwd, state) is { } expected)
        {
            var replay = new AcpReplayBoundary();
            await using var client = (AcpClientOverride ?? AcpClient.Start)(ResolveAcpExecutable(lease.Settings), cwd,
                (update, _) => { replay.Observe(update); return Task.CompletedTask; }, (_, _) => Task.FromResult<string?>(null));
            await client.InitializeAsync(ct).ConfigureAwait(false);
            var restored = await VerifyInterruptedAcpTurnAsync(client, state.Interrupted!, replay, expected, ct).ConfigureAwait(false);
            if (restored is not null) preview = new(null, null);
        }
        var options = new JsonArray();
        if (preview.Required)
        {
            var throughId = CanUseAcpBinding(session, cwd, state) ? state.Binding!.ThroughMessageId : (long?)null;
            foreach (var option in AcpHistoryPreview.Options(session, throughId))
                options.Add((JsonNode)new JsonObject { ["messageId"] = option.MessageId, ["preview"] = option.Preview });
        }
        return new JsonObject
        {
            ["required"] = preview.Required, ["text"] = preview.Text, ["revision"] = preview.Revision, ["options"] = options,
        }.ToJsonString();
    }

    private SessionStore AcpSessions => _runtime.Sessions as SessionStore
        ?? throw new DaemonRequestException("Antigravity ACP requires persistent conversations.");

    private async Task<IDisposable> TryAcquireAcpSessionAsync(AgentSession session, CancellationToken ct) =>
        await _runtime.Turns.TryAcquireAsync(session.FilePath + "|" + session.Scope + "|" + session.Header.Id, ct).ConfigureAwait(false)
        ?? throw new DaemonRequestException("This conversation already has an active turn.");

    private async Task<IDisposable?> AcquireAcpWorktreeAsync(WorkspaceInfo workspace, AgentSession session, CancellationToken ct) =>
        workspace.IsGlobal || workspace.IsSsh ? null :
            await _runtime.Worktrees.AcquireExecutionAsync(workspace.Root, session.Header.Id, ct).ConfigureAwait(false);

    private static bool SameAcpDirectory(string left, string right) => string.Equals(left, right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool CanUseAcpBinding(AgentSession session, string cwd, AcpResumeState state) =>
        state is { Interrupted: null, BindingUnavailable: false, Binding: { } binding }
        && SameAcpDirectory(binding.WorkingDirectory, cwd) && session.MessageIds.Contains(binding.ThroughMessageId);

    private static AcpHistoryPreview BuildAcpHistory(AgentSession session, string cwd, AcpResumeState state, IReadOnlyList<long> selected)
    {
        var useBinding = CanUseAcpBinding(session, cwd, state);
        var reason = state.Interrupted is not null ? "The previous Antigravity turn was interrupted. Its remote history could not be verified."
            : state.Binding is not null && !useBinding ? "The previous Antigravity session is unavailable in this workspace."
            : null;
        return AcpHistoryPreview.Build(session, useBinding ? state.Binding!.ThroughMessageId : null, cwd, selected, reason, state.Interrupted);
    }

    private static IReadOnlyList<long> ReadAcpHistorySelection(JsonObject parameters)
    {
        if (parameters["acpHistoryMessageIds"] is null) return [];
        if (parameters["acpHistoryMessageIds"] is not JsonArray ids || ids.Count > 8)
            throw new DaemonRequestException("Select up to eight local history message IDs.");
        var result = new SortedSet<long>();
        foreach (var node in ids)
        {
            if (node is not JsonValue value || !value.TryGetValue<long>(out var id) || id <= 0)
                throw new DaemonRequestException("Selected history message IDs must be positive integers.");
            result.Add(id);
        }
        return result.ToArray();
    }

    private static string? GetAcpReplayExpectation(AgentSession session, string cwd, AcpResumeState state)
    {
        if (state.Interrupted is not { PartialMessageId: { } partialId, PromptDigest: { } promptDigest } interrupted
            || !SameAcpDirectory(interrupted.WorkingDirectory, cwd)
            || (state.BindingUnavailable && state.Binding?.RemoteId == interrupted.RemoteId)
            || session.MessageIds.Count < 2 || session.MessageIds[^1] != partialId
            || session.MessageIds[^2] != interrupted.UserMessageId || session.Messages[^1].Role != ChatRole.Assistant)
            return null;
        return AcpReplayBoundary.Add(promptDigest, "assistant", session.Messages[^1].Text);
    }

    private static async Task<JsonElement?> VerifyInterruptedAcpTurnAsync(AcpClient client, AcpInterruptedTurn interrupted,
        AcpReplayBoundary replay, string expected, CancellationToken ct)
    {
        if (!client.CanLoad) return null;
        try
        {
            var metadata = await client.LoadSessionAsync(interrupted.RemoteId, ct).ConfigureAwait(false);
            return replay.Finish() == expected ? metadata : null;
        }
        catch (AcpException ex) when (IsAcpRestoreRejected(ex)) { return null; }
    }

    private static bool IsAcpRestoreRejected(AcpException exception) => exception.Kind == AcpError.SessionNotFound
        || exception is { Kind: AcpError.Protocol, RpcCode: null or -32601 };

    private string ResolveAcpDirectory(WorkspaceInfo workspace, AgentSession session) =>
        ResolveAcpDirectory(workspace, session.Header.Id);

    private string ResolveAcpDirectory(WorkspaceInfo workspace, string sessionId)
    {
        if (workspace.IsSsh) throw new DaemonRequestException("Antigravity ACP only supports local workspaces. Open a local project or a no-project chat.");
        string path;
        if (workspace.IsGlobal)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) throw new DaemonRequestException("No local ACP workspace is available. Select a local project.");
            path = Path.Combine(local, "SeekClaw", "AntigravityWorkspaces", sessionId);
        }
        else
        {
            if (SeekClawPaths.IsForbiddenProjectPath(workspace.Root))
                throw new DaemonRequestException("The SeekClaw state or user profile cannot be used as an Antigravity workspace.");
            path = _runtime.Worktrees.Resolve(workspace, sessionId).WorkingDirectory;
        }
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (SeekClawPaths.IsForbiddenProjectPath(path) || (!workspace.IsGlobal && !Directory.Exists(path)))
            throw new DaemonRequestException("The selected local Antigravity workspace is unavailable.");
        return path;
    }

    private string ResolveAcpExecutable(ExecutionBackendSettings settings)
    {
        var executable = AcpClientOverride is not null ? _acpProbe?.ResolvedPath
            : AcpExecutable.Resolve(settings.ExecutablePath);
        return !string.IsNullOrEmpty(executable) ? executable
            : throw new DaemonRequestException("Antigravity CLI is unavailable. Check its path in Desktop Settings.");
    }

    internal TimeSpan AcpPromptTimeout { get; set; } = TimeSpan.FromMinutes(30);

    private async Task<string> DiscoverAcpOptionsAsync(JsonObject parameters, CancellationToken ct)
    {
        if (TryGetString(parameters, "clientSurface") != "desktop")
            throw new DaemonRequestException("Antigravity ACP is only available in the local Desktop app.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        try
        {
            await _acpDiscoveryGate.WaitAsync(token).ConfigureAwait(false);
            _acpDiscoveries.TryAdd(timeout, 0);
            try
            {
                using var lease = await BackendGate.EnterAcpAsync(token).ConfigureAwait(false);
                var workspace = ResolveWorkspace(parameters);
                var sessionId = TryGetString(parameters, "sessionId");
                if (sessionId is not null && AcpSessions.Load(workspace, sessionId) is null)
                    throw new DaemonRequestException("Conversation not found.");
                using var worktreeLease = workspace.IsGlobal || workspace.IsSsh || sessionId is null ? null
                    : await _runtime.Worktrees.AcquireExecutionAsync(workspace.Root, sessionId, token).ConfigureAwait(false);
                // Global drafts get an isolated probe directory. A saved session keeps its
                // normal directory and can resolve its worktree without opening the project.
                var temporary = workspace.IsGlobal && sessionId is null;
                var cwd = ResolveAcpDirectory(workspace, sessionId ?? $"probe-{Guid.NewGuid():N}");
                var executable = ResolveAcpExecutable(lease.Settings);
                if (workspace.IsGlobal) Directory.CreateDirectory(cwd);
                try
                {
                    // This worker owns the temporary session. It is never bound to local
                    // history or given a prompt, and teardown kills the worker on every path.
                    await using var client = (AcpClientOverride ?? AcpClient.Start)(executable, cwd,
                        (_, _) => Task.CompletedTask, (_, _) => Task.FromResult<string?>(null));
                    var initialized = await client.InitializeAsync(token).ConfigureAwait(false);
                    var initialState = await client.NewSessionAsync(token, selectInitialMode: false).ConfigureAwait(false);
                    var remoteId = AcpClient.String(initialState, "sessionId")!;
                    try
                    {
                        var state = initialState;
                        if (TryGetString(parameters, "acpModel") is { Length: > 0 } model)
                            state = await SetAcpOptionAsync(client, state, remoteId, "model", model, token).ConfigureAwait(false);
                        var promptCapabilities = AcpClient.Get(AcpClient.Get(initialized, "agentCapabilities"), "promptCapabilities");
                        return AcpOptionsJson(state, initialState, promptCapabilities).ToJsonString();
                    }
                    finally
                    {
                        await client.CloseDiscoveredSessionAsync(remoteId, token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (temporary)
                    {
                        try { Directory.Delete(cwd); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                }
            }
            finally
            {
                _acpDiscoveries.TryRemove(timeout, out _);
                _acpDiscoveryGate.Release();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_shutdown.IsCancellationRequested)
        {
            throw new DaemonRequestException("Antigravity option discovery was interrupted. Try again after the backend is ready.");
        }
    }

    private static JsonObject AcpOptionsJson(JsonElement state, JsonElement initialState, JsonElement promptCapabilities)
    {
        var details = JsonNode.Parse(state.GetRawText())!.AsObject();
        details.Remove("sessionId");
        if (promptCapabilities.ValueKind == JsonValueKind.Object)
            details["promptCapabilities"] = JsonNode.Parse(promptCapabilities.GetRawText());
        if (initialState.ValueKind == JsonValueKind.Object)
        {
            details["defaultModelId"] = AcpClient.String(FindAcpOption(initialState, "model"), "currentValue")
                ?? AcpClient.String(AcpClient.Get(initialState, "models"), "currentModelId");
            details["defaultReasoningId"] = AcpClient.String(FindAcpOption(initialState, "thought_level"), "currentValue");
        }
        return details;
    }

    partial void ResolveOptionalRoute(string method, JsonObject request, ref Func<CancellationToken, Task<string>>? handler)
    {
        handler = method switch
        {
            "acp.status" => _ => Task.FromResult(AcpStatusJson().ToJsonString()),
            "acp.probe" => ct => ExplicitProbeAcpAsync(Params(request), ct),
            "acp.update" => ct => UpdateAcpAsync(Params(request), ct),
            "acp.options" => ct => DiscoverAcpOptionsAsync(Params(request), ct),
            "acp.historyPreview" => ct => PreviewAcpHistoryAsync(Params(request), ct),
            _ => null
        };
        if (handler is null) ResolveAcpRoute(method, request, ref handler);
    }

    partial void ResolveAcpRoute(string method, JsonObject request, ref Func<CancellationToken, Task<string>>? handler);

    partial void StartExternalTurn(ExecutionBackendLease lease, ActiveTurn turn, JsonObject parameters,
        string message, IReadOnlyList<ChatImageAttachment> images, long id, ConnectionContext context, ref Task? task)
    {
        if (lease.Backend == ExecutionBackend.Acp)
            task = RunTrackedAcpTurnAsync(lease.Settings, turn, parameters, message, images, id, context);
    }

    private async Task RunTrackedAcpTurnAsync(ExecutionBackendSettings settings, ActiveTurn turn, JsonObject parameters,
        string message, IReadOnlyList<ChatImageAttachment> images, long id, ConnectionContext context)
    {
        _acpTurns.TryAdd(turn, 0);
        try { await RunAcpTurnAsync(settings, turn, parameters, message, images, id, context).ConfigureAwait(false); }
        finally { _acpTurns.TryRemove(turn, out _); }
    }

    private static JsonElement ToElement(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    private async Task RunAcpTurnAsync(ExecutionBackendSettings settings, ActiveTurn turn, JsonObject parameters,
        string message, IReadOnlyList<ChatImageAttachment> images, long id, ConnectionContext context)
    {
        var workspace = turn.Workspace;
        var session = turn.Session;
        var ct = turn.Cancellation.Token;
        var text = new StringBuilder();
        var activeTools = new Dictionary<string, string>(StringComparer.Ordinal);
        var requestedMode = TryGetString(parameters, "acpMode");
        var mode = "plan";
        var showingUpdates = false;
        var thinking = false;
        long? pendingUserId = null;
        IDisposable? sessionLease = null;
        IDisposable? worktreeLease = null;
        var historyConfirmationRequired = false;
        var timedOut = false;
        var replay = new AcpReplayBoundary();
        string? failure = null;
        var cancelled = false;

        async Task Emit(string name, string data, JsonObject? details = null)
        {
            details ??= new JsonObject();
            details["backend"] = "acp";
            using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(context.ConnectionCt);
            writeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            await WriteAsync(context.Writer, id, name, data, writeTimeout.Token, session.Header.Id, details).ConfigureAwait(false);
        }

        async Task ShowUpdate(JsonElement parameters, CancellationToken _)
        {
            var update = AcpClient.Get(parameters, "update");
            var updateType = AcpClient.String(update, "sessionUpdate");
            if (!showingUpdates) { replay.Observe(parameters); return; }
            if (updateType == "usage_update")
            {
                await Emit("acp.usage", "", new JsonObject
                {
                    ["used"] = ReadAcpTokenCount(update, "used", 0),
                    ["size"] = ReadAcpTokenCount(update, "size", 1),
                }).ConfigureAwait(false);
                return;
            }
            switch (updateType)
            {
                case "agent_message_chunk":
                    if (thinking) { thinking = false; await Emit("thinking_done", "").ConfigureAwait(false); }
                    if (AcpClient.String(AcpClient.Get(update, "content"), "text") is { Length: > 0 } delta)
                    {
                        text.Append(delta);
                        await Emit("delta", delta).ConfigureAwait(false);
                    }
                    break;
                case "agent_thought_chunk":
                    if (AcpClient.String(AcpClient.Get(update, "content"), "text") is { Length: > 0 } thought)
                    {
                        thinking = true;
                        await Emit("thinking", thought).ConfigureAwait(false);
                    }
                    break;
                case "tool_call":
                case "tool_call_update":
                    var callId = AcpClient.String(update, "toolCallId");
                    if (string.IsNullOrWhiteSpace(callId) || callId.Length > 512) return;
                    callId = "acp:" + callId;
                    if (thinking) { thinking = false; await Emit("thinking_done", "").ConfigureAwait(false); }
                    var title = DisplayAcpText(AcpClient.String(update, "title"), 200) ?? "Antigravity tool";
                    if (activeTools.TryAdd(callId, title))
                        await Emit("tool_start", title, new JsonObject { ["callId"] = callId, ["summary"] = title }).ConfigureAwait(false);
                    var toolStatus = AcpClient.String(update, "status");
                    if (toolStatus is "completed" or "failed" && activeTools.Remove(callId))
                        await Emit("tool_done", title, new JsonObject { ["callId"] = callId, ["success"] = toolStatus == "completed" }).ConfigureAwait(false);
                    break;
            }
        }

        async Task<string?> RequestPermission(JsonElement parameters, CancellationToken approvalCt)
        {
            var tool = AcpClient.Get(parameters, "toolCall");
            var toolId = AcpClient.String(tool, "toolCallId");
            var options = AcpClient.Values(AcpClient.Get(parameters, "options")).ToArray();
            var allow = options.FirstOrDefault(o => AcpClient.String(o, "kind") == "allow_once");
            var deny = options.FirstOrDefault(o => AcpClient.String(o, "kind") == "reject_once");
            var allowId = AcpClient.String(allow, "optionId");
            var denyId = AcpClient.String(deny, "optionId");
            if (string.IsNullOrWhiteSpace(toolId) || toolId.Length > 512 || string.IsNullOrEmpty(allowId)) return denyId;
            var title = DisplayAcpText(AcpClient.String(tool, "title"), 200) ?? "Antigravity operation";
            var input = AcpClient.Get(tool, "rawInput");
            var data = input.ValueKind == JsonValueKind.Undefined ? "{}" : input.GetRawText();
            var request = new ToolApprovalRequest(session.Header.Id, id.ToString(), "acp:" + toolId, title, data,
                title, mode == "plan" ? AgentMode.Plan : AgentMode.Manual, true, false, false);
            var decision = await RequestToolApprovalAsync(request, id, session.Header.Id, context.Writer,
                context.PendingApprovals, context.ConnectionCt, approvalCt, backend: "acp").ConfigureAwait(false);
            return decision.Approved ? allowId : denyId;
        }

        async Task ExecuteAsync()
        {
            if (parameters["acpMode"] is not null && !AcpMetadata.IsSupportedMode(requestedMode))
                throw new DaemonRequestException("Unsupported Antigravity execution mode.");
            sessionLease = await TryAcquireAcpSessionAsync(session, ct).ConfigureAwait(false);
            worktreeLease = await AcquireAcpWorktreeAsync(workspace, session, ct).ConfigureAwait(false);
            session = AcpSessions.Load(workspace, session.Header.Id) ?? throw new DaemonRequestException("Conversation not found.");
            if (session.Header.Archived) throw new DaemonRequestException("Restore this conversation before sending a message.");
            if (session.Header.ParentSessionId is not null) throw new DaemonRequestException("Antigravity ACP only accepts direct user conversations.");
            var cwd = ResolveAcpDirectory(workspace, session);
            var state = AcpSessions.ReadAcpResumeState(session);
            var selected = ReadAcpHistorySelection(parameters);
            var preview = BuildAcpHistory(session, cwd, state, selected);
            var revision = TryGetString(parameters, "acpHistoryRevision");
            // An approved migration is deterministic. With no consent, only matching replay can bypass it.
            var expected = preview.Required && revision is null ? GetAcpReplayExpectation(session, cwd, state) : null;
            if (expected is null && !string.Equals(revision, preview.Revision, StringComparison.Ordinal))
            {
                historyConfirmationRequired = true;
                throw new DaemonRequestException(AcpHistoryConfirmation);
            }

            var executable = ResolveAcpExecutable(settings);
            if (workspace.IsGlobal) Directory.CreateDirectory(cwd);
            await using var client = (AcpClientOverride ?? AcpClient.Start)(executable, cwd, ShowUpdate, RequestPermission);
            var initialized = await client.InitializeAsync(ct).ConfigureAwait(false);
            var capabilities = AcpClient.Get(initialized, "agentCapabilities");
            var promptCapabilities = AcpClient.Get(capabilities, "promptCapabilities");
            if (images.Count != 0 && AcpClient.Get(promptCapabilities, "image").ValueKind != JsonValueKind.True)
                throw new DaemonRequestException("This Antigravity session does not accept image attachments.");
            JsonElement sessionState;
            JsonElement initialState = default;
            string? replayPrefix;
            await Emit("acp.usage", "", new JsonObject { ["used"] = null, ["size"] = null }).ConfigureAwait(false);
            if (expected is not null)
            {
                var restored = await VerifyInterruptedAcpTurnAsync(client, state.Interrupted!, replay, expected, ct).ConfigureAwait(false);
                if (restored is null)
                {
                    historyConfirmationRequired = true;
                    throw new DaemonRequestException(AcpHistoryConfirmation);
                }
                sessionState = restored.Value;
                preview = new(null, null);
                replayPrefix = expected;
            }
            else if (CanUseAcpBinding(session, cwd, state))
            {
                var binding = state.Binding!;
                try
                {
                    sessionState = client.CanResume ? await client.ResumeSessionAsync(binding.RemoteId, ct).ConfigureAwait(false)
                        : await client.LoadSessionAsync(binding.RemoteId, ct).ConfigureAwait(false);
                }
                catch (AcpException ex) when (IsAcpRestoreRejected(ex))
                {
                    AcpSessions.MarkAcpBindingUnavailable(session, binding);
                    historyConfirmationRequired = true;
                    throw new DaemonRequestException(AcpHistoryConfirmation);
                }
                replayPrefix = binding.ReplayDigest;
            }
            else
            {
                sessionState = await client.NewSessionAsync(ct, selectInitialMode: false).ConfigureAwait(false);
                initialState = sessionState;
                replayPrefix = AcpReplayBoundary.Empty;
            }
            var remoteId = AcpClient.String(sessionState, "sessionId")
                ?? throw new DaemonRequestException("Antigravity did not return a session ID.");
            Task EmitCapabilities() => Emit("acp.session", "", AcpOptionsJson(sessionState, initialState, promptCapabilities));
            var currentMode = AcpMetadata.CurrentMode(sessionState);
            var resolvedMode = requestedMode is null
                ? ResolveInitialAcpMode(sessionState)
                : AcpMetadata.OffersSessionMode(sessionState, requestedMode) ? requestedMode : null;
            if (resolvedMode is null)
            {
                await EmitCapabilities().ConfigureAwait(false);
                throw new DaemonRequestException("The selected Antigravity execution mode is unavailable. Select an available mode and try again.");
            }
            mode = resolvedMode;
            if (currentMode != mode)
                sessionState = await SetAcpModeAsync(client, sessionState, remoteId, mode, ct).ConfigureAwait(false);
            await EmitCapabilities().ConfigureAwait(false);
            if (TryGetString(parameters, "acpModel") is { } model)
            {
                sessionState = await SetAcpOptionAsync(client, sessionState, remoteId, "model", model, ct).ConfigureAwait(false);
                await EmitCapabilities().ConfigureAwait(false);
            }
            if (TryGetString(parameters, "acpReasoning") is { } reasoning)
            {
                sessionState = await SetAcpOptionAsync(client, sessionState, remoteId, "thought_level", reasoning, ct).ConfigureAwait(false);
                await EmitCapabilities().ConfigureAwait(false);
            }

            if (AcpMetadata.CurrentMode(sessionState) is { } appliedMode && appliedMode != mode)
                throw new DaemonRequestException("Antigravity changed the execution mode before sending. Review the available modes and try again.");

            var prompt = new JsonArray();
            if (preview.Text is not null) prompt.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = preview.Text });
            if (!string.IsNullOrWhiteSpace(message)) prompt.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = message });
            foreach (var image in images)
                prompt.Add((JsonNode)new JsonObject { ["type"] = "image", ["data"] = image.Data, ["mimeType"] = image.MediaType });
            ct.ThrowIfCancellationRequested();
            var promptDigest = images.Count == 0 ? AcpReplayBoundary.Add(replayPrefix, "user",
                (preview.Text ?? "") + (string.IsNullOrWhiteSpace(message) ? "" : message)) : null;
            AcpSessions.BeginAcpTurn(session, ChatMessage.User(message, images, startsTurn: true), remoteId, cwd, promptDigest);
            pendingUserId = session.MessageIds[^1];
            await PublishAcpTitleAsync(workspace, session, context.ConnectionCt).ConfigureAwait(false);
            showingUpdates = true;
            using var promptTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            promptTimeout.CancelAfter(AcpPromptTimeout);
            JsonElement outcome;
            try { outcome = await client.PromptAsync(remoteId, ToElement(prompt), promptTimeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                timedOut = true;
                throw new DaemonRequestException("Antigravity did not finish within 30 minutes. The worker was stopped.");
            }
            showingUpdates = false;
            cancelled = AcpClient.String(outcome, "stopReason") == "cancelled";
            if (!cancelled)
            {
                var reply = text.ToString();
                AcpSessions.CompleteAcpTurn(session, ChatMessage.Assistant(reply), remoteId, cwd,
                    AcpReplayBoundary.Add(promptDigest, "assistant", reply));
                pendingUserId = null;
                await PublishAcpTitleAsync(workspace, session, context.ConnectionCt).ConfigureAwait(false);
            }
        }

        try
        {
            try { await ExecuteAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { cancelled = true; }
            catch (AcpException ex)
            {
                failure = ex.Kind == AcpError.AuthenticationRequired
                    ? "Antigravity needs you to sign in. Open the official agy CLI, complete sign-in, and try again."
                    : ex.Message;
            }
            catch (DaemonRequestException ex) { failure = ex.Message; }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                failure = "Antigravity could not continue this conversation. Check the workspace, CLI and its sign-in status.";
            }

            CancelPendingApprovals(context.PendingApprovals, id);
            try
            {
                if (pendingUserId is { } userId)
                {
                    var status = cancelled ? "cancelled" : timedOut ? "timeout" : "error";
                    var interrupted = text.Length == 0 ? null : ChatMessage.Assistant(text.ToString());
                    if (interrupted is not null) interrupted.FinishReason = cancelled ? "cancelled" : "error";
                    AcpSessions.InterruptAcpTurn(session, userId, interrupted, status);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                failure ??= "The partial Antigravity response could not be saved.";
            }
        }
        finally
        {
            worktreeLease?.Dispose();
            sessionLease?.Dispose();
        }
        if (context.ConnectionCt.IsCancellationRequested) return;
        if (thinking) await Emit("thinking_done", "").ConfigureAwait(false);
        foreach (var (call, title) in activeTools)
            await Emit("tool_done", title, new JsonObject { ["callId"] = call, ["success"] = false }).ConfigureAwait(false);
        await Emit(cancelled ? "cancelled" : failure is null ? "done" : "error", failure ?? text.ToString(),
            historyConfirmationRequired ? new JsonObject { ["code"] = AcpHistoryConfirmationCode } : null).ConfigureAwait(false);
    }

    private async Task PublishAcpTitleAsync(WorkspaceInfo workspace, AgentSession session, CancellationToken connectionCt)
    {
        if (session.Header.TitleSource is not ("pending" or "input")) return;
        try
        {
            var title = AcpSessionTitle.FromFirstTurn(session.Messages);
            if (title is not null)
            {
                // The store checks the persisted source, including renames made during this turn.
                if (AcpSessions.TrySetGeneratedTitle(workspace, session.Header.Id, title) is not { } saved) return;
                session.Header.Title = saved.Title;
                session.Header.TitleSource = saved.TitleSource;
            }
            else
            {
                if (session.Header.TitleSource != "input" || !AcpSessions.TryClearAcpInputTitle(session)) return;
                session.Header.Title = null;
                session.Header.TitleSource = "pending";
            }

            await BroadcastAsync(0, "session.title", "", connectionCt,
                new JsonObject { ["sessionId"] = session.Header.Id, ["title"] = session.Header.Title, ["generating"] = false, ["backend"] = "acp" })
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Naming is best effort. The transcript can recover the title on a later ACP turn.
        }
    }

    private static JsonElement FindAcpOption(JsonElement metadata, string category) =>
        AcpClient.Values(AcpClient.Get(metadata, "configOptions")).FirstOrDefault(item =>
            AcpClient.String(item, "category") == category || AcpClient.String(item, "id") == category);

    private static string? ResolveInitialAcpMode(JsonElement state)
    {
        if (AcpMetadata.OffersSessionMode(state, "plan")) return "plan";
        if (AcpMetadata.OffersSessionMode(state, "default")) return "default";
        return null;
    }

    private static async Task<JsonElement> SetAcpModeAsync(AcpClient client, JsonElement state, string sessionId,
        string mode, CancellationToken ct)
    {
        var option = AcpMetadata.ModeOption(state);
        if (AcpClient.Get(option, "options").ValueKind == JsonValueKind.Array)
        {
            var configId = AcpClient.String(option, "id")
                ?? throw new DaemonRequestException("Antigravity did not provide a configuration ID for its execution modes.");
            var updated = await client.SetConfigOptionAsync(sessionId, configId, mode, ct).ConfigureAwait(false);
            if (AcpMetadata.CurrentMode(updated) is { } applied && applied != mode)
                throw new DaemonRequestException("Antigravity did not apply the selected execution mode.");
            return AcpMetadata.WithMode(state, mode, AcpClient.Get(updated, "configOptions"));
        }
        await client.SetModeAsync(sessionId, mode, ct).ConfigureAwait(false);
        return AcpMetadata.WithMode(state, mode);
    }

    private static async Task<JsonElement> SetAcpOptionAsync(AcpClient client, JsonElement metadata, string sessionId,
        string category, string value, CancellationToken ct)
    {
        var option = FindAcpOption(metadata, category);
        if (AcpClient.String(option, "currentValue") == value) return metadata;
        JsonElement updated;
        var legacyModels = AcpClient.Get(metadata, "models");
        var useLegacyModel = option.ValueKind == JsonValueKind.Undefined && category == "model";
        if (AcpClient.String(option, "id") is { } configId && AcpMetadata.OffersMode(option, value))
        {
            updated = await client.SetConfigOptionAsync(sessionId, configId, value, ct).ConfigureAwait(false);
        }
        else if (useLegacyModel && AcpClient.Values(AcpClient.Get(legacyModels, "availableModels"))
            .Any(model => AcpClient.String(model, "modelId") == value))
        {
            if (AcpClient.String(legacyModels, "currentModelId") == value) return metadata;
            updated = await client.SetModelAsync(sessionId, value, ct).ConfigureAwait(false);
        }
        else
        {
            throw new DaemonRequestException($"The Antigravity session does not offer this {category} choice. Refresh the available options and try again.");
        }
        var merged = JsonNode.Parse(metadata.GetRawText())!.AsObject();
        foreach (var (key, item) in JsonNode.Parse(updated.GetRawText())!.AsObject()) merged[key] = item?.DeepClone();
        if (useLegacyModel && AcpClient.Get(updated, "models").ValueKind == JsonValueKind.Undefined && merged["models"] is JsonObject models)
            models["currentModelId"] = value;
        return ToElement(merged);
    }

    private static long? ReadAcpTokenCount(JsonElement update, string key, int minimum)
    {
        var value = AcpClient.Get(update, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var tokens)
            && tokens >= minimum && tokens <= 9_007_199_254_740_991 ? tokens : null;
    }

    private static string? DisplayAcpText(string? value, int maxLength) => string.IsNullOrWhiteSpace(value)
        ? null : new string(value.Take(maxLength).Select(character => char.IsControl(character) ? ' ' : character).ToArray());
}
