using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Browser;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Coordination;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Goals;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Scheduling;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Ssh;
using SeekClaw.Runtime.SubAgents;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Daemon;

/// <summary>
/// Exposes the runtime over a Windows named pipe or Unix domain socket using
/// newline-delimited JSON messages. Responses keep the legacy event envelope:
/// {"id":1,"event":"result","data":"..."}.
/// </summary>
public sealed partial class DaemonServer : IAsyncDisposable
{
    public const string PipeName = "seekclaw";
    public const string ProtocolVersion = "2.1";
    public static string SocketPath => Path.Combine(SeekClawPaths.Home, "daemon.sock");
    private const int MaxImageCount = 10;
    private const int MaxImageBytes = 10 * 1024 * 1024;
    private const int MaxTotalImageBytes = 40 * 1024 * 1024;
    private static readonly HashSet<string> SupportedImageTypes =
        ["image/png", "image/jpeg", "image/webp", "image/gif"];

    private readonly SeekClawRuntime _runtime;
    private readonly DaemonAdminApi _admin;
    private readonly WorkspaceInfo _globalWorkspace;
    private readonly Func<AgentSession, WorkspaceInfo, string, CancellationToken, Task<AgentTurnResult>>? _runTurn;
    private readonly bool _useIsolatedTurnRuntime;
    private readonly CancellationTokenSource _shutdown = new();

    // Central Task Coordinator: one instance per daemon process is the single
    // source of truth for file write locks across all concurrent agent turns.
    private readonly IFileLockCoordinator _fileLocks = new FileLockCoordinator();

    // Process-wide infrastructure shared by every isolated turn runtime so the
    // HttpClient connection pool and circuit-breaker state survive across turns
    // instead of being rebuilt (and reset) for every single agent task.
    private readonly LlmHttpFactory _sharedHttp = new();
    private readonly CircuitBreaker _sharedBreaker;
    private readonly IProviderManager _projectContextRoutes;
    private readonly ScheduleService _scheduler;
    private readonly Task _scheduleEventsTask;
    private readonly ConcurrentDictionary<string, byte> _titlesInFlight = new();
    // Latest admitted native turn per conversation so scheduled prompts can steer it as hidden guidance.
    private readonly ConcurrentDictionary<string, ActiveTurn> _activeNativeTurns = new(StringComparer.Ordinal);

    private static string ActiveTurnKey(string scope, string sessionId) => string.Concat(scope, "\0", sessionId);

    // Configuration and workspace administration remains serialized, while agent turns
    // execute concurrently in isolated runtime instances.
    private readonly SemaphoreSlim _adminGate = new(1, 1);

    // Connected clients that receive unsolicited daemon events (such as scheduled-task
    // completion). Each connection has its own bounded output queue.
    private readonly Lock _clientsGate = new();
    private readonly Dictionary<long, ConnectionOutput> _clients = [];
    private long _nextClientId;

    private sealed class SessionUsageAccumulator
    {
        public long LlmRounds { get; set; }
        public long ExecutionSteps { get; set; }
        public long InputTokens { get; set; }
        public long TotalInputTokens { get; set; }
        public long CachedInputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long OutputElapsedMs { get; set; }
        public int LastWorkflowStep { get; set; }

        public SessionUsage ToUsage() => new()
        {
            LlmRounds = LlmRounds,
            ExecutionSteps = ExecutionSteps,
            InputTokens = InputTokens,
            TotalInputTokens = TotalInputTokens,
            CachedInputTokens = CachedInputTokens,
            OutputTokens = OutputTokens,
            OutputElapsedMs = OutputElapsedMs,
        };

        public bool HasActivity =>
            LlmRounds > 0
            || ExecutionSteps > 0
            || InputTokens > 0
            || TotalInputTokens > 0
            || CachedInputTokens > 0
            || OutputTokens > 0
            || OutputElapsedMs > 0;
    }

    public DaemonServer(SeekClawRuntime runtime)
        : this(runtime, null, runtime.Workspaces.CreateGlobal())
    {
    }

    internal DaemonServer(
        SeekClawRuntime runtime,
        Func<AgentSession, WorkspaceInfo, string, CancellationToken, Task<AgentTurnResult>>? runTurn)
        : this(runtime, runTurn, runtime.Workspaces.CreateGlobal())
    {
    }

    internal DaemonServer(
        SeekClawRuntime runtime,
        Func<AgentSession, WorkspaceInfo, string, CancellationToken, Task<AgentTurnResult>>? runTurn,
        WorkspaceInfo globalWorkspace,
        bool isolateTurns = true)
    {
        _runtime = runtime;
        _globalWorkspace = globalWorkspace;
        _runTurn = runTurn;
        _useIsolatedTurnRuntime = isolateTurns && runTurn is null;
        _sharedBreaker = new CircuitBreaker(runtime.ConfigStore.Config.Routing.Retry);
        // Isolated turns use this daemon's shared circuit state when ordering routes.
        _projectContextRoutes = _useIsolatedTurnRuntime
            ? new ProviderManager(runtime.ConfigStore, runtime.Models, new LlmClientFactory([]),
                _sharedHttp, runtime.Usage, runtime.Events, _sharedBreaker)
            : runtime.Providers;
        // Tests inject a stub turn runner; route scheduled runs through it too so the
        // daemon harness stays deterministic. Production joins an active conversation
        // turn as hidden guidance before falling back to an isolated runtime turn.
        _scheduler = new ScheduleService(
            runtime.Schedules, runtime, _fileLocks, _sharedHttp, _sharedBreaker,
            runTurn is null
                ? (workspace, session, prompt, ct) => RunScheduledTurnAsync(workspace, session, prompt, ct)
                : (workspace, session, prompt, ct) => runTurn(session, workspace, prompt, ct));
        _scheduleEventsTask = BroadcastScheduleEventsAsync((EventBus)_runtime.Events, _shutdown.Token);
        _admin = new DaemonAdminApi(runtime, globalWorkspace, _fileLocks, _scheduler, _shutdown.Token);
        _admin.McpStatusChanged += OnMcpStatusChanged;
    }

    /// <summary>Releases the scheduler and shared HTTP clients when the daemon host shuts down.</summary>
    public async ValueTask DisposeAsync()
    {
        _admin.McpStatusChanged -= OnMcpStatusChanged;
        _shutdown.Cancel();
        await StopTrackedTurnsAsync().ConfigureAwait(false);
        try
        {
            await _scheduleEventsTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        await _scheduler.DisposeAsync().ConfigureAwait(false);
        _sharedHttp.Dispose();
        _shutdown.Dispose();

        if (!OperatingSystem.IsWindows() && File.Exists(SocketPath))
        {
            try { File.Delete(SocketPath); } catch { }
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var runCt = linkedCts.Token;
        var schedulerTask = RunSchedulerAsync(runCt);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                while (!runCt.IsCancellationRequested)
                {
                    try
                    {
                        await ServeNamedPipeAsync(runCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (runCt.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception)
                    {
                        await Task.Delay(100, runCt).ConfigureAwait(false);
                    }
                }
            }
            else
            {
                await ServeUnixSocketLoopAsync(runCt).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                await schedulerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (runCt.IsCancellationRequested)
            {
            }
        }
    }

    /// <summary>
    /// A scheduled prompt behaves like a message from the user. When this conversation
    /// already has an active native turn, join it as hidden guidance (steering) and wait
    /// for that turn to settle; otherwise run an isolated turn as before.
    /// </summary>
    private async Task<AgentTurnResult> RunScheduledTurnAsync(
        WorkspaceInfo workspace, AgentSession session, string prompt, CancellationToken ct)
    {
        _activeNativeTurns.TryGetValue(ActiveTurnKey(session.Scope, session.Header.Id), out var active);
        if (active is { Backend: ExecutionBackend.Native, Cancellation.IsCancellationRequested: false, Task: { IsCompleted: false } running }
            && active.Steering.TryEnqueue(ChatMessage.User(prompt)))
        {
            try { await running.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { /* The active turn reports its own failure to its client. */ }
            return new AgentTurnResult(ReadSteeredScheduleOutput(workspace, session.Header.Id), false, null) { Steered = true };
        }
        return await ScheduleService.RunIsolatedTurnAsync(
            _runtime, _fileLocks, _sharedHttp, _sharedBreaker, workspace, session, prompt, ct).ConfigureAwait(false);
    }

    private string ReadSteeredScheduleOutput(WorkspaceInfo workspace, string sessionId)
    {
        try
        {
            var latest = _runtime.Sessions.Load(workspace, sessionId);
            if (latest is null) return "";
            var start = -1;
            for (var index = latest.Messages.Count - 1; index >= 0; index--)
            {
                var message = latest.Messages[index];
                if (message.Role == ChatRole.User && SessionHistory.IsScheduledRun(message.Text))
                {
                    start = index;
                    break;
                }
            }
            if (start < 0) return "";
            for (var index = latest.Messages.Count - 1; index > start; index--)
            {
                var message = latest.Messages[index];
                if (message.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(message.Text)) return message.Text;
            }
            return "";
        }
        catch { return ""; }
    }

    private async Task RunSchedulerAsync(CancellationToken ct)
    {
        try
        {
            await _scheduler.RunAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task ServeNamedPipeAsync(CancellationToken ct)
    {
        var pipe = new NamedPipeServerStream(
            PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
        await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
        _ = Task.Run(() => RunPipeConnectionAsync(pipe, ct));
    }

    private async Task ServeUnixSocketLoopAsync(CancellationToken ct)
    {
        var socketDir = Path.GetDirectoryName(SocketPath);
        if (!string.IsNullOrEmpty(socketDir) && !Directory.Exists(socketDir))
        {
            Directory.CreateDirectory(socketDir);
        }

        if (File.Exists(SocketPath))
        {
            try { File.Delete(SocketPath); } catch { }
        }

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        listener.Listen(128);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var socket = await listener.AcceptAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => RunSocketConnectionAsync(socket, ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                Console.Error.WriteLine($"Daemon socket accept error: {ex.Message}");
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }

        if (File.Exists(SocketPath))
        {
            try { File.Delete(SocketPath); } catch { }
        }
    }

    private async Task RunPipeConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try { await HandleConnectionAsync(pipe, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { Console.Error.WriteLine($"Daemon connection failed: {ex.Message}"); }
        }
    }

    private async Task RunSocketConnectionAsync(Socket socket, CancellationToken ct)
    {
        await using (var stream = new NetworkStream(socket, ownsSocket: true))
        {
            try { await HandleConnectionAsync(stream, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { Console.Error.WriteLine($"Daemon connection failed: {ex.Message}"); }
        }
    }

    private sealed class ConnectionContext(
        ConnectionOutput writer,
        CancellationToken connectionCt)
    {
        public ConnectionOutput Writer { get; } = writer;
        public CancellationToken ConnectionCt { get; } = connectionCt;
        public ConcurrentDictionary<long, ActiveTurn> ActiveTurns { get; } = new();
        public ConcurrentDictionary<(string Scope, string Id), CancellationTokenSource> ActiveCompactions { get; } = new();
        public ConcurrentDictionary<string, PendingApproval> PendingApprovals { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, TaskCompletionSource<string>> PendingQuestions { get; } = new(StringComparer.Ordinal);
        public Lock LegacyGate { get; } = new();
        public AgentSession? LegacySession;
        public DesktopBrowserBridge Browser { get; } = new((name, details) =>
            WriteAsync(writer, 0, name, "", connectionCt, details: details));
    }

    internal async Task HandleConnectionAsync(Stream stream, CancellationToken ct)
    {
        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reader = PipeReader.Create(stream, new StreamPipeReaderOptions(
            bufferSize: 64 * 1024, minimumReadSize: 16 * 1024, leaveOpen: true));
        var writer = new ConnectionOutput(stream, connectionCts);
        var writePump = writer.RunAsync();
        var clientId = RegisterClient(writer);
        var context = new ConnectionContext(writer, connectionCts.Token);
        using var ordinarySlots = new SemaphoreSlim(ConnectionRequestLimit, ConnectionRequestLimit);
        using var controlSlots = new SemaphoreSlim(ConnectionControlLimit, ConnectionControlLimit);
        var dispatches = new HashSet<Task>(); // Owned by the input loop.
        long scanned = 0;
        var firstFrame = true;

        try
        {
            while (!context.ConnectionCt.IsCancellationRequested)
            {
                var read = await reader.ReadAsync(context.ConnectionCt).ConfigureAwait(false);
                var buffer = read.Buffer;
                if (read.IsCompleted && stream is NamedPipeServerStream)
                {
                    // A desktop pipe peer is fully disconnected at EOF.
                    reader.AdvanceTo(buffer.End);
                    break;
                }

                var remaining = buffer;
                var frameTooLarge = false;
                try
                {
                    while (!remaining.IsEmpty && !context.ConnectionCt.IsCancellationRequested)
                    {
                        var newline = remaining.Slice(scanned).PositionOf((byte)'\n');
                        if (newline is null && !read.IsCompleted && remaining.Length <= MaxIpcFrameBytes)
                        {
                            scanned = remaining.Length;
                            break;
                        }

                        var frame = newline is { } end ? remaining.Slice(0, end) : remaining;
                        remaining = newline is { } delimiter ? remaining.Slice(remaining.GetPosition(1, delimiter))
                            : remaining.Slice(remaining.End);
                        scanned = 0;
                        if (frame.Length > MaxIpcFrameBytes)
                        {
                            writer.Post(CreateResponse(0, "error", "IPC request frame is too large",
                                details: new JsonObject { ["code"] = "frame_too_large" }));
                            frameTooLarge = true;
                            break;
                        }
                        if (firstFrame)
                        {
                            frame = StripUtf8Bom(frame);
                            firstFrame = false;
                        }
                        if (IsBlankFrame(frame)) continue;

                        var request = await DeserializeFrameAsync(frame, context.ConnectionCt).ConfigureAwait(false);
                        TryDispatch(request);
                    }
                }
                finally { reader.AdvanceTo(remaining.Start, buffer.End); }

                if (frameTooLarge || read.IsCompleted)
                {
                    UnregisterClient(clientId);
                    // EOF can be a socket half-close. Drain replies for both newline-terminated
                    // and unterminated final requests, with a deadline for disconnected peers.
                    using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(context.ConnectionCt);
                    drainCts.CancelAfter(EofDrainTimeout);
                    try
                    {
                        if (!frameTooLarge)
                            await Task.WhenAll(dispatches).WaitAsync(drainCts.Token).ConfigureAwait(false);
                        writer.Complete();
                        await writePump.WaitAsync(drainCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!context.ConnectionCt.IsCancellationRequested && drainCts.IsCancellationRequested)
                    {
                        _ = writer.AbortAsync("EOF reply drain timed out");
                    }
                    break;
                }
                if (read.IsCanceled) break;
            }
        }
        catch (OperationCanceledException) when (context.ConnectionCt.IsCancellationRequested) { }
        finally
        {
            UnregisterClient(clientId);
            var aborted = writer.AbortAsync();
            if (writer.Failure is { } reason)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                Console.Error.WriteLine($"Daemon disconnected IPC client: {reason}.");
            }
            await aborted.ConfigureAwait(false);
            await reader.CompleteAsync().ConfigureAwait(false);
            context.Browser.Dispose();
            await Task.WhenAll(dispatches).ConfigureAwait(false);
            await writePump.ConfigureAwait(false);
        }

        void TryDispatch(JsonObject? request)
        {
            if (request is null)
            {
                writer.Post(CreateResponse(0, "error", "Invalid JSON request"));
                return;
            }

            long id;
            string method;
            try
            {
                id = request["id"]?.GetValue<long>() ?? 0;
                method = request["method"]?.GetValue<string>() ?? "";
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            {
                writer.Post(CreateResponse(0, "error", "Request id and method have invalid types"));
                return;
            }

            var control = IsControlRequest(method, request);
            var localSlots = control ? controlSlots : ordinarySlots;
            if (!localSlots.Wait(0))
            {
                Busy();
                return;
            }
            if (!control && !_requestSlots.Wait(0))
            {
                localSlots.Release();
                Busy();
                return;
            }

            dispatches.RemoveWhere(task => task.IsCompleted);
            var dispatch = Task.Run(async () =>
            {
                try
                {
                    context.ConnectionCt.ThrowIfCancellationRequested();
                    await DispatchMethodAsync(request, id, method, context).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException
                                           && context.ConnectionCt.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    try
                    {
                        await WriteAsync(writer, id, "error", $"Server error: {ex.Message}", context.ConnectionCt).ConfigureAwait(false);
                    }
                    catch (Exception writeEx) when (writeEx is OperationCanceledException or IOException or ObjectDisposedException) { }
                }
                finally
                {
                    if (!control) _requestSlots.Release();
                    localSlots.Release();
                }
            });
            dispatches.Add(dispatch);

            void Busy() => writer.Post(CreateBusyResponse(id));
        }
    }

    private async Task DispatchMethodAsync(JsonObject request, long id, string method, ConnectionContext context)
    {
        switch (method)
        {
                    case "browser.attach":
                        context.Browser.Enabled = true;
                        await WriteAsync(context.Writer, id, "result", "attached", context.ConnectionCt).ConfigureAwait(false);
                        break;
                    case "browser.reply":
                        var reply = Params(request);
                        var accepted = context.Browser.Complete(reply["requestId"]?.GetValue<string>() ?? "",
                            reply["result"] as JsonObject ?? new JsonObject { ["error"] = "Invalid browser reply." });
                        await WriteAsync(context.Writer, id, "result", accepted ? "accepted" : "expired", context.ConnectionCt).ConfigureAwait(false);
                        break;
                    case "worktree.list": case "worktree.create": case "worktree.archive": case "worktree.restore":
                        await RunAdminAsync(context.Writer, id, false,
                            token => _admin.ManageWorktreeAsync(method[9..], Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "command.list": case "command.read": case "command.write": case "command.terminate": case "command.close":
                        await RunAdminAsync(context.Writer, id, false,
                            token => _admin.ManageCommandAsync(method[8..], Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "subagent.list": case "subagent.status": case "subagent.wait": case "subagent.cancel":
                        await RunAdminAsync(context.Writer, id, false,
                            token => _admin.ManageSubAgentAsync(method[9..], Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "subagent.concurrency.get": case "subagent.concurrency.set":
                        await RunAdminAsync(context.Writer, id, false,
                            token => RunSubAgentConcurrencyAsync(method, Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "mcp.auth.login": case "mcp.auth.status": case "mcp.auth.logout":
                        await RunAdminAsync(context.Writer, id, false,
                            token => _admin.ManageMcpAuthenticationAsync(method[9..], Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "ping":
                        await WriteAsync(context.Writer, id, "pong", "", context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "protocol.info":
                        await WriteAsync(context.Writer, id, "result", ProtocolInfoJson(), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "factory.reset":
                    {
                        await RunAdminAsync(context.Writer, id, false,
                            token => WithNativeBackendAsync(async ct =>
                            {
                                await StopTrackedTurnsAsync().ConfigureAwait(false);
                                foreach (var turn in context.ActiveTurns.Values) turn.TryCancel();
                                foreach (var turn in context.ActiveTurns.Values)
                                    if (turn.Task is not null) await ObserveAsync(turn.Task).ConfigureAwait(false);
                                await _adminGate.WaitAsync(ct).ConfigureAwait(false);
                                try { return _admin.FactoryReset(); }
                                finally { _adminGate.Release(); }
                            }, token), context.ConnectionCt).ConfigureAwait(false);
                        break;
                    }

                    case "goal.get":
                    case "goal.pause":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(HandleGoalRequest(Params(request), method == "goal.pause", context)),
                            context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "agent.turnStatus":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(TurnStatus(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "chat":
                    case "agent.runTurn":
                    case "agent/runTurn":
                    {
                        var parameters = Params(request);
                        var message = TryGetString(parameters, "message")
                                      ?? TryGetString(parameters, "prompt")
                                      ?? "";
                        IReadOnlyList<ChatImageAttachment> images;
                        try { images = ParseImages(parameters["images"]); }
                        catch (DaemonRequestException ex)
                        {
                            await WriteAsync(context.Writer, id, "error", ex.Message, context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        var resumeGoal = parameters["resumeGoal"]?.GetValue<bool>() == true;
                        var requestedSessionId = TryGetString(parameters, "sessionId");
                        if (resumeGoal && (string.IsNullOrWhiteSpace(requestedSessionId)
                            || !string.IsNullOrWhiteSpace(message) || images.Count != 0))
                        {
                            await WriteAsync(context.Writer, id, "error",
                                "Goal resume requires an existing session and no new message or images.",
                                context.ConnectionCt, requestedSessionId).ConfigureAwait(false);
                            break;
                        }
                        if (!resumeGoal && string.IsNullOrWhiteSpace(message) && images.Count == 0)
                        {
                            await WriteAsync(context.Writer, id, "error", "params.message or params.images is required", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        ExecutionBackendLease? lease = null;
                        ActiveTurn? turn = null;
                        try
                        {
                            lease = await BackendGate.EnterSelectedAsync(context.ConnectionCt).ConfigureAwait(false);
                            var localChat = method == "chat" && TryGetString(parameters, "clientSurface") == "desktop";
                            if (lease.Backend == ExecutionBackend.Acp && (!localChat || resumeGoal))
                                throw new DaemonRequestException("Antigravity ACP accepts direct Desktop chat messages only. Disable it to use other clients or resume a goal.");
                            if (localChat)
                                ValidateExpectedBackend(parameters, lease.Backend);
                            var clientTurnId = parameters.ContainsKey("clientTurnId") ? ReadClientTurnId(parameters) : null;
                            var background = parameters["keepRunning"]?.GetValue<bool>() == true;
                            if (clientTurnId is not null && (lease.Backend != ExecutionBackend.Native
                                || string.IsNullOrWhiteSpace(requestedSessionId)))
                                throw new DaemonRequestException("Turn recovery requires an existing native session.");
                            if (background && (!localChat || clientTurnId is null))
                                throw new DaemonRequestException("Background execution requires a tracked native Desktop turn.");
                            WorkspaceInfo workspace;
                            AgentSession turnSession;
                            ReasoningLevel reasoningLevel;
                            await _adminGate.WaitAsync(context.ConnectionCt).ConfigureAwait(false);
                            try
                            {
                                workspace = ResolveWorkspace(parameters);
                                lock (context.LegacyGate)
                                {
                                    turnSession = LoadTurnSession(workspace, requestedSessionId, ref context.LegacySession);
                                }
                                reasoningLevel = lease.Backend == ExecutionBackend.Native
                                    ? ParseReasoningLevel(parameters["reasoningLevel"], turnSession.Header.ReasoningLevel)
                                    : ReasoningLevel.Auto;
                                // Claim the request before applying any of its session settings.
                                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                                    background ? _shutdown.Token : context.ConnectionCt);
                                var candidate = new ActiveTurn(turnSession, workspace, cancellation, lease.Backend);
                                if (!context.ActiveTurns.TryAdd(id, candidate))
                                {
                                    cancellation.Dispose();
                                    throw new DaemonRequestException("A conversation request with this ID is already running.");
                                }
                                turn = candidate;
                                if (clientTurnId is not null)
                                    TrackTurn(turn, clientTurnId, background);
                                if (candidate.Backend == ExecutionBackend.Native)
                                    _activeNativeTurns[ActiveTurnKey(turnSession.Scope, turnSession.Header.Id)] = candidate;
                                if (!resumeGoal && lease.Backend == ExecutionBackend.Native)
                                {
                                    var binding = turnSession.Header.ModelRef;
                                    if (!turnSession.Header.HasStarted && binding is null)
                                    {
                                        var target = _admin.ResolveSelection(workspace, null);
                                        if (parameters["reasoningLevel"] is null && target is not null)
                                            reasoningLevel = _admin.ResolveMainDefault(target);
                                    }
                                    if (!turnSession.Header.HasStarted || turnSession.Header.ReasoningLevel != reasoningLevel)
                                    {
                                        var header = _runtime.Sessions.UpdateMetadata(workspace, turnSession.Header.Id,
                                            reasoningLevel: reasoningLevel, modelRef: binding, setModelRefIfMissing: true, markStarted: true);
                                        turnSession.Header.HasStarted = header.HasStarted;
                                        turnSession.Header.ModelRef = header.ModelRef;
                                        turnSession.Header.ReasoningLevel = header.ReasoningLevel;
                                    }
                                    _admin.ObserveBoundModels(turnSession.Header.ModelRef);
                                }
                            }
                            finally { _adminGate.Release(); }
                            if (!turn.Identity.TryStartExecuting())
                                throw new DaemonRequestException("The turn execution is no longer reserved.");
                            turn.Task = RunAdmittedTurnAsync(lease, turn, parameters, message, images, reasoningLevel, id, context, resumeGoal);
                            lease = null; // The turn owns the lease through process teardown and post-turn effects.
                            await ObserveAsync(turn.Task).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is DaemonRequestException or ExecutionBackendUnavailableException)
                        {
                            await WriteAsync(context.Writer, id, "error", ex.Message, context.ConnectionCt, requestedSessionId).ConfigureAwait(false);
                        }
                        finally
                        {
                            lease?.Dispose();
                            if (turn is not null)
                            {
                                TryRemoveOwned(context.ActiveTurns, id, turn);
                                if (turn.Backend == ExecutionBackend.Native)
                                    TryRemoveOwned(_activeNativeTurns,
                                        ActiveTurnKey(turn.Session.Scope, turn.Session.Header.Id), turn);
                                turn.Cancellation.Dispose();
                                if (turn.Tracking is { } tracked)
                                {
                                    FinishTrackedTurn(tracked, "interrupted");
                                    ReleaseTrackedTurn(tracked);
                                }
                                else
                                {
                                    turn.Identity.TryBeginFinalizing();
                                    turn.Identity.TryComplete();
                                }
                            }
                        }
                        break;
                    }

                    case "agent.steer":
                    {
                        var parameters = Params(request);
                        if (parameters.ContainsKey("steerId") || parameters.ContainsKey("statusOnly"))
                        {
                            await HandleTrackedSteerAsync(parameters, id, context).ConfigureAwait(false);
                            break;
                        }
                        var message = parameters["message"]?.GetValue<string>()
                                      ?? parameters["prompt"]?.GetValue<string>()
                                      ?? "";
                        IReadOnlyList<ChatImageAttachment> images;
                        try { images = ParseImages(parameters["images"]); }
                        catch (DaemonRequestException ex)
                        {
                            await WriteAsync(context.Writer, id, "error", ex.Message, context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        if (string.IsNullOrWhiteSpace(message) && images.Count == 0)
                        {
                            await WriteAsync(context.Writer, id, "error", "params.message or params.images is required", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }

                        var requestedId = parameters["requestId"]?.GetValue<long?>();
                        var requestedSessionId = parameters["sessionId"]?.GetValue<string>();
                        ActiveTurn? target = parameters.ContainsKey("clientTurnId")
                            ? _trackedTurns.GetValueOrDefault(ResolveTurnKey(parameters))?.Turn
                            : requestedId is { } specific
                            ? context.ActiveTurns.GetValueOrDefault(specific)
                            : context.ActiveTurns.Values
                                .Where(turn => string.Equals(turn.Session.Header.Id, requestedSessionId, StringComparison.OrdinalIgnoreCase))
                                .OrderByDescending(turn => turn.Session.Header.UpdatedAt)
                                .FirstOrDefault();
                        if (target is null)
                        {
                            await WriteAsync(context.Writer, id, "error", "No active turn found for this session", context.ConnectionCt, requestedSessionId).ConfigureAwait(false);
                            break;
                        }

                        if (target.Backend == ExecutionBackend.Acp)
                        {
                            await WriteAsync(context.Writer, id, "error", "Stop or finish the Antigravity turn before sending another message.",
                                context.ConnectionCt, target.Session.Header.Id).ConfigureAwait(false);
                            break;
                        }
                        if (!target.Steering.TryEnqueue(ChatMessage.User(message, images)))
                        {
                            await WriteAsync(context.Writer, id, "error", "The active turn is already finishing", context.ConnectionCt, target.Session.Header.Id).ConfigureAwait(false);
                            break;
                        }
                        await WriteAsync(context.Writer, id, "result", "guidance queued", context.ConnectionCt, target.Session.Header.Id).ConfigureAwait(false);
                        break;
                    }

                    case "agent.answer":
                    {
                        var parameters = Params(request);
                        var questionId = TryGetString(parameters, "questionId");
                        var answer = TryGetString(parameters, "answer")?.Trim();
                        if (questionId is null || answer is null || answer.Length is 0 or > 4000)
                        {
                            await WriteAsync(context.Writer, id, "error", "A question ID and an answer of 1–4000 characters are required.", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        var answerAccepted = context.PendingQuestions.TryRemove(questionId, out var pendingQuestion)
                            && pendingQuestion.TrySetResult(answer);
                        await WriteAsync(context.Writer, id, answerAccepted ? "result" : "error",
                            answerAccepted ? "Answer accepted" : "This question is no longer pending.", context.ConnectionCt).ConfigureAwait(false);
                        break;
                    }

                    case "agent.approve":
                    case "agent.approval":
                    {
                        var parameters = Params(request);
                        var approvalId = TryGetString(parameters, "approvalId");
                        var callId = TryGetString(parameters, "callId");
                        bool? approved;
                        try { approved = parameters["approved"]?.GetValue<bool?>(); }
                        catch (InvalidOperationException)
                        {
                            await WriteAsync(context.Writer, id, "error",
                                "params.approved must be a boolean", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        if (approved is null && TryGetString(parameters, "decision") is { } decision)
                        {
                            approved = decision.Trim().ToLowerInvariant() switch
                            {
                                "approve" or "approved" or "allow" or "yes" => true,
                                "deny" or "denied" or "reject" or "rejected" or "no" => false,
                                _ => null,
                            };
                        }
                        if (approved is null)
                        {
                            await WriteAsync(context.Writer, id, "error",
                                "params.approved is required", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }

                        PendingApproval? pending = null;
                        if (!string.IsNullOrWhiteSpace(approvalId))
                            context.PendingApprovals.TryGetValue(approvalId, out pending);
                        else if (!string.IsNullOrWhiteSpace(callId))
                            pending = context.PendingApprovals.Values.LastOrDefault(
                                item => item.CallId.Equals(callId, StringComparison.Ordinal));

                        if (pending?.Backend == "acp" && TryGetString(parameters, "clientSurface") != "desktop")
                        {
                            await WriteAsync(context.Writer, id, "error",
                                "Antigravity approvals require the local Desktop.", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        if (pending is null
                            || !context.PendingApprovals.TryRemove(pending.ApprovalId, out pending))
                        {
                            await WriteAsync(context.Writer, id, "error",
                                "approval request is no longer pending", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }

                        var reason = TryGetString(parameters, "reason");
                        pending.Completion.TrySetResult(new ToolApprovalDecision(approved.Value, reason));
                        await WriteAsync(context.Writer, id, "result",
                            approved.Value ? "approved" : "denied", context.ConnectionCt,
                            pending.SessionId).ConfigureAwait(false);
                        break;
                    }

                    case "agent.cancel":
                    {
                        var requestedId = request["params"]?["requestId"]?.GetValue<long?>();
                        var requestedSessionId = request["params"]?["sessionId"]?.GetValue<string>();
                        if (requestedId is null && string.IsNullOrWhiteSpace(requestedSessionId))
                        {
                            await WriteAsync(context.Writer, id, "error",
                                "params.requestId or params.sessionId is required", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }

                        var cancelParameters = Params(request);
                        var requestedExecutionId = ReadExecutionId(cancelParameters);
                        List<ActiveTurn> targets;
                        if (cancelParameters.ContainsKey("clientTurnId"))
                        {
                            var key = ResolveTurnKey(cancelParameters);
                            var tracked = requestedExecutionId is { } executionId
                                ? FindLiveTrackedTurn(key, executionId)
                                : _trackedTurns.GetValueOrDefault(key);
                            targets = tracked is null ? [] : [tracked.Turn];
                        }
                        else if (requestedId is { } specific)
                        {
                            targets = context.ActiveTurns
                                .Where(item => item.Key == specific
                                    && (requestedExecutionId is null || item.Value.Identity.Matches(requestedExecutionId.Value)))
                                .Select(item => item.Value)
                                .ToList();
                        }
                        else
                        {
                            targets = context.ActiveTurns.Values
                                .Where(turn => turn.Session.Header.Id.Equals(requestedSessionId, StringComparison.Ordinal)
                                    && (requestedExecutionId is null || turn.Identity.Matches(requestedExecutionId.Value)))
                                .ToList();
                        }
                        if (targets.Count == 0)
                        {
                            await WriteAsync(context.Writer, id, "result", "no active turn", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        if (targets.Any(target => target.Backend == ExecutionBackend.Acp)
                            && TryGetString(Params(request), "clientSurface") != "desktop")
                        {
                            await WriteAsync(context.Writer, id, "error",
                                "Stop Antigravity from the local Desktop.", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        foreach (var target in targets) target.TryCancel();
                        var detail = requestedId is { } one
                            ? $"cancellation requested for {one}"
                            : $"cancellation requested for session {requestedSessionId}";
                        await WriteAsync(context.Writer, id, "result", detail, context.ConnectionCt).ConfigureAwait(false);
                        break;
                    }

                    case "workspace.get":
                        await WriteAsync(context.Writer, id, "result", WorkspaceJson(_runtime.Workspace), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "workspace.open":
                    {
                        var path = request["params"]?["path"]?.GetValue<string>();
                        if (string.IsNullOrWhiteSpace(path))
                        {
                            await WriteAsync(context.Writer, id, "error", "params.path is required", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }

                        string fullPath;
                        try { fullPath = Path.GetFullPath(path); }
                        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                        {
                            await WriteAsync(context.Writer, id, "error", $"Invalid workspace path: {ex.Message}", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }

                        if (SeekClawPaths.IsForbiddenProjectPath(fullPath))
                        {
                            await WriteAsync(context.Writer, id, "error", $"The user profile or the SeekClaw state directory cannot be opened as a project: {fullPath}", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }

                        if (!Directory.Exists(fullPath))
                        {
                            await WriteAsync(context.Writer, id, "error", $"Workspace directory not found: {fullPath}", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        await RunAdminAsync(context.Writer, id, true, _ =>
                        {
                            _runtime.RefreshWorkspace(fullPath);
                            context.LegacySession = null;
                            return Task.FromResult(WorkspaceJson(_runtime.Workspace));
                        }, context.ConnectionCt).ConfigureAwait(false);
                        break;
                    }

                    case "agent.mode.get":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(GetMode(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "agent.mode.switch":
                    {
                        await RunAdminAsync(context.Writer, id, true,
                            ct => SwitchModeAsync(Params(request), ct), context.ConnectionCt).ConfigureAwait(false);
                        break;
                    }

                    case "config.status":
                        await WriteAsync(context.Writer, id, "result", _admin.GetConfigStatus(), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "config.rebuild":
                        await RunAdminAsync(context.Writer, id, true,
                            token => WithNativeBackendAsync(_ => Task.FromResult(_admin.RebuildConfigAndDatabase()), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "routing.get":
                        await WriteAsync(context.Writer, id, "result", _admin.GetRoutingConfig(), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "routing.set":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.SetRoutingConfig(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "advanced.get":
                        await WriteAsync(context.Writer, id, "result", _admin.GetAdvancedConfig(), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "advanced.set":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.SetAdvancedConfig(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "memory.list":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.ListMemories()), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "memory.delete":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.DeleteMemory(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "memory.clear":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.ClearMemories()), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "memory.deleteByWorkspace":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.DeleteMemoriesByWorkspace(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "prompt.optimize":
                        await RunAdminAsync(context.Writer, id, false,
                            token => WithNativeBackendAsync(ct => _admin.OptimizePromptAsync(Params(request), ct), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "schedule.list":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.ListSchedules()), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "schedule.get":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.GetSchedule(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "artifact.read":
                        await RunAdminAsync(context.Writer, id, false,
                            token => _admin.ReadArtifactAsync(Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "schedule.create":
                    case "schedule.update":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.UpsertSchedule(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "schedule.toggle":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.ToggleSchedule(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "schedule.delete":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.DeleteSchedule(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "schedule.run":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.RunSchedule(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "provider.list":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.ListProviders()), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "provider.upsert":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.UpsertProvider(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "provider.use":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.UseProvider(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "provider.remove":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.RemoveProvider(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "provider.test":
                        await RunAdminAsync(context.Writer, id, false,
                            token => WithNativeBackendAsync(ct => _admin.TestProvidersAsync(Params(request), ct), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "provider.models.preview":
                        await RunAdminAsync(context.Writer, id, false,
                            token => _admin.PreviewProviderModelsAsync(Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "browser.scope":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.BrowserScope(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "provider.models.fetch":
                        await RunAdminAsync(context.Writer, id, true,
                            token => _admin.FetchProviderModelsAsync(Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "model.catalog":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.ModelCatalog()), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "model.test":
                        await RunAdminAsync(context.Writer, id, false,
                            token => WithNativeBackendAsync(ct => _admin.TestModelAsync(Params(request), ct), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "model.update":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.UpdateModel(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "mcp.list":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.ListMcpServers()), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "mcp.upsert":
                        await RunAdminAsync(context.Writer, id, true,
                            token => _admin.UpsertMcpServerAsync(Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "mcp.remove":
                        await RunAdminAsync(context.Writer, id, true,
                            token => _admin.RemoveMcpServerAsync(Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "mcp.reload":
                        await RunAdminAsync(context.Writer, id, true,
                            _admin.ReloadMcpAsync, context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "skill.list":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.ListSkills()), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "skill.import":
                        // Downloads and staging are cancellable. SkillManager serializes the commit.
                        await RunAdminAsync(context.Writer, id, false,
                            ct => _admin.ImportSkillAsync(Params(request), ct), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "skill.toggle":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.ToggleSkill(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "usage.get":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.Usage(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "usage.timeline":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.UsageTimeline(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "doctor.run":
                        await RunAdminAsync(context.Writer, id, false,
                            _admin.DoctorAsync, context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "lock.list":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.ListLocks()), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "project.list":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.ListProjects()), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "project.contextUsage":
                        await RunAdminAsync(context.Writer, id, false,
                            token => _admin.GetProjectContextUsageAsync(Params(request), _projectContextRoutes, token),
                            context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "project.upsert":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.UpsertProject(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "project.remove":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.RemoveProject(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "ssh.list":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.ListSshConnections()), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "ssh.upsert":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.UpsertSshConnection(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "ssh.remove":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.RemoveSshConnection(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "ssh.test":
                        await RunAdminAsync(context.Writer, id, false,
                            token => _admin.TestSshConnectionAsync(Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "ssh.config.hosts":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.ListSshConfigHosts(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "ssh.fs.list":
                        await RunAdminAsync(context.Writer, id, false,
                            token => _admin.ListSshDirectoryAsync(Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "ssh.fs.mkdir":
                        await RunAdminAsync(context.Writer, id, false,
                            token => _admin.CreateSshDirectoryAsync(Params(request), token), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "session.list":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.ListSessions(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "session.get":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.GetSession(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "session.history.detail":
                        await RunAdminAsync(context.Writer, id, false,
                            _ => Task.FromResult(_admin.GetSessionHistoryDetail(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "session.compact":
                        await RunAdminAsync(context.Writer, id, false,
                            ct => CompactSessionAsync(Params(request), context, ct), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "session.truncate":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.TruncateSession(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "session.fork":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.ForkSession(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "session.update":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.UpdateSession(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "session.move":
                        await RunAdminAsync(context.Writer, id, true, async ct =>
                        {
                            var moved = await _admin.MoveSessionAsync(Params(request), ct).ConfigureAwait(false);
                            lock (context.LegacyGate)
                            {
                                if (context.LegacySession?.Header.Id == moved) context.LegacySession = null;
                            }
                            return moved;
                        }, context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "session.archive":
                    {
                        var sessionId = request["params"]?["id"]?.GetValue<string>();
                        if (context.LegacySession?.Header.Id == sessionId)
                        {
                            context.LegacySession = null;
                        }
                        await RunAdminAsync(context.Writer, id, true,
                            ct => _admin.ArchiveSessionAsync(Params(request), ct), context.ConnectionCt).ConfigureAwait(false);
                        break;
                    }

                    case "session.delete":
                    {
                        var sessionId = request["params"]?["id"]?.GetValue<string>();
                        if (context.LegacySession?.Header.Id == sessionId)
                        {
                            context.LegacySession = null;
                        }
                        await RunAdminAsync(context.Writer, id, true,
                            ct => _admin.DeleteSessionAsync(Params(request), ct), context.ConnectionCt).ConfigureAwait(false);
                        break;
                    }

                    case "session.resume":
                    {
                        var sessionId = request["params"]?["id"]?.GetValue<string>();
                        if (string.IsNullOrEmpty(sessionId))
                        {
                            await WriteAsync(context.Writer, id, "error", "params.id is required", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        WorkspaceInfo workspace;
                        try { workspace = ResolveWorkspace(Params(request)); }
                        catch (DaemonRequestException ex)
                        {
                            await WriteAsync(context.Writer, id, "error", ex.Message, context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        var loaded = _runtime.Sessions.Load(workspace, sessionId);
                        if (loaded is null)
                            await WriteAsync(context.Writer, id, "error", $"Session {sessionId} not found", context.ConnectionCt).ConfigureAwait(false);
                        else
                        {
                            context.LegacySession = loaded;
                            await WriteAsync(context.Writer, id, "result", $"resumed {loaded.Header.Id}", context.ConnectionCt).ConfigureAwait(false);
                        }
                        break;
                    }

                    case "session.new":
                    {
                        WorkspaceInfo workspace;
                        try { workspace = ResolveWorkspace(Params(request)); }
                        catch (DaemonRequestException ex)
                        {
                            await WriteAsync(context.Writer, id, "error", ex.Message, context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        var parameters = Params(request);
                        if (parameters["worktree"]?.GetValue<bool>() == true && !_runtime.Worktrees.Enabled)
                        {
                            await WriteAsync(context.Writer, id, "error", "Git worktree 功能已在高级设置中禁用。", context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        AgentSession? created = null;
                        string? creationError = null;
                        await _adminGate.WaitAsync(context.ConnectionCt).ConfigureAwait(false);
                        try
                        {
                            var modelRef = _admin.ParseSessionModelRef(parameters["modelRef"]);
                            var target = _admin.ResolveSelection(workspace, modelRef);
                            var fallback = target is null ? ReasoningLevel.Auto : _admin.ResolveMainDefault(target);
                            var reasoningLevel = ParseReasoningLevel(parameters["reasoningLevel"], fallback);
                            var networkEnabled = parameters["networkEnabled"]?.GetValue<bool?>()
                                ?? _runtime.ConfigStore.Config.Agent.NetworkEnabled;
                            created = _runtime.Sessions.Create(workspace, reasoningLevel, networkEnabled, modelRef: modelRef,
                                approvalMode: parameters.ContainsKey("approvalMode") ? ParseApprovalMode(parameters, "approvalMode") : null);
                            context.LegacySession = created;
                        }
                        catch (DaemonRequestException ex) { creationError = ex.Message; }
                        finally { _adminGate.Release(); }
                        if (created is null)
                        {
                            await WriteAsync(context.Writer, id, "error", creationError!, context.ConnectionCt).ConfigureAwait(false);
                            break;
                        }
                        if (parameters["worktree"]?.GetValue<bool>() == true)
                            await _runtime.Worktrees.CreateAsync(workspace.Root, created.Header.Id,
                                parameters["baseRef"]?.GetValue<string>() ?? "HEAD", context.ConnectionCt).ConfigureAwait(false);
                        await WriteAsync(context.Writer, id, "result", created.Header.Id, context.ConnectionCt,
                            details: new JsonObject { ["approvalMode"] = created.Header.ApprovalMode }).ConfigureAwait(false);
                        break;
                    }

                    case "model.list":
                    {
                        var models = _runtime.Models.All().Select(m => m.Ref).ToList();
                        var json = JsonSerializer.Serialize(models, SeekClawJsonContext.Default.ListString);
                        await WriteAsync(context.Writer, id, "result", json, context.ConnectionCt).ConfigureAwait(false);
                        break;
                    }

                    case "model.switch":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.SwitchDefaultModel(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "model.defaults.import":
                        await RunAdminAsync(context.Writer, id, true,
                            _ => Task.FromResult(_admin.ImportReasoningPreferences(Params(request))), context.ConnectionCt).ConfigureAwait(false);
                        break;

                    case "doctor":
                    {
                        var checks = _runtime.Health.RunChecks(_runtime.Workspace);
                        var summary = string.Join("\n", checks.Select(c => $"{(c.Ok ? "[OK]" : "[FAIL]")} {c.Name}: {c.Detail}"));
                        await WriteAsync(context.Writer, id, "result", summary, context.ConnectionCt).ConfigureAwait(false);
                        break;
                    }

                    case "shutdown":
                        await StopTrackedTurnsAsync().ConfigureAwait(false);
                        foreach (var turn in context.ActiveTurns.Values) turn.TryCancel();
                        foreach (var turn in context.ActiveTurns.Values)
                            if (turn.Task is not null) await ObserveAsync(turn.Task).ConfigureAwait(false);
                        await WriteAsync(context.Writer, id, "bye", "", context.ConnectionCt).ConfigureAwait(false);
                        _shutdown.Cancel();
                        break;

                    default:
                        Func<CancellationToken, Task<string>>? optionalHandler = null;
                        ResolveOptionalRoute(method, request, ref optionalHandler);
                        if (optionalHandler is not null)
                            await RunAdminAsync(context.Writer, id, false, optionalHandler, context.ConnectionCt).ConfigureAwait(false);
                        else
                            await WriteAsync(context.Writer, id, "error", $"Unknown method: {method}", context.ConnectionCt).ConfigureAwait(false);
                        break;
                        }
    }

    private ExecutionBackendGate BackendGate => _runtime.BackendGate;

    // Optional providers supply routes and turns in their own compilation units.
    partial void ResolveOptionalRoute(string method, JsonObject request, ref Func<CancellationToken, Task<string>>? handler);
    partial void StartExternalTurn(ExecutionBackendLease lease, ActiveTurn turn, JsonObject parameters,
        string message, IReadOnlyList<ChatImageAttachment> images, long id, ConnectionContext context, ref Task? task);

    private static void ValidateExpectedBackend(JsonObject parameters, ExecutionBackend selected)
    {
        if (!parameters.ContainsKey("expectedBackend") && selected == ExecutionBackend.Native) return;
        var expected = TryGetString(parameters, "expectedBackend");
        if (parameters.ContainsKey("expectedBackend") && expected is not ("acp" or "native"))
            throw new DaemonRequestException("expectedBackend must be native or acp.");
        var current = selected == ExecutionBackend.Acp ? "acp" : "native";
        if (expected == current) return;
        var displayName = selected == ExecutionBackend.Acp ? "Antigravity ACP" : "SeekClaw";
        throw new DaemonRequestException($"The selected conversation backend is {displayName}. Review the current composer settings and retry your message.");
    }

    private async Task<string> WithNativeBackendAsync(Func<CancellationToken, Task<string>> execute, CancellationToken ct)
    {
        using var lease = BackendGate.EnterNative(ct);
        return await execute(ct).ConfigureAwait(false);
    }

    private async Task RunAdmittedTurnAsync(ExecutionBackendLease lease, ActiveTurn turn, JsonObject parameters,
        string message, IReadOnlyList<ChatImageAttachment> images, ReasoningLevel reasoning, long id, ConnectionContext context, bool resumeGoal)
    {
        using (lease)
        {
            if (lease.Backend != ExecutionBackend.Native)
            {
                Task? externalTurn = null;
                StartExternalTurn(lease, turn, parameters, message, images, id, context, ref externalTurn);
                if (externalTurn is null) throw new InvalidOperationException("The selected execution backend is unavailable.");
                await externalTurn.ConfigureAwait(false);
                return;
            }
            await RunTurnAsync(turn.Session, turn.Workspace, message, images, reasoning, id, context.Writer,
                turn.Cancellation.Token, context.ConnectionCt, turn.Steering, context.PendingApprovals, context.Browser,
                parameters["supportsUserQuestions"] is JsonValue support && support.TryGetValue<bool>(out var enabled) && enabled
                    ? (question, options, ct) => RequestUserAnswerAsync(context, id, turn.Session.Header.Id, question, options, ct)
                    : null,
                resumeGoal, turn.Tracking).ConfigureAwait(false);
        }
    }

    private void OnMcpStatusChanged() => _ = BroadcastMcpStatusAsync();

    /// <summary>
    /// Tells every connected client that a background MCP reconnect finished, so the
    /// server list can show real connection results without the client polling.
    /// </summary>
    private async Task BroadcastMcpStatusAsync()
    {
        try
        {
            await BroadcastAsync(0, "mcp.updated", "", _shutdown.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The daemon is shutting down or a client vanished mid-broadcast.
        }
    }

    private async Task BroadcastScheduleEventsAsync(EventBus events, CancellationToken ct)
    {
        var subscription = Subscribe();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await ForwardScheduleEventsAsync(subscription, ct).ConfigureAwait(false);
                if (!await subscription.Overflowed.ConfigureAwait(false)) return;

                // Reopen the subscription before taking the snapshot so any client that
                // registers after the snapshot can receive new broadcasts immediately.
                subscription.Dispose();
                subscription = Subscribe();
                foreach (var client in SnapshotClients())
                    _ = client.AbortAsync("daemon broadcast event backlog exceeded its limit");
            }
        }
        finally { subscription.Dispose(); }

        DaemonEventSubscription Subscribe() => events.SubscribeDaemon(BroadcastEventLimit, static evt => evt is
            DetachedSubAgentEvent or SubAgentTaskChangedEvent or SubAgentConcurrencyChangedEvent or ScheduledTaskUpdatedEvent
            or ScheduledTaskUpcomingEvent or ScheduledTaskCompletedEvent or ScheduledTaskRunEvent);
    }

    private async Task ForwardScheduleEventsAsync(DaemonEventSubscription subscription, CancellationToken ct)
    {
        await foreach (var evt in subscription.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (evt is SubAgentConcurrencyChangedEvent change)
            {
                await BroadcastSubAgentConcurrencyAsync(change, ct).ConfigureAwait(false);
                continue;
            }
            if (evt is DetachedSubAgentEvent detached)
            {
                var (name, data, activityDetails) = SubAgentPayload(detached.Activity);
                activityDetails["parentSessionId"] = detached.ParentSessionId;
                await BroadcastAsync(0, name, data, ct, activityDetails, detached.ParentSessionId).ConfigureAwait(false);
                continue;
            }
            if (evt is SubAgentTaskChangedEvent child)
            {
                var childDetails = new JsonObject
                {
                    ["parentSessionId"] = child.ParentSessionId,
                    ["taskId"] = child.TaskId,
                    ["status"] = child.Status,
                };
                if (child.RunId is { } runId) childDetails["runId"] = runId;
                if (child.BatchId is { } batchId) childDetails["batchId"] = batchId;
                if (child.SourceToolId is { } sourceToolId) childDetails["sourceToolId"] = sourceToolId;
                if (child.ChildSessionId is { } childSessionId) childDetails["childSessionId"] = childSessionId;
                if (child.ModelRef is { } model) childDetails["model"] = model;
                await BroadcastAsync(0, "subagent.updated", child.TaskId, ct, childDetails).ConfigureAwait(false);
                continue;
            }
            if (evt is ScheduledTaskUpdatedEvent)
            {
                await BroadcastAsync(0, "schedule.changed", "", _shutdown.Token).ConfigureAwait(false);
                continue;
            }
            if (evt is ScheduledTaskRunEvent run)
            {
                var runDetails = new JsonObject
                {
                    ["taskId"] = run.TaskId,
                    ["name"] = run.Name,
                    ["phase"] = run.Phase,
                };
                if (!string.IsNullOrWhiteSpace(run.SessionId)) runDetails["sessionId"] = run.SessionId;
                if (!string.IsNullOrWhiteSpace(run.Status)) runDetails["status"] = run.Status;
                await BroadcastAsync(0, "schedule.run", run.Name, ct, runDetails).ConfigureAwait(false);
                continue;
            }
            if (evt is ScheduledTaskUpcomingEvent upcoming)
            {
                var upcomingDetails = new JsonObject
                {
                    ["taskId"] = upcoming.TaskId,
                    ["name"] = upcoming.Name,
                    ["runAt"] = upcoming.RunAt.ToString("O"),
                };
                await BroadcastAsync(0, "schedule.upcoming", upcoming.Name, ct, upcomingDetails)
                    .ConfigureAwait(false);
                continue;
            }
            if (evt is not ScheduledTaskCompletedEvent schedule) continue;
            var details = new JsonObject
            {
                ["taskId"] = schedule.TaskId,
                ["name"] = schedule.Name,
                ["status"] = schedule.Status,
            };
            if (!string.IsNullOrWhiteSpace(schedule.SessionId)) details["sessionId"] = schedule.SessionId;
            if (!string.IsNullOrWhiteSpace(schedule.Error)) details["error"] = schedule.Error;
            await BroadcastAsync(0, "schedule.updated", schedule.TaskId, ct, details).ConfigureAwait(false);
        }
    }

    private Task BroadcastAsync(
        long id,
        string eventName,
        string data,
        CancellationToken ct,
        JsonObject? details = null,
        string? sessionId = null)
    {
        ct.ThrowIfCancellationRequested();
        var clients = SnapshotClients();
        if (clients.Length == 0) return Task.CompletedTask;
        var frame = CreateResponse(id, eventName, data, sessionId, details);
        foreach (var client in clients) client.Post(frame);
        return Task.CompletedTask;
    }

    private ConnectionOutput[] SnapshotClients()
    {
        lock (_clientsGate) return _clients.Values.ToArray();
    }

    private long RegisterClient(ConnectionOutput writer)
    {
        var clientId = Interlocked.Increment(ref _nextClientId);
        lock (_clientsGate) _clients[clientId] = writer;
        return clientId;
    }

    private void UnregisterClient(long clientId)
    {
        lock (_clientsGate) _clients.Remove(clientId);
    }

    private static async Task<string> RequestUserAnswerAsync(
        ConnectionContext context, long turnId, string sessionId, string question,
        IReadOnlyList<string> options, CancellationToken ct)
    {
        using var connected = CancellationTokenSource.CreateLinkedTokenSource(ct, context.ConnectionCt);
        ct = connected.Token;
        var questionId = Guid.NewGuid().ToString("N");
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.PendingQuestions[questionId] = pending;
        try
        {
            var payload = new JsonObject
            {
                ["questionId"] = questionId,
                ["question"] = question,
                ["options"] = new JsonArray(options.Select(option => (JsonNode?)JsonValue.Create(option)).ToArray()),
            };
            await WriteAsync(context.Writer, turnId, "question_request",
                payload.ToJsonString(), ct, sessionId).ConfigureAwait(false);
            return await pending.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            context.PendingQuestions.TryRemove(questionId, out _);
            if (!context.ConnectionCt.IsCancellationRequested)
            {
                try
                {
                    await WriteAsync(context.Writer, turnId, "question_resolved",
                        new JsonObject { ["questionId"] = questionId }.ToJsonString(), context.ConnectionCt, sessionId).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
            }
        }
    }

    private async Task RunTurnAsync(
        AgentSession session,
        WorkspaceInfo workspace,
        string message,
        IReadOnlyList<ChatImageAttachment> images,
        ReasoningLevel reasoningLevel,
        long id,
        ConnectionOutput writer,
        CancellationToken turnCt,
        CancellationToken connectionCt,
        AgentSteeringQueue steering,
        ConcurrentDictionary<string, PendingApproval> pendingApprovals,
        DesktopBrowserBridge browser,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<string>>? askUser,
        bool resumeGoal, TrackedTurn? tracking)
    {
        // Unique per-turn identity for file write-lock ownership; released when the
        // turn ends even if a tool was interrupted before its own finally ran.
        var owner = $"{session.Header.Id}/{Guid.NewGuid().ToString("N")[..8]}";
        SeekClawRuntime? turnRuntime = null;
        DaemonEventSubscription? subscription = null;
        var overflowWatcher = Task.CompletedTask;
        var sessionUsage = new SessionUsageAccumulator();
        var forwarder = Task.CompletedTask;
        Task? titleTask = null;
        var mayNameSession = !resumeGoal && session.Header.ParentSessionId is null;
        var titleInput = SessionTitleGenerator.GetUserText(message);
        var hasTitleInput = !string.IsNullOrWhiteSpace(titleInput);
        var deferredTitle = mayNameSession && session.Header.TitleSource is "pending" or "input"
            ? new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        AgentTurnResult? result = null;
        Exception? failure = null;

        try
        {
            try
            {
                turnRuntime = _useIsolatedTurnRuntime
                    ? SeekClawRuntime.CreateIsolated(workspace, _fileLocks, owner, services =>
                      {
                          // Register the process-wide instances AFTER the default type
                          // registrations so DI resolves these for every turn.
                          services.AddSingleton<ILlmHttpFactory>(_sharedHttp);
                          services.AddSingleton(_sharedBreaker);
                          _runtime.ShareTaskServices(services);
                          if (browser.Enabled) services.AddSingleton<IBrowserBridge>(browser);
                      })
                    : null;
                var runtime = turnRuntime ?? _runtime;
                subscription = ((EventBus)runtime.Events).SubscribeDaemon(TurnEventLimit);
                overflowWatcher = AbortOnTurnEventOverflowAsync(subscription, writer);
                forwarder = ForwardEventsAsync(
                    subscription, writer, id, session.Header.Id, connectionCt, sessionUsage,
                    _useIsolatedTurnRuntime ? _runtime.Events : null, tracking,
                    hasTitleInput && deferredTitle is not null ? () => deferredTitle.TrySetResult(titleInput) : null);

                runtime.Prompts.SetWorkspaceRoot(workspace.IsGlobal ? null : workspace.PromptsDir);
                runtime.Skills.Attach(workspace);

                if (_runTurn is null)
                {
                    runtime.Approvals.SetHandler((request, approvalCt) => RequestToolApprovalAsync(
                        request, id, session.Header.Id, writer, pendingApprovals, connectionCt, approvalCt));
                }

                result = _runTurn is null
                    ? await runtime.Agent.RunTurnAsync(
                        session, workspace, message, turnCt, reasoningLevel, images, steering,
                        turnRequestId: id.ToString(), pinSessionModel: true,
                        onModelRouteReady: pinnedModel =>
                        {
                            if (deferredTitle is null || session.Header.TitleSource is not ("pending" or "input")) return;
                            // Reserve now, but give the primary request the first slot on the provider.
                            if (hasTitleInput || session.Messages.Count == 1)
                                titleTask = GenerateSessionTitleAsync(session, workspace, deferredTitle.Task,
                                    hasTitleInput ? connectionCt : turnCt, pinnedModel, fromAssistantReply: !hasTitleInput);
                        }, askUser: askUser, resumeGoal: resumeGoal).ConfigureAwait(false)
                    : await _runTurn(session, workspace, message, turnCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (turnCt.IsCancellationRequested)
            {
                result = new AgentTurnResult("", true, null);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                steering.Complete();
                CancelPendingApprovals(pendingApprovals, id);
                subscription?.Dispose();
                await overflowWatcher.ConfigureAwait(false);
                try { await forwarder.ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
                if (sessionUsage.HasActivity)
                {
                    try
                    {
                        var persisted = _runtime.Sessions.RecordUsage(workspace, session.Header.Id, sessionUsage.ToUsage());
                        session.Header.LlmRounds = persisted.LlmRounds;
                        session.Header.ExecutionSteps = persisted.ExecutionSteps;
                        session.Header.InputTokens = persisted.InputTokens;
                        session.Header.TotalInputTokens = persisted.TotalInputTokens;
                        session.Header.CachedInputTokens = persisted.CachedInputTokens;
                        session.Header.OutputTokens = persisted.OutputTokens;
                        session.Header.OutputElapsedMs = persisted.OutputElapsedMs;
                        session.Header.UpdatedAt = persisted.UpdatedAt;
                    }
                    catch
                    {
                        // Usage persistence must not fail the turn.
                    }
                }
                _fileLocks.ReleaseAll(owner);
            }

            if (tracking is not null)
                FinishTrackedTurn(tracking, failure is not null || result?.Error is not null ? "error"
                    : result?.Cancelled == true ? "cancelled" : result?.Paused == true ? "paused" : "done");
            var terminalDetails = tracking is null
                ? null
                : new JsonObject { ["executionId"] = tracking.ExecutionIdText };

            try
            {
                if (failure is not null)
                    await WriteAsync(writer, id, "error", failure.Message, connectionCt, session.Header.Id,
                        terminalDetails).ConfigureAwait(false);
                else if (result!.Cancelled)
                    await WriteAsync(writer, id, "cancelled", result.Text, connectionCt, session.Header.Id,
                        terminalDetails).ConfigureAwait(false);
                else
                    await WriteAsync(writer, id,
                        result.Error is null ? "done" : "error",
                        result.Error ?? result.Text, connectionCt, session.Header.Id,
                        terminalDetails).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // The client disconnected while the turn was ending.
            }

            finally
            {
                deferredTitle?.TrySetResult(failure is null && !turnCt.IsCancellationRequested && result?.Error is null
                    ? hasTitleInput ? titleInput : result?.TitleReply : null);
            }

            if (titleTask is not null)
                await titleTask.ConfigureAwait(false);
            else if (!hasTitleInput && mayNameSession && session.Header.TitleSource is "pending" or "input"
                && !_titlesInFlight.ContainsKey(session.Scope + ":" + session.Header.Id))
                await BroadcastAsync(0, "session.title", "", connectionCt,
                    new JsonObject { ["sessionId"] = session.Header.Id, ["generating"] = false }).ConfigureAwait(false);

            // Post-turn maintenance (cross-session memory extraction) is an extra model round
            // trip. The terminal response above already released the client, so draining it here
            // keeps the memory write ordered before the next turn without adding latency.
            if (result?.Maintenance is { } maintenance)
            {
                try
                {
                    await maintenance.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best-effort: maintenance failures never change the finished turn's outcome.
                }
            }
        }
        finally
        {
            deferredTitle?.TrySetResult(null);
            if (turnRuntime is not null)
                await turnRuntime.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task GenerateSessionTitleAsync(
        AgentSession session, WorkspaceInfo workspace, Task<string?> titleInput, CancellationToken ct, ModelInfo? pinnedModel,
        bool fromAssistantReply = false)
    {
        var key = session.Scope + ":" + session.Header.Id;
        if (!_titlesInFlight.TryAdd(key, 0)) return;
        var details = new JsonObject { ["sessionId"] = session.Header.Id };
        try
        {
            var prompt = await titleInput.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(prompt) || ct.IsCancellationRequested) return;
            details["generating"] = true;
            await BroadcastAsync(0, "session.title", "", ct, details).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var title = await SessionTitleGenerator.GenerateAsync(
                _runtime.Providers, workspace, prompt, timeout.Token, pinnedModel, fromAssistantReply).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (title is not null && _runtime.Sessions.TrySetGeneratedTitle(workspace, session.Header.Id, title) is { } saved)
            {
                session.Header.Title = saved.Title;
                session.Header.TitleSource = saved.TitleSource;
                details["title"] = saved.Title;
            }
        }
        catch (Exception)
        {
            // A title is optional. Provider failures and deletion/rename races
            // must not fail a turn or leave the client in an endless loading state.
        }
        finally
        {
            details["generating"] = false;
            try { await BroadcastAsync(0, "session.title", "", _shutdown.Token, details).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
            finally { _titlesInFlight.TryRemove(key, out _); }
        }
    }

    private static async ValueTask<ToolApprovalDecision> RequestToolApprovalAsync(
        ToolApprovalRequest request,
        long turnId,
        string sessionId,
        ConnectionOutput writer,
        ConcurrentDictionary<string, PendingApproval> pendingApprovals,
        CancellationToken connectionCt,
        CancellationToken approvalCt,
        string? backend = null)
    {
        var background = request.SessionId != sessionId
            && !string.Equals(request.TurnRequestId, turnId.ToString(), StringComparison.Ordinal);
        var approvalId = background ? $"background:{request.SessionId}:{request.CallId}" : $"{turnId}:{request.CallId}";
        var completion = new TaskCompletionSource<ToolApprovalDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingApproval(approvalId, request.CallId, sessionId, completion, backend);
        if (!pendingApprovals.TryAdd(approvalId, pending))
        {
            return ToolApprovalDecision.Deny("A duplicate approval request is already pending.");
        }

        try
        {
            var arguments = request.ArgumentsJson.Length > 20_000
                ? request.ArgumentsJson[..20_000] + "\n… [arguments truncated]"
                : request.ArgumentsJson;
            var details = new JsonObject
            {
                ["approvalId"] = approvalId,
                ["callId"] = request.CallId,
                ["toolName"] = request.ToolName,
                ["summary"] = request.ArgumentSummary,
                ["arguments"] = arguments,
                ["mode"] = request.Mode.ToModeString(),
                ["mutating"] = request.Mutating,
                ["requiresNetwork"] = request.RequiresNetwork,
                ["isMcp"] = request.IsMcp,
                ["singleUse"] = request.SingleUse,
                ["requestId"] = turnId,
                ["background"] = background,
                ["childSessionId"] = background ? request.SessionId : null,
            };
            if (backend is not null) details["backend"] = backend;
            await WriteAsync(writer, background ? 0 : turnId, "approval_request", request.ToolName,
                connectionCt, sessionId, details).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(approvalCt, connectionCt);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                return await completion.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (connectionCt.IsCancellationRequested && !approvalCt.IsCancellationRequested)
            {
                if (pendingApprovals.TryRemove(approvalId, out _))
                    return ToolApprovalDecision.Deny("The approval client disconnected.");
                return await completion.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!approvalCt.IsCancellationRequested && !connectionCt.IsCancellationRequested)
            {
                // Timeout and agent.approve race to remove the same pending entry. Only the
                // winner may decide the outcome; otherwise the client can receive "approved"
                // while the tool has already observed a timeout denial.
                if (pendingApprovals.TryRemove(approvalId, out _))
                    return ToolApprovalDecision.Deny("Timed out waiting for user approval.");
                return await completion.Task.ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException
            || (ex is OperationCanceledException && connectionCt.IsCancellationRequested && !approvalCt.IsCancellationRequested))
        {
            if (pendingApprovals.TryRemove(approvalId, out _))
                return ToolApprovalDecision.Deny("The approval client disconnected.");
            return await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            pendingApprovals.TryRemove(approvalId, out _);
        }
    }

    private static void CancelPendingApprovals(
        ConcurrentDictionary<string, PendingApproval> pendingApprovals, long turnId)
    {
        var prefix = $"{turnId}:";
        foreach (var pair in pendingApprovals)
        {
            if (!pair.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (pendingApprovals.TryRemove(pair.Key, out var pending))
                pending.Completion.TrySetResult(ToolApprovalDecision.Deny("The agent turn ended before approval."));
        }
    }

    private static async Task ForwardEventsAsync(
        DaemonEventSubscription subscription,
        ConnectionOutput writer,
        long id,
        string sessionId,
        CancellationToken ct,
        SessionUsageAccumulator usage,
        IEventBus? sharedEvents = null,
        TrackedTurn? tracking = null,
        Action? firstOutput = null)
    {
        var background = tracking?.Background == true;
        await foreach (var evt in subscription.ReadAllAsync(background ? CancellationToken.None : ct).ConfigureAwait(false))
        {
            // Turn runtimes have their own event bus; invalidate cards in every
            // connected client through the daemon's shared broadcast subscription.
            if (evt is ScheduledTaskUpdatedEvent)
            {
                sharedEvents?.Publish(evt);
                continue;
            }
            AccumulateSessionUsage(usage, evt);
            if (firstOutput is not null && evt is ThinkingDeltaEvent or AssistantTextDeltaEvent or ToolCallStartedEvent)
            {
                firstOutput();
                firstOutput = null;
            }
            tracking?.Observe(evt);
            if (background && ct.IsCancellationRequested) continue;
            // ErrorEvent is a runtime diagnostic, not a terminal protocol response. The turn
            // result below sends the final `error` envelope with the provider's full detail.
            // Forwarding this event as `error` would terminate desktop clients early and lose
            // ErrorEvent.Detail (for example the HTTP status and API response message).
            var payload = evt switch
            {
                AssistantTextDeltaEvent delta => (Name: (string?)"delta", Data: delta.Delta, Details: (JsonObject?)null),
                AssistantStreamResetEvent reset => (
                    Name: (string?)"stream_reset", Data: reset.ModelRef,
                    Details: new JsonObject
                    {
                        ["textLength"] = reset.TextLength,
                        ["thinkingLength"] = reset.ThinkingLength,
                        ["contextCompactionRetry"] = reset.ContextCompactionRetry,
                    }),
                ProviderRetryEvent retry => (
                    Name: (string?)"provider_retry", Data: retry.Reason,
                    Details: new JsonObject
                    {
                        ["modelRef"] = retry.ModelRef,
                        ["attempt"] = retry.Attempt,
                        ["delayMs"] = retry.Delay.TotalMilliseconds,
                    }),
                ThinkingDeltaEvent thinking => (Name: (string?)"thinking", Data: thinking.Delta, Details: (JsonObject?)null),
                ThinkingCompletedEvent => (Name: (string?)"thinking_done", Data: "", Details: (JsonObject?)null),
                UserSteerEvent steer => (Name: (string?)"steer", Data: steer.Instruction, Details: (JsonObject?)null),
                StatusEvent status => (
                    Name: (string?)"status",
                    Data: status.Status,
                    Details: string.IsNullOrWhiteSpace(status.Detail)
                        ? null
                        : new JsonObject { ["detail"] = status.Detail }),
                ToolCallStartedEvent tool => (
                    Name: (string?)"tool_start",
                    Data: tool.ToolName,
                    Details: new JsonObject
                    {
                        ["callId"] = tool.CallId,
                        ["summary"] = tool.ArgumentSummary,
                        ["argumentsJson"] = tool.ArgumentsJson,
                        ["batchId"] = tool.ToolBatchId,
                    }),
                ToolCallCompletedEvent tool => (
                    Name: (string?)"tool_done",
                    Data: tool.ResultSummary,
                    Details: new JsonObject
                    {
                        ["callId"] = tool.CallId,
                        ["success"] = tool.Success,
                        ["durationMs"] = tool.Duration.TotalMilliseconds,
                        ["output"] = tool.Output,
                        ["content"] = tool.Content?.DeepClone(),
                        ["structuredContent"] = tool.StructuredContent?.DeepClone(),
                        ["metadata"] = tool.Metadata?.DeepClone(),
                        ["widgets"] = tool.Widgets is null ? null : JsonSerializer.SerializeToNode(tool.Widgets,
                            SeekClawJsonContext.Compact.IReadOnlyListConversationWidget),
                    }),
                FileDiffEvent diff => (
                    Name: (string?)"file_diff",
                    Data: diff.FilePath,
                    Details: new JsonObject
                    {
                        ["callId"] = diff.CallId,
                        ["diff"] = diff.UnifiedDiff,
                    }),
                ModelInvocationStartedEvent model => (
                    Name: (string?)"model_start",
                    Data: $"{model.ProviderId}/{model.ModelId}",
                    Details: new JsonObject
                    {
                        ["provider"] = model.ProviderId,
                        ["model"] = model.ModelId,
                        ["step"] = model.Step,
                    }),
                UsageRecordedEvent tokenEvent => (
                    Name: (string?)"usage",
                    Data: $"{tokenEvent.ProviderId}/{tokenEvent.ModelId}",
                    Details: UsageDetailsJson(tokenEvent)),
                ContextUsageUpdatedEvent contextEvent => (
                    Name: (string?)"context_usage",
                    Data: contextEvent.ContextUsage.ModelRef,
                    Details: new JsonObject { ["contextUsage"] = ContextUsageJson(contextEvent.ContextUsage) }),
                WorkflowEvent workflow => (
                    Name: (string?)"workflow",
                    Data: workflow.Label,
                    Details: new JsonObject
                    {
                        ["step"] = workflow.Step,
                        ["kind"] = workflow.Kind,
                        ["label"] = workflow.Label,
                        ["detail"] = workflow.Detail,
                    }),
                SessionGoalChangedEvent goal => (
                    Name: (string?)"goal.updated", Data: "", Details: goal.Goal.ToJson()),
                PlanUpdatedEvent plan => (
                    Name: (string?)"plan_update",
                    Data: plan.StepsJson,
                    Details: new JsonObject
                    {
                        ["steps"] = JsonNode.Parse(plan.StepsJson),
                        ["explanation"] = plan.Explanation,
                    }),
                SubAgentActivityEvent { Detached: false } activity => SubAgentPayload(activity),
                WarningEvent warning => (
                    Name: (string?)"warning",
                    Data: warning.Message,
                    Details: (JsonObject?)null),
                _ => (Name: (string?)null, Data: "", Details: (JsonObject?)null),
            };
            if (payload.Name is not null)
            {
                try { await WriteAsync(writer, id, payload.Name, payload.Data, ct, sessionId, payload.Details).ConfigureAwait(false); }
                catch (Exception ex) when (background && ex is OperationCanceledException or IOException or ObjectDisposedException)
                {
                    // Continue collecting usage and live state after the original pipe closes.
                }
            }
        }
    }

    internal static (string Name, string Data, JsonObject Details) SubAgentPayload(SubAgentActivityEvent activity)
    {
        var details = new JsonObject();
        if (activity.BatchId is { } batchId) details["batchId"] = batchId;
        if (activity.SourceToolId is { } sourceToolId) details["sourceToolId"] = sourceToolId;
        if (activity.RunId is { } runId) details["runId"] = runId;

        void SetIdentity(string id, string role, string? name, string? childSessionId, string? model)
        {
            details["subAgentId"] = id;
            details["role"] = role;
            details["name"] = name;
            if (childSessionId is not null) details["childSessionId"] = childSessionId;
            if (model is not null) details["model"] = model;
        }

        switch (activity)
        {
            case SubAgentStartedEvent started:
                SetIdentity(started.SubAgentId, started.Role, started.Name, started.ChildSessionId, started.ModelRef);
                details["startedAt"] = started.Timestamp.ToUnixTimeMilliseconds();
                return ("subagent_start", started.TaskPrompt, details);
            case SubAgentProgressEvent progress:
                SetIdentity(progress.SubAgentId, progress.Role, progress.Name, progress.ChildSessionId, progress.ModelRef);
                details["detail"] = progress.Detail;
                details["kind"] = progress.Kind;
                details["delta"] = progress.Delta;
                if (progress.Tool is { } tool)
                    details["tool"] = new JsonObject
                    {
                        ["id"] = tool.CallId,
                        ["callId"] = tool.CallId,
                        ["name"] = tool.Name,
                        ["detail"] = tool.Detail,
                        ["input"] = tool.Input,
                        ["output"] = tool.Output,
                        ["state"] = tool.State,
                        ["filePath"] = tool.FilePath,
                        ["diff"] = tool.Diff,
                    };
                return ("subagent_progress", progress.Status, details);
            case SubAgentCompletedEvent done:
                SetIdentity(done.SubAgentId, done.Role, done.Name, done.ChildSessionId, done.ModelRef);
                details["success"] = done.Success;
                details["cancelled"] = done.Cancelled;
                if (done.Output is { } output) details["output"] = output;
                details["elapsedMs"] = done.Elapsed.TotalMilliseconds;
                return ("subagent_done", done.Summary, details);
            default:
                throw new ArgumentOutOfRangeException(nameof(activity));
        }
    }

    private static JsonObject UsageDetailsJson(UsageRecordedEvent usage)
    {
        var details = new JsonObject
        {
            ["provider"] = usage.ProviderId,
            ["model"] = usage.ModelId,
            ["inputTokens"] = usage.InputTokens,
            ["outputTokens"] = usage.OutputTokens,
            ["totalInputTokens"] = usage.TotalInputTokens,
            ["cachedInputTokens"] = usage.CachedInputTokens,
            ["elapsedMs"] = usage.Elapsed.TotalMilliseconds,
        };
        if (usage.ContextUsage is { } contextUsage)
            details["contextUsage"] = ContextUsageJson(contextUsage);
        if (usage.RequestUsage is { } requestUsage)
            details["requestUsage"] = JsonSerializer.SerializeToNode(requestUsage, SeekClawJsonContext.Compact.MainRequestUsage);
        else if (usage.ContextUsage is not null)
            details["requestUsage"] = null; // Context-only telemetry, e.g. the auxiliary wrap-up summary.
        if (usage.OutputElapsedMs is { } outputElapsedMs)
            details["outputElapsedMs"] = outputElapsedMs;
        return details;
    }

    internal static JsonNode? ContextUsageJson(ContextUsage? usage) => usage is null ? null
        : JsonSerializer.SerializeToNode(usage, SeekClawJsonContext.Compact.ContextUsage);

    private static void AccumulateSessionUsage(SessionUsageAccumulator usage, RuntimeEvent evt)
    {
        switch (evt)
        {
            case ModelInvocationStartedEvent:
                usage.LlmRounds++;
                break;
            case WorkflowEvent workflow:
                if (workflow.Step > usage.LastWorkflowStep)
                {
                    usage.ExecutionSteps += workflow.Step - usage.LastWorkflowStep;
                    usage.LastWorkflowStep = workflow.Step;
                }
                break;
            case UsageRecordedEvent token:
                usage.InputTokens += token.InputTokens;
                usage.TotalInputTokens += token.TotalInputTokens;
                usage.CachedInputTokens += token.CachedInputTokens;
                usage.OutputTokens += token.OutputTokens;
                usage.OutputElapsedMs += (long)(token.OutputElapsedMs ?? token.Elapsed.TotalMilliseconds);
                break;
        }
    }

    private string HandleGoalRequest(JsonObject parameters, bool pause, ConnectionContext context)
    {
        var sessionId = TryGetString(parameters, "sessionId");
        if (string.IsNullOrWhiteSpace(sessionId)) throw new DaemonRequestException("params.sessionId is required");
        var workspace = ResolveWorkspace(parameters);
        var goal = _runtime.Goals.Get(workspace, sessionId);
        if (!pause) return goal?.ToJson().ToJsonString() ?? "null";
        if (goal is null || goal.Id != TryGetString(parameters, "goalId"))
            throw new DaemonRequestException("The goal has changed. Reload it before pausing.");
        if (goal.Status == SessionGoal.Paused) return goal.ToJson().ToJsonString();
        var paused = _runtime.Goals.Pause(workspace, sessionId, goal.Id, "已由用户暂停。")
            ?? throw new DaemonRequestException("The goal no longer has an active execution.");
        var scope = Data.SeekClawDatabase.ScopeKey(workspace);
        foreach (var tracked in _trackedTurns.Values)
            if (tracked.Key.SessionId == sessionId && tracked.Key.Scope == scope)
                tracked.Turn.TryCancel();
        foreach (var turn in context.ActiveTurns.Values)
        {
            if (turn.Session.Header.Id == sessionId && turn.Session.Scope == scope)
                turn.TryCancel();
        }
        return paused.ToJson().ToJsonString();
    }

    private WorkspaceInfo ResolveWorkspace(JsonObject parameters)
    {
        if (parameters["global"]?.GetValue<bool?>() == true)
            return _globalWorkspace;

        var path = parameters["workspace"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(path))
            return _runtime.Workspace;

        if (SshPath.TryParse(path, out var connId, out var remotePath))
        {
            var profile = _runtime.SshConnections.Get(connId)
                          ?? throw new DaemonRequestException($"未找到对应的 SSH 连接配置: {connId}");
            return _runtime.Workspaces.CreateSsh(profile, remotePath);
        }

        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new DaemonRequestException($"Invalid workspace path: {ex.Message}");
        }

        if (!Directory.Exists(fullPath))
            throw new DaemonRequestException($"Workspace directory not found: {fullPath}");
        return _runtime.AttachProjectWorkspaceFolders(_runtime.Workspaces.Detect(fullPath), fullPath);
    }

    private static IReadOnlyList<ChatImageAttachment> ParseImages(JsonNode? node)
    {
        if (node is null) return [];
        if (node is not JsonArray array)
            throw new DaemonRequestException("params.images must be an array");
        if (array.Count > MaxImageCount)
            throw new DaemonRequestException($"A turn supports at most {MaxImageCount} images");

        var images = new List<ChatImageAttachment>(array.Count);
        long totalBytes = 0;
        foreach (var item in array)
        {
            if (item is not JsonObject image)
                throw new DaemonRequestException("Each params.images item must be an object");
            var id = image["id"]?.GetValue<string>()?.Trim();
            var name = image["name"]?.GetValue<string>()?.Trim();
            var mediaType = image["mediaType"]?.GetValue<string>()?.Trim().ToLowerInvariant();
            var data = image["data"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(data))
                throw new DaemonRequestException("Each image requires name and base64 data");
            if (mediaType is null || !SupportedImageTypes.Contains(mediaType))
                throw new DaemonRequestException($"Unsupported image type for {name}: {mediaType ?? "unknown"}");
            if (data.Length > ((MaxImageBytes + 2L) / 3L * 4L) + 4L)
                throw new DaemonRequestException($"Image {name} exceeds the {MaxImageBytes / 1024 / 1024} MB limit");

            byte[] decoded;
            try { decoded = Convert.FromBase64String(data); }
            catch (FormatException)
            {
                throw new DaemonRequestException($"Image {name} contains invalid base64 data");
            }
            if (decoded.Length > MaxImageBytes)
                throw new DaemonRequestException($"Image {name} exceeds the {MaxImageBytes / 1024 / 1024} MB limit");
            totalBytes += decoded.Length;
            if (totalBytes > MaxTotalImageBytes)
                throw new DaemonRequestException(
                    $"Images exceed the {MaxTotalImageBytes / 1024 / 1024} MB total limit");

            var safeName = new string(name.Replace('\\', '/').Split('/').Last()
                .Where(character => !char.IsControl(character)).Take(180).ToArray());
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "image";
            images.Add(new ChatImageAttachment(
                string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id[..Math.Min(id.Length, 128)],
                safeName,
                mediaType,
                data,
                decoded.Length));
        }
        return images;
    }

    private AgentSession LoadTurnSession(
        WorkspaceInfo workspace,
        string? requestedSessionId,
        ref AgentSession? legacySession)
    {
        if (!string.IsNullOrWhiteSpace(requestedSessionId))
        {
            var loaded = _runtime.Sessions.Load(workspace, requestedSessionId);
            return loaded ?? throw new DaemonRequestException($"Session {requestedSessionId} not found");
        }

        if (legacySession is not null && SessionBelongsTo(legacySession, workspace)
            && _runtime.Sessions.Load(workspace, legacySession.Header.Id) is { } refreshed)
            return legacySession = refreshed;

        legacySession = _runtime.Sessions.LoadLatest(workspace)
                        ?? _runtime.Sessions.Create(workspace);
        return legacySession;
    }

    private sealed class ActiveTurn(
        AgentSession session,
        WorkspaceInfo workspace,
        CancellationTokenSource cancellation,
        ExecutionBackend backend)
    {
        public ExecutionBackend Backend { get; } = backend;
        public AgentSession Session { get; } = session;
        public WorkspaceInfo Workspace { get; } = workspace;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public ActiveTurnIdentity Identity { get; } = new();
        public AgentSteeringQueue Steering { get; } = new();
        public TrackedTurn? Tracking { get; set; }
        public Task? Task { get; set; }

        public void TryCancel()
        {
            if (Identity.Phase == ActiveTurnPhase.Completed) return;
            try { Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private sealed class PendingApproval(
        string approvalId,
        string callId,
        string sessionId,
        TaskCompletionSource<ToolApprovalDecision> completion,
        string? backend)
    {
        public string? Backend { get; } = backend;
        public string ApprovalId { get; } = approvalId;
        public string CallId { get; } = callId;
        public string SessionId { get; } = sessionId;
        public TaskCompletionSource<ToolApprovalDecision> Completion { get; } = completion;
    }

    private string CurrentMode(WorkspaceInfo workspace, string? approvalMode = null) =>
        AgentModeExtensions.ResolveApprovalMode(approvalMode, workspace.Config?.Mode, _runtime.ConfigStore.Config.Agent.Mode).ToModeString();

    private string GetMode(JsonObject parameters)
    {
        var workspace = ResolveWorkspace(parameters);
        return parameters.ContainsKey("sessionId")
            ? CurrentMode(workspace, GetModeSession(parameters, workspace).ApprovalMode)
            : CurrentMode(workspace);
    }

    private SessionHeader GetModeSession(JsonObject parameters, WorkspaceInfo workspace)
    {
        var sessionId = TryGetString(parameters, "sessionId");
        if (string.IsNullOrWhiteSpace(sessionId)) throw new DaemonRequestException("params.sessionId is required.");
        return _runtime.Sessions.GetHeader(workspace, sessionId)
            ?? throw new DaemonRequestException($"Session {sessionId} not found");
    }

    private async Task<string> SwitchModeAsync(JsonObject parameters, CancellationToken ct)
    {
        var mode = ParseApprovalMode(parameters, "mode");
        var workspace = ResolveWorkspace(parameters);
        if (parameters.ContainsKey("sessionId"))
        {
            var header = GetModeSession(parameters, workspace);
            using var lease = await _runtime.Turns.TryAcquireAsync(
                _runtime.Database.FilePath + "|" + Data.SeekClawDatabase.ScopeKey(workspace) + "|" + header.Id, ct).ConfigureAwait(false)
                ?? throw new DaemonRequestException("Wait for the current turn to complete before changing its approval mode.");
            header = GetModeSession(parameters, workspace);
            if (header.ParentSessionId is not null || header.Archived)
                throw new DaemonRequestException("Approval mode can only be changed for an active user conversation.");
            using var transition = _runtime.SubAgentTasks.BeginApprovalModeChange(header.Id, AgentModeExtensions.Parse(mode));
            _runtime.Sessions.UpdateMetadata(workspace, header.Id, approvalMode: mode);
            return mode;
        }

        var explicitWorkspace = parameters.ContainsKey("workspace");
        var explicitGlobal = parameters["global"]?.GetValue<bool?>() == true;
        if (explicitWorkspace && explicitGlobal)
            throw new DaemonRequestException("Specify one default approval scope.");
        if (explicitWorkspace && string.IsNullOrWhiteSpace(TryGetString(parameters, "workspace")))
            throw new DaemonRequestException("params.workspace is required.");
        var updateWorkspace = !explicitGlobal && !workspace.IsGlobal && (explicitWorkspace || workspace.Config is not null);
        if (_runtime.Sessions is SessionStore store)
            store.PreserveLegacyApprovalModes(workspace, !explicitWorkspace, updateWorkspace);
        if (!explicitWorkspace)
        {
            _runtime.ConfigStore.Config.Agent.Mode = mode;
            _runtime.ConfigStore.Save();
        }
        if (!updateWorkspace) return mode;
        var workspaceConfig = workspace.Config ?? new WorkspaceConfig();
        workspaceConfig.Mode = mode;
        Directory.CreateDirectory(workspace.SeekClawDir);
        File.WriteAllText(workspace.ConfigFile, JsonSerializer.Serialize(workspaceConfig, SeekClawJsonContext.Default.WorkspaceConfig));
        if (Data.SeekClawDatabase.ScopeKey(workspace) == Data.SeekClawDatabase.ScopeKey(_runtime.Workspace)
            && !workspace.IsSsh && !ReferenceEquals(workspace, _runtime.Workspace))
            _runtime.RefreshWorkspace(workspace.Root);
        return mode;
    }

    private static string ParseApprovalMode(JsonObject parameters, string key)
    {
        if (AgentModeExtensions.TryParse(TryGetString(parameters, key), out var mode)) return mode.ToModeString();
        throw new DaemonRequestException($"params.{key} must be one of: manual, guardrail, full, edit, plan, readonly, auto");
    }

    private static ReasoningLevel ParseReasoningLevel(JsonNode? node, ReasoningLevel fallback)
    {
        return node is null ? fallback.NormalizeUserSelection() : DaemonAdminApi.ParseUserReasoningSelection(node);
    }

    private string WorkspaceJson(WorkspaceInfo workspace)
    {
        var kinds = new JsonArray(workspace.ProjectKinds.Select(kind => JsonValue.Create(kind)).ToArray());
        return new JsonObject
        {
            ["path"] = workspace.Root,
            ["name"] = workspace.Name,
            ["stateDirectory"] = workspace.SeekClawDir,
            ["projectKinds"] = kinds,
            ["mode"] = CurrentMode(workspace),
        }.ToJsonString();
    }

    private static string ProtocolInfoJson() => new JsonObject
    {
        ["version"] = ProtocolVersion,
        ["transport"] = "jsonl",
        ["capabilities"] = new JsonArray(
            "chat", "image-input", "concurrent-turns", "turn-recovery", "turn-execution-id", "reasoning-level", "agent.steer", "agent.steer-receipts", "agent.cancel", "agent.approval", "user-questions", "agent.mode", "workspace", "provider",
            "model", "mcp", "skill", "usage", "project", "session", "global-session", "memory", "doctor", "file-locks", "routing", "schedule", "factory-reset", "prompt-optimize", "config-status", "config-rebuild",
            "worktree", "command-session", "lazy-skills", "mcp-auth", "mcp-content", "subagent-lifecycle", "schedule-context", "schedule-run-events", "conversation-widgets", "desktop-browser", "session-goal", "mcp-tool-search", "ssh"),
        ["methods"] = new JsonArray(
            "ping", "protocol.info", "chat", "agent.runTurn", "agent.steer", "agent.cancel", "agent.approve", "agent.answer", "agent.turnStatus",
            "config.status", "config.rebuild",
            "browser.attach", "browser.reply",
            "workspace.get", "workspace.open", "agent.mode.get", "agent.mode.switch",
            "routing.get", "routing.set", "advanced.get", "advanced.set",
            "memory.list", "memory.delete", "memory.clear", "memory.deleteByWorkspace",
            "prompt.optimize",
            "schedule.list", "schedule.get", "schedule.create", "schedule.update", "schedule.toggle", "schedule.delete", "schedule.run", "artifact.read",
            "provider.list", "provider.upsert", "provider.use", "provider.remove", "provider.test", "provider.models.fetch", "provider.models.preview", "browser.scope",
            "model.list", "model.catalog", "model.switch", "model.test", "model.update", "model.defaults.import",
            "mcp.list", "mcp.upsert", "mcp.remove", "mcp.reload",
            "mcp.auth.login", "mcp.auth.status", "mcp.auth.logout",
            "worktree.list", "worktree.create", "worktree.archive", "worktree.restore",
            "command.list", "command.read", "command.write", "command.terminate", "command.close",
            "subagent.list", "subagent.status", "subagent.wait", "subagent.cancel",
            "subagent.concurrency.get", "subagent.concurrency.set", "session.history.detail",
            "skill.list", "skill.import", "skill.toggle", "usage.get", "usage.timeline", "doctor", "doctor.run",
            "project.list", "project.contextUsage", "project.upsert", "project.remove",
            "ssh.list", "ssh.upsert", "ssh.remove", "ssh.test", "ssh.config.hosts", "ssh.fs.list", "ssh.fs.mkdir",
            "session.list", "session.get", "session.compact", "session.update", "session.move", "session.archive", "session.delete",
            "session.resume", "session.new", "goal.get", "goal.pause",
            "lock.list", "factory.reset", "shutdown"),
    }.ToJsonString();

    private async Task<string> CompactSessionAsync(JsonObject parameters, ConnectionContext context, CancellationToken ct)
    {
        var (workspace, session) = _admin.LoadSession(parameters);
        var key = (Scope: session.Scope, Id: session.Header.Id);
        if (parameters["cancel"]?.GetValue<bool?>() == true)
        {
            if (!context.ActiveCompactions.TryGetValue(key, out var active))
                return CompactionJson(new("noop", "当前没有进行中的压缩。"));
            try { active.Cancel(); }
            catch (ObjectDisposedException) { return CompactionJson(new("noop", "压缩已结束。")); }
            return CompactionJson(new("cancelling", null));
        }
        using var backendLease = BackendGate.EnterNative(ct);
        if (session.Header.Archived)
            return CompactionJson(new("failed", "恢复已归档的会话后才能压缩。"));
        if (_trackedTurns.Keys.Any(turn => turn.Scope == key.Scope && turn.SessionId == key.Id)
            || context.ActiveTurns.Values.Any(turn => turn.Task?.IsCompleted != true && turn.Session.Scope == key.Scope && turn.Session.Header.Id == key.Id))
            return CompactionJson(new("busy", "会话正在运行，请在本轮结束后压缩。"));

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!context.ActiveCompactions.TryAdd(key, cancellation))
            return CompactionJson(new("busy", "此会话正在压缩。"));
        try
        {
            await using var isolated = _useIsolatedTurnRuntime
                ? SeekClawRuntime.CreateIsolated(workspace, _fileLocks, $"{session.Header.Id}/compact/{Guid.NewGuid():N}", services =>
                {
                    services.AddSingleton<ILlmHttpFactory>(_sharedHttp);
                    services.AddSingleton(_sharedBreaker);
                    _runtime.ShareTaskServices(services);
                }) : null;
            var result = await (isolated ?? _runtime).Agent.CompactSessionAsync(session, workspace, cancellation.Token).ConfigureAwait(false);
            return CompactionJson(result);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return CompactionJson(new("cancelled", "已取消上下文压缩。"));
        }
        finally { context.ActiveCompactions.TryRemove(key, out _); }
    }

    private static string CompactionJson(ContextCompactionResult result) => new JsonObject
    {
        ["status"] = result.Status,
        ["detail"] = result.Detail,
        ["inputTokens"] = result.InputTokens,
        ["safeInputBudget"] = result.SafeInputBudget,
        ["contextUsage"] = ContextUsageJson(result.ContextUsage),
    }.ToJsonString();

    private async Task RunAdminAsync(
        ConnectionOutput writer,
        long id,
        bool exclusive,
        Func<CancellationToken, Task<string>> action,
        CancellationToken ct)
    {
        if (exclusive) await _adminGate.WaitAsync(ct).ConfigureAwait(false);

        var eventName = "error";
        string data;
        try
        {
            data = await action(ct).ConfigureAwait(false);
            eventName = "result";
        }
        catch (DaemonRequestException ex) { data = ex.Message; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            data = $"Invalid request: {ex.Message}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            data = ex.Message;
        }
        finally
        {
            if (exclusive) _adminGate.Release();
        }

        ct.ThrowIfCancellationRequested();
        var response = CreateResponse(id, eventName, data);
        if (eventName == "result") await writer.SendReplyAsync(response, id, ct).ConfigureAwait(false);
        else await writer.SendAsync(response, ct).ConfigureAwait(false);
    }

    private static string? TryGetString(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject Params(JsonObject request) =>
        request["params"] as JsonObject ?? new JsonObject();

    private static Task WriteAsync(
        ConnectionOutput writer,
        long id,
        string eventName,
        string data,
        CancellationToken ct,
        string? sessionId = null,
        JsonObject? details = null) =>
        writer.SendAsync(CreateResponse(id, eventName, data, sessionId, details), ct);

    private static byte[] CreateBusyResponse(long id) => CreateResponse(id, "error", "Daemon is busy. Retry shortly.",
        details: new JsonObject { ["code"] = "busy", ["retryable"] = true });

    private static byte[] CreateResponse(long id, string eventName, string data,
        string? sessionId = null, JsonObject? details = null)
    {
        var payload = new JsonObject { ["id"] = id, ["event"] = eventName, ["data"] = data };
        if (!string.IsNullOrWhiteSpace(sessionId)) payload["sessionId"] = sessionId;
        if (details is not null) payload["details"] = details.DeepClone();
        return Encoding.UTF8.GetBytes(payload.ToJsonString() + "\n");
    }

    private static async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    private static bool SessionBelongsTo(AgentSession session, WorkspaceInfo workspace) =>
        workspace.IsGlobal
            ? string.IsNullOrWhiteSpace(session.Header.Workspace)
            : string.Equals(session.Header.Workspace, workspace.Root, StringComparison.OrdinalIgnoreCase);
}
