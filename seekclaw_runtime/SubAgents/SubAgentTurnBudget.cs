namespace SeekClaw.Runtime.SubAgents;

internal sealed class SubAgentTurnBudget : IDisposable
{
    // Keep the usual cumulative budget, but always allow one full wave at the session limit.
    internal static int MaxStarts(int concurrency) => Math.Max(10, concurrency);
    private SubAgentTaskManager? _owner;
    private string? _parent;
    private int _reserved;
    private int _waiting;
    internal int Waiting
    {
        get => Volatile.Read(ref _waiting);
        set => Volatile.Write(ref _waiting, value);
    }
    internal int Started { get; private set; }

    // The owning manager serializes reservation, commit and snapshot reads.
    internal void Reserve(SubAgentTaskManager owner, string parent, int concurrency)
    {
        var limit = MaxStarts(concurrency);
        if (_reserved + Started >= limit)
            throw new SubAgentBusyException($"Ultra allows at most {limit} new sub-agents per turn. Use existing results or continue directly.");
        _owner = owner;
        _parent = parent;
        _reserved++;
    }

    internal void ReleaseReservation() => _reserved--;

    internal void CommitStart()
    {
        _reserved--;
        Started++;
    }

    public void Dispose()
    {
        if (_owner is { } owner && _parent is { } parent) owner.ForgetTurnBudget(parent, this);
    }
}
