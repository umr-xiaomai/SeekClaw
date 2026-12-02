using System.Text.Json;
using System.Text.Json.Nodes;

namespace SeekClaw.Runtime.Acp;

/// <summary>Owns one ACP worker and one session binding. Create per active turn, or reuse serially for the same session.</summary>
public sealed class AcpClient : IAsyncDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ExitDrainWindow = TimeSpan.FromMilliseconds(500);
    private readonly IAcpTransport _transport;
    private readonly string _workspaceDirectory;
    private readonly Func<JsonElement, CancellationToken, Task>? _onUpdate;
    private readonly Func<JsonElement, CancellationToken, Task<string?>>? _requestPermission;
    private readonly TimeSpan _cancelTimeout;
    private readonly TimeSpan _teardownTimeout;
    private readonly Lock _state = new();
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _reader;
    private PendingRequest? _pending;
    private PromptTurn? _turn;
    private Task? _shutdown;
    private int _nextId;
    private bool _initialized;
    internal bool CanLoad { get; private set; }
    internal bool CanResume { get; private set; }
    private bool _canClose;
    private string? _sessionId;
    private string? _loadingSessionId;

    /// <param name="executable">Absolute path returned by <see cref="AcpExecutable.Resolve"/>.</param>
    /// <param name="workspaceDirectory">Absolute path used both for the process cwd and session setup.</param>
    /// <param name="onUpdate">Ordered raw session/update parameters, including load replay. Return promptly and do not call back into this client.</param>
    /// <param name="requestPermission">Raw request parameters. Return an offered option ID or null to cancel. Observe the cancellation token.</param>
    public static AcpClient Start(string executable, string workspaceDirectory,
        Func<JsonElement, CancellationToken, Task>? onUpdate = null,
        Func<JsonElement, CancellationToken, Task<string?>>? requestPermission = null)
    {
        var process = AcpExecutable.StartProcess(executable, workspaceDirectory, out var job, "acp", "--sandbox");
        return new AcpClient(new AcpStdioTransport(process, job), workspaceDirectory, onUpdate, requestPermission);
    }

    internal AcpClient(IAcpTransport transport, string workspaceDirectory,
        Func<JsonElement, CancellationToken, Task>? onUpdate = null,
        Func<JsonElement, CancellationToken, Task<string?>>? requestPermission = null,
        TimeSpan? cancelTimeout = null, TimeSpan? teardownTimeout = null)
    {
        _transport = transport;
        _workspaceDirectory = Path.GetFullPath(workspaceDirectory);
        _onUpdate = onUpdate;
        _requestPermission = requestPermission;
        _cancelTimeout = cancelTimeout ?? TimeSpan.FromSeconds(4);
        _teardownTimeout = teardownTimeout ?? TimeSpan.FromSeconds(6);
        _reader = Task.Run(ReadLoopAsync);
        if (transport.ProcessExited is { } processExited) _ = WatchProcessExitAsync(processExited);
    }

    public Task<JsonElement> InitializeAsync(CancellationToken ct = default) => RunAsync(async () =>
    {
        if (_initialized) throw new InvalidOperationException("ACP is already initialized.");
        var result = await CallAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "seekclaw", ["version"] = "1.0.0" }
        }, ct).ConfigureAwait(false);
        if (!Get(result, "protocolVersion").EqualsNumber(1))
            throw new AcpException(AcpError.Protocol, "Antigravity CLI did not negotiate ACP v1.");
        var capabilities = Get(result, "agentCapabilities");
        CanLoad = Get(capabilities, "loadSession").ValueKind == JsonValueKind.True;
        CanResume = Get(Get(capabilities, "sessionCapabilities"), "resume").ValueKind == JsonValueKind.Object;
        _canClose = Get(Get(capabilities, "sessionCapabilities"), "close").ValueKind == JsonValueKind.Object;
        _initialized = true;
        return AcpMetadata.Initialize(result);
    }, ct);

    /// <summary>Creates a session and selects plan when offered, otherwise default when offered.</summary>
    public Task<JsonElement> NewSessionAsync(CancellationToken ct = default, bool selectInitialMode = true) => RunAsync(async () =>
    {
        EnsureUnbound();
        var result = await CallAsync("session/new", SetupParams(), ct).ConfigureAwait(false);
        var id = String(result, "sessionId");
        if (string.IsNullOrEmpty(id)) throw new AcpException(AcpError.Protocol, "Antigravity CLI did not return a session ID.");
        lock (_state) _sessionId = id;
        var metadata = AcpMetadata.Session(result, id);
        return selectInitialMode ? await SelectInitialModeAsync(id, metadata, ct).ConfigureAwait(false) : metadata;
    }, ct);

    /// <summary>Loads a session and delivers its replay through the update callback before returning.</summary>
    public Task<JsonElement> LoadSessionAsync(string sessionId, CancellationToken ct = default) =>
        RestoreSessionAsync(sessionId, replay: true, ct);

    internal Task<JsonElement> ResumeSessionAsync(string sessionId, CancellationToken ct = default) =>
        RestoreSessionAsync(sessionId, replay: false, ct);

    private Task<JsonElement> RestoreSessionAsync(string sessionId, bool replay, CancellationToken ct) => RunAsync(async () =>
    {
        EnsureUnbound();
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (replay ? !CanLoad : !CanResume)
            throw new AcpException(AcpError.Protocol, "Antigravity CLI does not advertise the required ACP session restore operation.");
        lock (_state) _loadingSessionId = replay ? sessionId : null;
        try
        {
            var parameters = SetupParams();
            parameters["sessionId"] = sessionId;
            var result = await CallAsync(replay ? "session/load" : "session/resume", parameters, ct).ConfigureAwait(false);
            if (result.ValueKind != JsonValueKind.Object ||
                (Get(result, "sessionId").ValueKind != JsonValueKind.Undefined && String(result, "sessionId") != sessionId))
                throw new AcpException(AcpError.Protocol, "Antigravity did not confirm the requested ACP session.");
            lock (_state) _sessionId = sessionId;
            return AcpMetadata.Session(result, sessionId);
        }
        finally { lock (_state) _loadingSessionId = null; }
    }, ct);

    internal async Task CloseDiscoveredSessionAsync(string sessionId, CancellationToken ct)
    {
        if (!_canClose) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await RunAsync(async () =>
            {
                EnsureSession(sessionId);
                var result = await CallAsync("session/close", new JsonObject { ["sessionId"] = sessionId }, timeout.Token).ConfigureAwait(false);
                lock (_state) _sessionId = null;
                return result;
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AcpException or OperationCanceledException)
        {
            // The caller disposes the worker even if its optional close operation fails.
        }
    }

    internal Task<JsonElement> SetModelAsync(string sessionId, string modelId, CancellationToken ct) => RunAsync(async () =>
    {
        EnsureSession(sessionId);
        var result = await CallAsync("session/set_model", new JsonObject { ["sessionId"] = sessionId, ["modelId"] = modelId }, ct).ConfigureAwait(false);
        return AcpMetadata.Session(result, sessionId);
    }, ct);

    public Task<JsonElement> SetModeAsync(string sessionId, string modeId, CancellationToken ct = default) => RunAsync(async () =>
    {
        EnsureSession(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(modeId);
        await CallAsync("session/set_mode", new JsonObject { ["sessionId"] = sessionId, ["modeId"] = modeId }, ct)
            .ConfigureAwait(false);
        return AcpMetadata.Empty;
    }, ct);

    public Task<JsonElement> SetConfigOptionAsync(string sessionId, string configId, string value, CancellationToken ct = default) =>
        SetConfigOptionCoreAsync(sessionId, configId, JsonValue.Create(value), ct);

    public Task<JsonElement> SetConfigOptionAsync(string sessionId, string configId, bool value, CancellationToken ct = default) =>
        SetConfigOptionCoreAsync(sessionId, configId, JsonValue.Create(value), ct);

    private Task<JsonElement> SetConfigOptionCoreAsync(string sessionId, string configId, JsonNode? value, CancellationToken ct) => RunAsync(async () =>
    {
        EnsureSession(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(configId);
        return AcpMetadata.Session(await CallAsync("session/set_config_option", new JsonObject
        {
            ["sessionId"] = sessionId, ["configId"] = configId, ["value"] = value
        }, ct).ConfigureAwait(false), sessionId);
    }, ct);

    public Task<JsonElement> PromptAsync(string sessionId, JsonElement contentBlocks, CancellationToken ct = default)
    {
        if (contentBlocks.ValueKind != JsonValueKind.Array || contentBlocks.GetArrayLength() == 0)
            throw new ArgumentException("An ACP prompt requires a nonempty array of content blocks.", nameof(contentBlocks));
        var content = JsonNode.Parse(contentBlocks.GetRawText());
        return RunAsync(async () =>
        {
            EnsureSession(sessionId);
            ct.ThrowIfCancellationRequested();
            var turn = new PromptTurn(sessionId);
            var parameters = new JsonObject { ["sessionId"] = sessionId, ["prompt"] = content };
            lock (_state) _turn = turn;
            try
            {
                _ = turn.CompleteAsync(CallAsync("session/prompt", parameters, CancellationToken.None, turn.Sent));
                try { return AcpMetadata.Prompt(await turn.Response.Task.WaitAsync(ct).ConfigureAwait(false)); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    await CancelTurnAsync(turn).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    Task? stopping;
                    lock (_state)
                    {
                        if (ReferenceEquals(_turn, turn)) _turn = null;
                        stopping = turn.Stopping;
                    }
                    if (stopping is not null) await stopping.ConfigureAwait(false);
                }
            }
            finally { turn.EndApprovals(); }
        }, ct);
    }

    /// <summary>After targeting a turn, waits for its prompt response or confirmed process exit.</summary>
    public Task CancelAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_state) return _turn is { } turn ? CancelTurnAsync(turn) : _shutdown ?? Task.CompletedTask;
    }

    private Task CancelTurnAsync(PromptTurn turn)
    {
        lock (_state) return turn.Stopping ??= Task.Run(() => StopTurnAsync(turn));
    }

    private async Task StopTurnAsync(PromptTurn turn)
    {
        using var timeout = new CancellationTokenSource(_cancelTimeout);
        try
        {
            if (turn.Response.Task.IsCompleted) return;
            turn.EndApprovals();
            await turn.Sent.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (!turn.Response.Task.IsCompleted)
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["method"] = "session/cancel",
                    ["params"] = new JsonObject { ["sessionId"] = turn.SessionId }
                }, timeout.Token).ConfigureAwait(false);
            await turn.Response.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AcpException or OperationCanceledException or InvalidOperationException or IOException)
        {
            Task? shutdown;
            lock (_state) shutdown = _shutdown;
            if (!turn.Response.Task.IsCompleted)
                shutdown = ShutDownAsync(new AcpException(AcpError.Unavailable, "Antigravity did not complete cancellation and its worker was stopped."));
            if (shutdown is not null) await shutdown.ConfigureAwait(false);
        }
    }

    private JsonObject SetupParams() => new() { ["cwd"] = _workspaceDirectory, ["mcpServers"] = new JsonArray() };

    private async Task<JsonElement> SelectInitialModeAsync(string sessionId, JsonElement metadata, CancellationToken ct)
    {
        var modes = Get(metadata, "modes");
        var available = Get(modes, "availableModes");
        var option = AcpMetadata.ModeOption(metadata);
        bool Offers(string id) => Values(available).Any(mode => String(mode, "id") == id) || AcpMetadata.OffersMode(option, id);
        var desired = Offers("plan") ? "plan" : Offers("default") ? "default" : null;
        if (desired is null || (String(option, "currentValue") ?? String(modes, "currentModeId")) == desired) return metadata;
        if (String(option, "id") is { } configId && AcpMetadata.OffersMode(option, desired))
        {
            var result = await CallAsync("session/set_config_option", new JsonObject
            {
                ["sessionId"] = sessionId, ["configId"] = configId, ["value"] = desired
            }, ct).ConfigureAwait(false);
            return AcpMetadata.WithMode(metadata, desired, Get(result, "configOptions"));
        }
        await CallAsync("session/set_mode", new JsonObject { ["sessionId"] = sessionId, ["modeId"] = desired }, ct).ConfigureAwait(false);
        return AcpMetadata.WithMode(metadata, desired);
    }

    private void EnsureUnbound()
    {
        if (!_initialized || _sessionId is not null) throw new InvalidOperationException("ACP requires an initialized client without a session.");
    }

    private void EnsureSession(string sessionId)
    {
        if (_sessionId is null || !string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
            throw new InvalidOperationException("The ACP session is not bound to this client.");
    }

    private async Task<JsonElement> RunAsync(Func<Task<JsonElement>> action, CancellationToken ct)
    {
        await _operations.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Task? shutdown;
            lock (_state) shutdown = _shutdown;
            if (shutdown is not null)
            {
                await shutdown.ConfigureAwait(false);
                throw new AcpException(AcpError.Unavailable, "The Antigravity worker is closed.");
            }
            return await action().ConfigureAwait(false);
        }
        finally { _operations.Release(); }
    }

    private async Task<JsonElement> CallAsync(string method, JsonObject parameters, CancellationToken ct, TaskCompletionSource? sent = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (sent is null) timeout.CancelAfter(RequestTimeout);
        var request = new PendingRequest(Interlocked.Increment(ref _nextId), method);
        lock (_state)
        {
            if (_shutdown is not null) throw new AcpException(AcpError.Unavailable, "The Antigravity worker is closed.");
            _pending = request;
        }
        try
        {
            if (!request.Reply.Task.IsCompleted)
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = request.Id, ["method"] = method, ["params"] = parameters
                }, timeout.Token).ConfigureAwait(false);
            sent?.TrySetResult();
            return await request.Reply.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (AcpException ex) when (ex.RpcCode is null)
        {
            await ShutDownAsync(ex).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        {
            var failure = new AcpException(AcpError.Unavailable, "The Antigravity worker disconnected or did not respond.");
            await ShutDownAsync(failure).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw failure;
        }
        finally
        {
            sent?.TrySetResult();
            lock (_state) if (ReferenceEquals(_pending, request)) _pending = null;
            // A transport failure can abandon this await before shutdown publishes its error.
            if (request.Reply.Task.IsFaulted) _ = request.Reply.Task.Exception;
        }
    }

    private async Task SendAsync(JsonObject message, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        timeout.CancelAfter(WriteTimeout);
        var write = _transport.SendAsync(message, timeout.Token);
        try { await write.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            _ = ObserveBackgroundAsync(write);
            throw;
        }
    }

    private async Task WatchProcessExitAsync(Task processExited)
    {
        try
        {
            await processExited.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            // Deliver the last buffered updates on ordinary EOF. An inherited pipe or
            // a stalled callback cannot keep the session open beyond this window.
            await _reader.WaitAsync(ExitDrainWindow, _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            await ObserveBackgroundAsync(ShutDownAsync(new AcpException(AcpError.Unavailable,
                "The Antigravity worker disconnected."))).ConfigureAwait(false);
        }
    }

    private async Task ReadLoopAsync()
    {
        var failure = new AcpException(AcpError.Unavailable, "The Antigravity worker disconnected.");
        try
        {
            while (await _transport.ReadAsync(_lifetime.Token).ConfigureAwait(false) is { } line)
            {
                _lifetime.Token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var document = JsonDocument.Parse(line);
                var message = document.RootElement;
                if (String(message, "jsonrpc") != "2.0") throw new JsonException();
                await DispatchAsync(message).ConfigureAwait(false);
            }
        }
        catch (JsonException) { failure = new AcpException(AcpError.Protocol, "Antigravity CLI sent an invalid ACP message."); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { failure = new AcpException(AcpError.Unavailable, "The Antigravity worker could not deliver an ACP message."); }
        finally { _ = ObserveBackgroundAsync(ShutDownAsync(failure)); }
    }

    private async Task DispatchAsync(JsonElement message)
    {
        var id = Get(message, "id");
        var method = String(message, "method");
        var parameters = Get(message, "params");
        if (method is null)
        {
            PendingRequest? request;
            lock (_state) request = _pending;
            if (request is null || !id.EqualsNumber(request.Id)) return;
            var error = Get(message, "error");
            var result = Get(message, "result");
            if (error.ValueKind == JsonValueKind.Object) request.Reply.TrySetException(MapError(error, request.Method));
            else if (result.ValueKind != JsonValueKind.Undefined) request.Reply.TrySetResult(result.Clone());
            else throw new JsonException();
            return;
        }

        if (method == "session/update" && id.ValueKind == JsonValueKind.Undefined)
        {
            var sessionId = String(parameters, "sessionId");
            bool matches;
            lock (_state) matches = sessionId is not null && (sessionId == _sessionId || sessionId == _loadingSessionId);
            if (matches && _onUpdate is not null)
            {
                var update = _onUpdate(parameters.Clone(), _lifetime.Token);
                try { await update.WaitAsync(_lifetime.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                {
                    _ = ObserveBackgroundAsync(update);
                    throw;
                }
            }
        }
        else if (id.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            if (method == "session/request_permission")
            {
                PromptTurn? turn;
                lock (_state) turn = _turn;
                if (turn is not null && turn.SessionId == String(parameters, "sessionId") && turn.TryEnterApproval())
                    _ = AnswerPermissionAsync(id.Clone(), parameters.Clone(), turn);
                else
                    await SendPermissionAsync(id, null).ConfigureAwait(false);
            }
            else
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()),
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "ACP client method unavailable" }
                }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task AnswerPermissionAsync(JsonElement id, JsonElement parameters, PromptTurn turn)
    {
        try
        {
            var approvalToken = turn.ApprovalToken;
            string? optionId = null;
            if (_requestPermission is not null && !approvalToken.IsCancellationRequested)
            {
                try
                {
                    optionId = await _requestPermission(parameters, approvalToken).WaitAsync(approvalToken).ConfigureAwait(false);
                }
                catch (Exception) { /* A closed or failed approval UI must never grant permission. */ }
            }
            if (approvalToken.IsCancellationRequested || string.IsNullOrWhiteSpace(optionId)
                || !Values(Get(parameters, "options")).Any(o => String(o, "optionId") == optionId))
                optionId = null;
            await SendPermissionAsync(id, optionId).ConfigureAwait(false);
        }
        catch (Exception)
        {
            _ = ObserveBackgroundAsync(ShutDownAsync(new AcpException(AcpError.Unavailable,
                "The Antigravity worker could not receive its permission response.")));
        }
        finally { turn.ExitApproval(); }
    }

    private Task SendPermissionAsync(JsonElement id, string? optionId)
    {
        var outcome = new JsonObject { ["outcome"] = optionId is null ? "cancelled" : "selected" };
        if (optionId is not null) outcome["optionId"] = optionId;
        return SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()),
            ["result"] = new JsonObject { ["outcome"] = outcome }
        }, CancellationToken.None);
    }

    private static AcpException MapError(JsonElement error, string method)
    {
        var codeElement = Get(error, "code");
        if (codeElement.ValueKind != JsonValueKind.Number || !codeElement.TryGetInt32(out var code)) throw new JsonException();
        return code switch
        {
            -32000 => new(AcpError.AuthenticationRequired, "Sign in using the official Antigravity CLI, then retry in SeekClaw.", code),
            -32002 when method is "session/load" or "session/resume" => new(AcpError.SessionNotFound, "Antigravity could not find the saved ACP session.", code),
            -32601 => new(AcpError.Protocol, "This Antigravity CLI version does not support the requested ACP operation.", code),
            _ => new(AcpError.RequestFailed, $"Antigravity could not complete {method} (ACP error {code}).", code)
        };
    }

    private Task ShutDownAsync(AcpException failure)
    {
        lock (_state) return _shutdown ??= Task.Run(async () =>
        {
            _ = ObserveBackgroundAsync(_lifetime.CancelAsync());
            PromptTurn? turn;
            lock (_state) turn = _turn;
            turn?.EndApprovals();
            Exception terminal = failure;
            var teardown = Task.Run(async () => await _transport.DisposeAsync().ConfigureAwait(false));
            try { await teardown.WaitAsync(_teardownTimeout).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                _ = ObserveBackgroundAsync(teardown);
                terminal = new AcpException(AcpError.Unavailable, "Antigravity worker teardown timed out. Check the process before switching backends.");
            }
            catch (Exception ex)
            {
                terminal = ex as AcpException ?? new AcpException(AcpError.Unavailable, "Antigravity worker teardown could not be confirmed.");
            }
            finally
            {
                lock (_state) _pending?.Reply.TrySetException(terminal);
            }
            if (!ReferenceEquals(terminal, failure)) throw terminal;
        });
    }

    public ValueTask DisposeAsync() => new(ShutDownAsync(new AcpException(AcpError.Unavailable, "The Antigravity worker is closed.")));

    internal static JsonElement Get(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    internal static string? String(JsonElement element, string key) =>
        Get(element, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static IEnumerable<JsonElement> Values(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];

    // Detached operations may fault after the turn has already reported its terminal status.
    private static async Task ObserveBackgroundAsync(Task operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch (Exception) { }
    }

    private sealed record PendingRequest(int Id, string Method)
    {
        internal TaskCompletionSource<JsonElement> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PromptTurn(string sessionId)
    {
        private readonly CancellationTokenSource _approvals = new();
        private int _pendingApprovals;
        internal string SessionId { get; } = sessionId;
        internal CancellationToken ApprovalToken => _approvals.Token;
        internal TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<JsonElement> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Stopping { get; set; }

        internal async Task CompleteAsync(Task<JsonElement> response)
        {
            try { Response.TrySetResult(await response.ConfigureAwait(false)); }
            catch (Exception ex) { Response.TrySetException(ex); }
        }

        internal bool TryEnterApproval()
        {
            if (Interlocked.Increment(ref _pendingApprovals) <= 16) return true;
            ExitApproval();
            return false;
        }

        internal void ExitApproval() => Interlocked.Decrement(ref _pendingApprovals);
        internal void EndApprovals() => _ = ObserveBackgroundAsync(_approvals.CancelAsync());
    }
}

internal static class AcpJsonExtensions
{
    internal static bool EqualsNumber(this JsonElement value, int expected) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number == expected;
}
