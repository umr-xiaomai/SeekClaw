using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.SubAgents;

/// <summary>Durable task identity and independently controlled in-process execution.</summary>
public sealed class SubAgentTaskManager(ExecutionRecordStore records, IEventBus? events = null,
    ExecutionBackendGate? backendGate = null) : IAsyncDisposable
{
    internal const int DefaultConcurrentRunsPerParent = 3;
    internal const int MaxConcurrentRunsPerParent = 100;

    private readonly ConcurrentDictionary<string, RunningTask> _running = new(StringComparer.Ordinal);
    private readonly SessionTurnCoordinator _operations = new(records.LockDirectory);
    private readonly ExecutionBackendGate _backendGate = backendGate ?? new(Path.GetDirectoryName(records.LockDirectory)!);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _state = new();
    private readonly Dictionary<string, int> _parentRuns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _startingRuns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _sessionLimits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SubAgentTurnBudget> _turnBudgets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _approvalTransitions = new(StringComparer.Ordinal);
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private bool _disposed;

    internal SubAgentConcurrencySnapshot GetConcurrency(string parent)
    {
        lock (_state) return Concurrency(parent);
    }

    internal SubAgentConcurrencySnapshot SetConcurrency(string parent, int? limit)
    {
        if (limit is < 1 or > MaxConcurrentRunsPerParent)
            throw new ArgumentOutOfRangeException(nameof(limit));
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (limit is { } cap) _sessionLimits[parent] = cap;
            else _sessionLimits.Remove(parent);
            PublishConcurrencyChanged(parent);
            return Concurrency(parent);
        }
    }

    internal int GetParentLimit(string parent)
    {
        lock (_state) return _sessionLimits.GetValueOrDefault(parent, DefaultConcurrentRunsPerParent);
    }

    /// <summary>Checks active child permissions and holds off child admissions until the setting is saved.</summary>
    public IDisposable BeginApprovalModeChange(string parent, AgentMode target)
    {
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_approvalTransitions.Add(parent))
                throw new InvalidOperationException("Another approval-mode change is in progress for this conversation.");
            try
            {
                if (_startingRuns.GetValueOrDefault(parent) > 0)
                    throw new InvalidOperationException("Wait for sub-agent startup to finish before changing this conversation's approval mode.");
                foreach (var record in records.List("subagent", parent))
                {
                    if (record["status"]?.GetValue<string>() != "running" || !ProcessIdentity.IsAlive(record)) continue;
                    if (!CanRunInMode(record, target))
                        throw new InvalidOperationException("A sub-agent has broader permissions. Stop it before lowering this conversation's approval mode.");
                }
            }
            catch
            {
                _approvalTransitions.Remove(parent);
                throw;
            }
        }
        return new ApprovalTransition(this, parent);
    }

    internal static AgentMode Restrict(AgentMode ceiling, AgentMode requested) =>
        ceiling.IsReadOnly() ? ceiling : requested.IsReadOnly() ? requested
            : ceiling == AgentMode.Manual || requested == AgentMode.Manual ? AgentMode.Manual
            : ceiling == AgentMode.Guardrail || requested == AgentMode.Guardrail ? AgentMode.Guardrail
            : ceiling == AgentMode.Edit || requested == AgentMode.Edit ? AgentMode.Edit
            : ceiling == AgentMode.Auto || requested == AgentMode.Auto ? AgentMode.Auto : requested;

    private static bool CanRunInMode(JsonObject record, AgentMode target)
    {
        var stored = (record["runMode"] ?? record["mode"])?.GetValue<string>();
        var active = AgentModeExtensions.TryParse(stored, out var parsed) ? parsed : AgentMode.Full;
        if (target.RequiresProcessIsolation() && !active.RequiresProcessIsolation()) return false;
        if (active == AgentMode.Auto && target == AgentMode.Edit) return true;
        return Restrict(active, target) == active;
    }

    private sealed class ApprovalTransition(SubAgentTaskManager owner, string parent) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._state) owner._approvalTransitions.Remove(parent);
        }
    }

    private SubAgentConcurrencySnapshot Concurrency(string parent)
    {
        var starting = _startingRuns.GetValueOrDefault(parent);
        var budget = _turnBudgets.GetValueOrDefault(parent);
        return new(_sessionLimits.TryGetValue(parent, out var cap) ? cap : null,
            _parentRuns.GetValueOrDefault(parent) - starting, starting, budget?.Started, budget?.Waiting ?? 0);
    }

    internal void ForgetTurnBudget(string parent, SubAgentTurnBudget budget)
    {
        lock (_state)
        {
            if (!ReferenceEquals(_turnBudgets.GetValueOrDefault(parent), budget)) return;
            _turnBudgets.Remove(parent);
            PublishConcurrencyChanged(parent);
        }
    }

    private void PublishConcurrencyChanged(string parent) => events?.Publish(new SubAgentConcurrencyChangedEvent(parent));

    public JsonObject Get(string parent, string id)
    {
        var record = records.Get("subagent", id);
        if (record is null || record["parent"]?.GetValue<string>() != parent)
            throw new KeyNotFoundException("Sub-agent task not found in this conversation.");
        if (record["status"]?.GetValue<string>() == "running" && !ProcessIdentity.IsAlive(record))
        {
            record["status"] = "interrupted";
            records.Put("subagent", id, parent, record);
        }
        return record;
    }

    public JsonArray List(string parent) => new(records.List("subagent", parent)
        .Select(r => (JsonNode)Get(parent, r["id"]!.GetValue<string>())).ToArray());

    internal void PublishDetached(string parent, SubAgentActivityEvent activity) =>
        events?.Publish(new DetachedSubAgentEvent(parent, activity));

    private static readonly string[] ActivityFields =
        ["role", "name", "task", "model", "batchId", "sourceToolId", "runId", "status", "startedAt", "updatedAt"];

    internal JsonArray ListActivity(string parent) => new(List(parent).Cast<JsonObject>()
        .SelectMany(record => record["runs"] is JsonArray runs
            ? runs.OfType<JsonObject>().Select(run => (JsonObject)run.DeepClone()).Append(Activity(record)) : [Activity(record)])
        .Cast<JsonNode>().ToArray());

    private static JsonObject Activity(JsonObject record)
    {
        var activity = new JsonObject
        {
            ["id"] = record["id"]?.DeepClone(),
            ["subAgentId"] = record["id"]?.DeepClone(),
            ["childSessionId"] = record["sessionId"]?.DeepClone(),
        };
        foreach (var field in ActivityFields)
            if (record[field] is { } value) activity[field] = value.DeepClone();
        return activity;
    }

    public Task<JsonObject> StartAsync(string parent, JsonObject record,
        Func<CancellationToken, Task<AgentTurnResult>> run, CancellationToken ct) =>
        StartAsync(parent, record, (_, token) => run(token), ct);

    public Task<JsonObject> StartAsync(string parent, JsonObject record,
        Func<AgentSteeringQueue, CancellationToken, Task<AgentTurnResult>> run, CancellationToken ct) =>
        StartAsync(parent, _ => Task.FromResult(new StartPlan(record, run)), ct);

    internal sealed record StartPlan(JsonObject Record, Func<AgentSteeringQueue, CancellationToken, Task<AgentTurnResult>> Run);

    internal async Task<JsonObject> StartAsync(string parent,
        Func<CancellationToken, Task<StartPlan>> prepare, CancellationToken ct, SubAgentTurnBudget? turnBudget = null)
    {
        var shutdown = Reserve(parent, ct, turnBudget);
        ExecutionBackendLease? backendLease = null;
        var started = false;
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown);
            // Detached runs may outlive the parent turn. Backend admission is nonblocking
            // so the parent can unwind when a transition is already waiting for its lease.
            backendLease = _backendGate.EnterNative(startup.Token);
            var plan = await prepare(startup.Token).ConfigureAwait(false);
            var id = plan.Record["id"]!.GetValue<string>();
            using var operation = await _operations.AcquireAsync(id, startup.Token).ConfigureAwait(false);
            var snapshot = StartAdmitted(parent, plan, id, backendLease, startup.Token, turnBudget);
            started = true; // The detached run now owns the slot and backend lease.
            return snapshot;
        }
        finally
        {
            if (!started)
            {
                try { backendLease?.Dispose(); }
                finally
                {
                    lock (_state)
                    {
                        turnBudget?.ReleaseReservation();
                        Decrement(_startingRuns, parent);
                        Release(parent);
                    }
                }
            }
        }
    }

    private CancellationToken Reserve(string parent, CancellationToken ct, SubAgentTurnBudget? turnBudget)
    {
        lock (_state)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_approvalTransitions.Contains(parent))
                throw new InvalidOperationException("Wait for the conversation's approval-mode change to finish before starting a sub-agent.");
            var parentLimit = _sessionLimits.GetValueOrDefault(parent, DefaultConcurrentRunsPerParent);
            var parentRuns = _parentRuns.GetValueOrDefault(parent);
            if (parentRuns >= parentLimit)
                throw new SubAgentBusyException($"This parent session is busy ({parentLimit} concurrent sub-agent runs). Wait for one to finish and retry.");

            if (turnBudget is not null)
            {
                turnBudget.Reserve(this, parent, parentLimit);
                _turnBudgets[parent] = turnBudget;
            }
            _parentRuns[parent] = parentRuns + 1;
            _startingRuns[parent] = _startingRuns.GetValueOrDefault(parent) + 1;
            PublishConcurrencyChanged(parent);
            return _lifetime.Token;
        }
    }

    // Called under _state, either by failed startup or by the run after handoff.
    private void Release(string parent)
    {
        Decrement(_parentRuns, parent);
        PublishConcurrencyChanged(parent);
    }

    private static void Decrement(Dictionary<string, int> runs, string key)
    {
        var remaining = runs[key] - 1;
        if (remaining == 0) runs.Remove(key);
        else runs[key] = remaining;
    }

    private JsonObject StartAdmitted(string parent, StartPlan plan, string id,
        ExecutionBackendLease backendLease, CancellationToken ct, SubAgentTurnBudget? turnBudget)
    {
        lock (_state)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            var existing = records.Get("subagent", id);
            if (existing is not null && existing["parent"]?.GetValue<string>() != parent)
                throw new InvalidOperationException("Sub-agent task belongs to another conversation.");
            if (_running.TryGetValue(id, out var active) && !active.Task.IsCompleted)
                throw new InvalidOperationException("Sub-agent is already running; wait or cancel it before sending another instruction.");
            if (_running.TryRemove(id, out var previous)) previous.Cancellation.Dispose();
            if (existing is not null && existing["status"]?.GetValue<string>() == "running"
                && ProcessIdentity.IsAlive(existing) && existing["instance"]?.GetValue<string>() != _instance)
                throw new InvalidOperationException("Sub-agent is still running in another runtime.");
            var record = (JsonObject)plan.Record.DeepClone();
            if (existing is not null)
            {
                var runs = existing["runs"]?.DeepClone().AsArray() ?? new JsonArray();
                runs.Add((JsonNode)Activity(existing));
                record["runs"] = runs;
            }
            record["startedAt"] = DateTimeOffset.UtcNow.ToString("O");
            record["parent"] = parent; record["status"] = "running";
            record["instance"] = _instance; record["processId"] = Environment.ProcessId;
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
                record["processStartedAt"] = process.StartTime.ToUniversalTime().ToString("O");
            record["updatedAt"] = DateTimeOffset.UtcNow.ToString("O"); record.Remove("error"); record.Remove("output");
            var snapshot = (JsonObject)record.DeepClone();
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            RunningTask running;
            try
            {
                running = new RunningTask(cancellation);
                ct.ThrowIfCancellationRequested();
                records.Put("subagent", id, parent, record);
            }
            catch
            {
                cancellation.Dispose();
                throw;
            }
            _running[id] = running;
            Decrement(_startingRuns, parent);
            turnBudget?.CommitStart();
            PublishConcurrencyChanged(parent);
            // Schedule after registration so status/cancel always observe a complete handle.
            running.Task = Task.Run(async () =>
            {
                using var admittedRun = backendLease;
                try
                {
                    var result = await plan.Run(running.Steering, cancellation.Token).ConfigureAwait(false);
                    record["status"] = result.Cancelled ? "cancelled" : result.Error is null ? "completed" : "failed";
                    record["output"] = result.Text; record["error"] = result.Error;
                    if (result.InvokedModelRef is { } invokedModelRef) record["model"] = invokedModelRef;
                    if (result.Maintenance is { } maintenance) await maintenance.ConfigureAwait(false);
                }
                catch (OperationCanceledException) { record["status"] = "cancelled"; record.Remove("output"); }
                catch (Exception ex) { record["status"] = "failed"; record["error"] = ex.Message; }
                finally
                {
                    // Any new admission after observing terminal status sees the slot
                    // released and can start another run of the same task.
                    lock (_state)
                    {
                        try
                        {
                            running.Steering.Complete();
                            record["updatedAt"] = DateTimeOffset.UtcNow.ToString("O");
                            records.Put("subagent", id, parent, record);
                        }
                        finally
                        {
                            Release(parent);
                            if (_running.TryRemove(KeyValuePair.Create(id, running)))
                                cancellation.Dispose();
                        }
                    }
                    events?.Publish(new SubAgentTaskChangedEvent(parent, id, record["status"]!.GetValue<string>())
                    {
                        RunId = record["runId"]?.GetValue<string>(),
                        BatchId = record["batchId"]?.GetValue<string>(),
                        SourceToolId = record["sourceToolId"]?.GetValue<string>(),
                        ChildSessionId = record["sessionId"]?.GetValue<string>(),
                        ModelRef = record["model"]?.GetValue<string>(),
                    });
                }
            }, CancellationToken.None);
            return snapshot;
        }
    }

    /// <summary>
    /// Enqueues guidance without touching a live session or interrupting an active
    /// model/tool request. If completion already closed the queue, wait for the old
    /// turn to release its session before the caller starts a follow-up turn.
    /// </summary>
    public Task<JsonObject?> TrySteerAsync(string parent, string id, string instruction, CancellationToken ct) =>
        TrySteerAsync(parent, id, instruction, null, ct);

    internal async Task<JsonObject?> TrySteerAsync(string parent, string id, string instruction, AgentMode? mode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);
        if (instruction.Length > 32_000) throw new ArgumentException("Sub-agent guidance is limited to 32000 characters.");
        using var lease = await _operations.AcquireAsync(id, ct).ConfigureAwait(false);
        Task? finishing = null;
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            var record = Get(parent, id);
            if (_approvalTransitions.Contains(parent))
                throw new InvalidOperationException("Wait for the conversation's approval-mode change to finish before sending guidance.");
            if (mode is { } targetMode && record["status"]?.GetValue<string>() == "running"
                && ProcessIdentity.IsAlive(record) && !CanRunInMode(record, targetMode))
                throw new InvalidOperationException("This running sub-agent has broader permissions. Stop it before sending guidance in the current approval mode.");
            if (_running.TryGetValue(id, out var active) && !active.Task.IsCompleted)
            {
                if (active.Cancellation.IsCancellationRequested)
                    throw new InvalidOperationException("Sub-agent is stopping; wait before sending another instruction.");
                var enqueue = active.Steering.Enqueue(ChatMessage.User(instruction));
                if (enqueue == AgentSteeringEnqueueResult.Accepted)
                {
                    record["instructionQueued"] = true;
                    return record;
                }
                if (enqueue == AgentSteeringEnqueueResult.Full)
                    throw new InvalidOperationException("Sub-agent guidance queue is full; wait for the next model/tool boundary before sending more.");
                finishing = active.Task;
            }
            else if (record["status"]?.GetValue<string>() == "running" && ProcessIdentity.IsAlive(record))
                throw new InvalidOperationException("Sub-agent is owned by another running runtime.");
        }
        if (finishing is not null) await finishing.WaitAsync(ct).ConfigureAwait(false);
        return null;
    }

    // Bind the parent to this specific run. A follow-up can reuse the task ID after it exits.
    internal (Task Completion, Action? Stop) ObserveRun(string parent, string id, string runId)
    {
        lock (_state)
        {
            if (!_running.TryGetValue(id, out var run) || Get(parent, id)["runId"]?.GetValue<string>() != runId)
                return (Task.CompletedTask, null);
            return (run.Task, () =>
            {
                lock (_state)
                    if (_running.TryGetValue(id, out var current) && ReferenceEquals(current, run))
                        run.Cancellation.Cancel();
            });
        }
    }

    internal async Task WaitForCurrentRunAsync(string parent, string id, CancellationToken ct)
    {
        var record = Get(parent, id);
        if (_running.TryGetValue(id, out var running))
            await running.Task.WaitAsync(ct).ConfigureAwait(false);
        else if (record["status"]?.GetValue<string>() == "running"
            && Get(parent, id)["status"]?.GetValue<string>() == "running")
            throw new InvalidOperationException("Sub-agent is owned by another running runtime.");
    }

    public async Task<JsonObject> WaitAsync(string parent, string id, int milliseconds, CancellationToken ct)
    {
        Get(parent, id); // Scope check applies even when the task is live.
        if (_running.TryGetValue(id, out var running))
            await Task.WhenAny(running.Task, Task.Delay(Math.Clamp(milliseconds, 0, 60_000), ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return Get(parent, id);
    }

    public async Task<JsonObject> CancelAsync(string parent, string id, CancellationToken ct)
    {
        var record = Get(parent, id);
        RunningTask? running;
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _running.TryGetValue(id, out running);
            if (running is null && record["status"]?.GetValue<string>() == "running")
            {
                // Completion persists the terminal status before removing the local handle under this lock.
                record = Get(parent, id);
                if (record["status"]?.GetValue<string>() == "running")
                    throw new InvalidOperationException("Sub-agent is owned by another running runtime.");
                return record;
            }
            running?.Cancellation.Cancel();
        }
        if (running is not null)
            await running.Task.WaitAsync(ct).ConfigureAwait(false);
        return Get(parent, id);
    }

    public async ValueTask DisposeAsync()
    {
        RunningTask[] tasks;
        lock (_state)
        {
            if (_disposed) return;
            _disposed = true; _lifetime.Cancel();
            _sessionLimits.Clear();
            _turnBudgets.Clear();
            tasks = _running.Values.ToArray();
        }
        try { await Task.WhenAll(tasks.Select(x => x.Task)).ConfigureAwait(false); }
        finally
        {
            foreach (var run in tasks) run.Cancellation.Dispose();
            _running.Clear(); _lifetime.Dispose();
        }
    }
    private sealed class RunningTask(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public AgentSteeringQueue Steering { get; } = new(32);
        public Task Task { get; set; } = Task.CompletedTask;
    }
}

internal sealed record SubAgentConcurrencySnapshot(int? SessionLimit, int Running, int Starting, int? TurnStarted, int Waiting = 0)
{
    internal int Limit => SessionLimit ?? SubAgentTaskManager.DefaultConcurrentRunsPerParent;
}

internal sealed record SubAgentConcurrencyChangedEvent(string ParentSessionId) : RuntimeEvent;

internal sealed class SubAgentBusyException(string message) : InvalidOperationException(message);
