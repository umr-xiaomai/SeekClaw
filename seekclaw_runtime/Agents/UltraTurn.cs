namespace SeekClaw.Runtime.Agents;

internal readonly record struct UltraClock(string TurnId, DateTimeOffset Now, DateTimeOffset Deadline, bool Renew = false);

/// <summary>Execution state owned by one live Ultra parent, independent of model routing and context folds.</summary>
internal sealed class UltraTurn(TimeProvider clock, AgentSteeringQueue? steering, CancellationToken cancellation) : IDisposable
{
    private DateTimeOffset _windowStart = clock.GetUtcNow();
    private readonly string _turnId = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    private readonly Dictionary<string, (Task Completion, CancellationTokenRegistration Registration)> _children = new();
    private readonly HashSet<string> _notifiedChildren = new();
    private readonly Dictionary<string, Task> _commands = new();
    private int _remainingSteps;
    private bool _reviewPlan;
    private bool _reminded;

    internal bool HasChildren => _children.Count > 0;
    internal bool HasOutstandingResults => HasChildren || _commands.Count > 0;
    internal bool HasPendingWork => HasOutstandingResults || _remainingSteps > 0;
    internal bool LocalOnly { get; set; }
    internal bool RenewingDeadline { get; set; }

    internal UltraClock ReadClock()
    {
        var now = clock.GetUtcNow();
        if (now - _windowStart >= TimeSpan.FromHours(12)) _windowStart = now;
        return new(_turnId, now, _windowStart.AddHours(24), RenewingDeadline);
    }

    internal void UpdatePlan(int remaining)
    {
        if (remaining < _remainingSteps || _reviewPlan) _reminded = false;
        _reviewPlan = false;
        _remainingSteps = remaining;
    }

    internal void TrackChild(string id, Task completion, Action? stop)
    {
        // A follow-up to an active run keeps its original cancellation ownership.
        if (_children.TryGetValue(id, out var child) && child.Completion == completion) return;
        CollectChild(id);
        _reminded = false;
        _children[id] = (completion, stop is null ? default : _lifetime.Token.Register(stop));
    }

    internal void CollectChild(string id)
    {
        if (!_children.Remove(id, out var child)) return;
        _notifiedChildren.Remove(id);
        child.Registration.Dispose();
        _reminded = false;
    }

    internal void TrackCommand(string id, Task completion)
    {
        _commands[id] = completion;
        _reminded = false;
    }

    internal void CollectCommand(string id)
    {
        if (_commands.Remove(id)) _reminded = false;
    }

    internal Task? CommandCompletion(string id) => _commands.GetValueOrDefault(id);

    public void Dispose()
    {
        // On errors and step limits the caller's cancellation token can still be live.
        try { _lifetime.Cancel(); }
        finally { _lifetime.Dispose(); }
    }

    internal void OnSteering()
    {
        // A progress question does not cancel the work. Let the model reconcile a change of scope once.
        _reviewPlan = _remainingSteps > 0;
        _reminded = false;
    }

    internal string? NextAction()
    {
        if (!HasPendingWork || _reminded) return null;
        _reminded = true;
        if (HasChildren)
            return $"Delegated work has returned. Collect the results with subagent status for {string.Join(", ", _children.Keys)} and integrate them before finishing.";
        if (_commands.Count > 0)
            return $"Check output and exit status with write_stdin for {string.Join(", ", _commands.Keys)}. Use ultra_wait with session_id for a long job when available. For an intended background service, verify readiness and set leave_running on write_stdin.";
        if (_reviewPlan)
        {
            _remainingSteps = 0;
            return "Reconcile the unfinished plan with the latest user message. After a progress question, continue the outstanding work and update the plan. If the user stopped or replaced the task, honor that instruction and do not resume superseded steps.";
        }
        return $"The current plan has {_remainingSteps} unfinished step(s). Execute the next step, verify the result and update the plan. If blocked, report the blocker and stop.";
    }

    internal async Task WaitForChildrenAsync(CancellationToken ct)
    {
        var ready = Task.WhenAll(_children.Values.Select(child => child.Completion));
        var signal = steering is null ? ready : await Task.WhenAny(ready, steering.InputReady).WaitAsync(ct).ConfigureAwait(false);
        await signal.WaitAsync(ct).ConfigureAwait(false);
    }

    internal async Task<string> WaitAsync(TimeSpan duration, Task? command, CancellationToken ct)
    {
        const string elapsed = "Wait elapsed. Recheck the external condition.";
        ct.ThrowIfCancellationRequested();
        var guidance = steering?.InputReady;
        var signals = new List<Task>();
        if (guidance is not null) signals.Add(guidance);
        if (command is not null) signals.Add(command);
        foreach (var (id, child) in _children)
            if (!_notifiedChildren.Contains(id)) signals.Add(child.Completion);
        if (signals.Count == 0)
        {
            await Task.Delay(duration, clock, ct).ConfigureAwait(false);
            return elapsed;
        }
        var ready = signals.Count == 1 ? signals[0] : Task.WhenAny(signals);
        try
        {
            await ready.WaitAsync(duration, clock, ct).ConfigureAwait(false);
            if (guidance?.IsCompleted == true) return "Woken by a new instruction.";
            if (command?.IsCompleted == true) return "Command finished. Read its output and exit status with write_stdin.";
            var completed = _children.Where(pair => pair.Value.Completion.IsCompleted && _notifiedChildren.Add(pair.Key))
                .Select(pair => pair.Key).ToArray();
            return $"Sub-agent work returned. Collect results with subagent status for {string.Join(", ", completed)}. Recheck the original wait condition separately.";
        }
        catch (TimeoutException) { return elapsed; }
    }
}
