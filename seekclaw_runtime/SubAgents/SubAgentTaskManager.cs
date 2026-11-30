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
    private readonly ConcurrentDictionary<string, RunningTask> _running = new(StringComparer.Ordinal);
    private readonly SessionTurnCoordinator _operations = new(records.LockDirectory);
    private readonly ExecutionBackendGate _backendGate = backendGate ?? new(Path.GetDirectoryName(records.LockDirectory)!);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _state = new();
    private readonly SemaphoreSlim _slots = new(8, 8);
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

    public async Task<JsonObject> StartAsync(string parent, JsonObject record,
        Func<AgentSteeringQueue, CancellationToken, Task<AgentTurnResult>> run, CancellationToken ct)
    {
        var id = record["id"]!.GetValue<string>();
        using var lease = await _operations.AcquireAsync(id, ct).ConfigureAwait(false);
        // Detached runs may outlive the parent turn. Admission is nonblocking so a parent
        // can unwind when a transition is already waiting for its lease to drain.
        var backendLease = _backendGate.EnterNative(ct);
        try
        {
            return StartAdmitted(parent, record, run, id, backendLease);
        }
        catch
        {
            backendLease.Dispose();
            throw;
        }
    }

    private JsonObject StartAdmitted(string parent, JsonObject record,
        Func<AgentSteeringQueue, CancellationToken, Task<AgentTurnResult>> run, string id,
        ExecutionBackendLease backendLease)
    {
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var existing = records.Get("subagent", id);
            if (existing is not null && existing["parent"]?.GetValue<string>() != parent)
                throw new InvalidOperationException("Sub-agent task belongs to another conversation.");
            if (_running.TryGetValue(id, out var active) && !active.Task.IsCompleted)
                throw new InvalidOperationException("Sub-agent is already running; wait or cancel it before sending another instruction.");
            if (_running.TryRemove(id, out var previous)) previous.Cancellation.Dispose();
            if (records.Get("subagent", id) is { } stored && stored["status"]?.GetValue<string>() == "running"
                && ProcessIdentity.IsAlive(stored) && stored["instance"]?.GetValue<string>() != _instance)
                throw new InvalidOperationException("Sub-agent is still running in another runtime.");
            if (!_slots.Wait(0))
                throw new InvalidOperationException("Sub-agent concurrency limit reached.");
            record = (JsonObject)record.DeepClone();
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
            try { records.Put("subagent", id, parent, record); }
            catch { _slots.Release(); throw; }
            var snapshot = (JsonObject)record.DeepClone();
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var running = new RunningTask(cancellation);
            _running[id] = running;
            // Schedule after registration so status/cancel always observe a complete handle.
            running.Task = Task.Run(async () =>
            {
                using var admittedRun = backendLease;
                try
                {
                    var result = await run(running.Steering, cancellation.Token).ConfigureAwait(false);
                    record["status"] = result.Cancelled ? "cancelled" : result.Error is null ? "completed" : "failed";
                    record["output"] = result.Text; record["error"] = result.Error;
                    if (result.InvokedModelRef is { } invokedModelRef) record["model"] = invokedModelRef;
                    if (result.Maintenance is { } maintenance) await maintenance.ConfigureAwait(false);
                }
                catch (OperationCanceledException) { record["status"] = "cancelled"; record.Remove("output"); }
                catch (Exception ex) { record["status"] = "failed"; record["error"] = ex.Message; }
                finally
                {
                    running.Steering.Complete();
                    record["updatedAt"] = DateTimeOffset.UtcNow.ToString("O");
                    try { records.Put("subagent", id, parent, record); }
                    finally
                    {
                        _slots.Release();
                        lock (_state)
                        {
                            if (_running.TryRemove(KeyValuePair.Create(id, running)))
                                cancellation.Dispose();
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
            running?.Cancellation.Cancel();
        }
        if (running is not null)
        {
            await running.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        else if (record["status"]?.GetValue<string>() == "running")
            throw new InvalidOperationException("Sub-agent is owned by another running runtime.");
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
            _running.Clear(); _lifetime.Dispose(); _slots.Dispose();
        }
    }
    private sealed class RunningTask(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public AgentSteeringQueue Steering { get; } = new(32);
        public Task Task { get; set; } = Task.CompletedTask;
    }
}
