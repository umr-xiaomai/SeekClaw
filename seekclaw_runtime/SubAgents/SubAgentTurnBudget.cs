namespace SeekClaw.Runtime.SubAgents;

internal sealed class SubAgentTurnBudget
{
    internal const int MaxStarts = 10;
    private int _remaining = MaxStarts;

    internal void Reserve()
    {
        while (true)
        {
            var remaining = Volatile.Read(ref _remaining);
            if (remaining == 0)
                throw new SubAgentBusyException($"Ultra allows at most {MaxStarts} new sub-agents per turn. Use existing results or continue directly.");
            if (Interlocked.CompareExchange(ref _remaining, remaining - 1, remaining) == remaining)
                return;
        }
    }

    internal void ReleaseReservation() => Interlocked.Increment(ref _remaining);
}
