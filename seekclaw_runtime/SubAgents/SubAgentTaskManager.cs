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
    internal const int MaxConcurrentRuns = 8;
    internal const int MaxConcurrentRunsPerParent = 3;
    internal const int MaxConcurrentRunsPerProvider = 4;
    internal const int MaxUltraConcurrentRunsPerParent = 6;
    internal const int MaxUltraConcurrentRunsPerProvider = 6;

    private readonly ConcurrentDictionary<string, RunningTask> _running = new(StringComparer.Ordinal);
    private readonly SessionTurnCoordinator _operations = new(records.LockDirectory);
    private readonly ExecutionBackendGate _backendGate = backendGate ?? new(Path.GetDirectoryName(records.LockDirectory)!);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _state = new();
    private readonly Dictionary<string, int> _parentRuns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _providerRuns = new(StringComparer.OrdinalIgnoreCase);
    private int _activeRuns;
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private bool _disposed;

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

    internal IEnumerable<JsonObject> ListRecords(string parent) => records.List("subagent", parent);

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
        StartAsync(parent, providerId: null, _ => Task.FromResult(new StartPlan(record, run)), ct);

    internal sealed record StartPlan(JsonObject Record, Func<AgentSteeringQueue, CancellationToken, Task<AgentTurnResult>> Run,
        string? ExpectedPreviousRunId = null);

    // Use the validated admission route for the run's lifetime. Downstream
    // failover still belongs to the provider pipeline. The public callback-only
    // overloads retain their daemon-wide limit for unrouted work.
    internal Task<JsonObject> StartAsync(string parent, string? providerId,
        Func<CancellationToken, Task<StartPlan>> prepare, CancellationToken ct) =>
        StartAsync(parent, providerId, ultra: false, prepare, ct);

    internal async Task<JsonObject> StartAsync(string parent, string? providerId, bool ultra,
        Func<CancellationToken, Task<StartPlan>> prepare, CancellationToken ct)
    {
        var shutdown = Reserve(parent, providerId, ultra, ct);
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
            var snapshot = StartAdmitted(parent, providerId, plan, id, backendLease, startup.Token);
            started = true; // The detached run now owns the slot and backend lease.
            return snapshot;
        }
        finally
        {
            if (!started)
            {
                try { backendLease?.Dispose(); }
                finally { lock (_state) Release(parent, providerId); }
            }
        }
    }

    private CancellationToken Reserve(string parent, string? providerId, bool ultra, CancellationToken ct)
    {
        lock (_state)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeRuns >= MaxConcurrentRuns)
                throw new SubAgentBusyException($"Sub-agent daemon is busy ({MaxConcurrentRuns} concurrent runs). Wait for a run to finish and retry.");
            // Each request uses its mode's limits against the same active run counts.
            var parentLimit = ultra ? MaxUltraConcurrentRunsPerParent : MaxConcurrentRunsPerParent;
            var providerLimit = ultra ? MaxUltraConcurrentRunsPerProvider : MaxConcurrentRunsPerProvider;
            var parentRuns = providerId is null ? 0 : _parentRuns.GetValueOrDefault(parent);
            if (parentRuns >= parentLimit)
                throw new SubAgentBusyException($"This parent session is busy ({parentLimit} concurrent sub-agent runs). Wait for one to finish and retry.");
            var providerRuns = providerId is null ? 0 : _providerRuns.GetValueOrDefault(providerId);
            if (providerRuns >= providerLimit)
                throw new SubAgentBusyException($"Sub-agent provider '{providerId}' is busy ({providerLimit} concurrent runs). Wait for a run to finish and retry.");

            _activeRuns++;
            if (providerId is not null)
            {
                _parentRuns[parent] = parentRuns + 1;
                _providerRuns[providerId] = providerRuns + 1;
            }
            return _lifetime.Token;
        }
    }

    // Called under _state, either by failed startup or by the run after handoff.
    private void Release(string parent, string? providerId)
    {
        _activeRuns--;
        if (providerId is not null)
        {
            Decrement(_parentRuns, parent);
            Decrement(_providerRuns, providerId);
        }

        static void Decrement(Dictionary<string, int> runs, string key)
        {
            var remaining = runs[key] - 1;
            if (remaining == 0) runs.Remove(key);
            else runs[key] = remaining;
        }
    }

    private JsonObject StartAdmitted(string parent, string? providerId, StartPlan plan, string id,
        ExecutionBackendLease backendLease, CancellationToken ct)
    {
        lock (_state)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            var existing = records.Get("subagent", id);
            if (existing is not null && existing["parent"]?.GetValue<string>() != parent)
                throw new InvalidOperationException("Sub-agent task belongs to another conversation.");
            if (plan.ExpectedPreviousRunId is { } previousRunId && existing?["runId"]?.GetValue<string>() != previousRunId)
                throw new SubAgentBusyException("The automatic Ultra worker changed before it could be reused.");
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
                            Release(parent, providerId);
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
    public async Task<JsonObject?> TrySteerAsync(string parent, string id, string instruction, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);
        if (instruction.Length > 32_000) throw new ArgumentException("Sub-agent guidance is limited to 32000 characters.");
        using var lease = await _operations.AcquireAsync(id, ct).ConfigureAwait(false);
        var record = Get(parent, id);
        Task? finishing = null;
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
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

internal sealed class SubAgentBusyException(string message) : InvalidOperationException(message);
