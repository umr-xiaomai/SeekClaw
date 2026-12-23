namespace SeekClaw.Runtime.Execution;

internal enum ActiveTurnPhase
{
    Reserved,
    Bound,
    Executing,
    Finalizing,
    Completed,
}

/// <summary>Identifies one admitted turn execution and guards its lifecycle transitions.</summary>
internal sealed class ActiveTurnIdentity
{
    private readonly Lock _gate = new();
    private ActiveTurnPhase _phase = ActiveTurnPhase.Reserved;
    private string? _clientTurnId;

    public Guid ExecutionId { get; } = Guid.NewGuid();
    public string ExecutionIdText => ExecutionId.ToString("D");

    public string? ClientTurnId
    {
        get
        {
            lock (_gate) return _clientTurnId;
        }
    }

    public ActiveTurnPhase Phase
    {
        get
        {
            lock (_gate) return _phase;
        }
    }

    public bool IsActive
    {
        get
        {
            lock (_gate)
                return _phase is ActiveTurnPhase.Reserved or ActiveTurnPhase.Bound or ActiveTurnPhase.Executing;
        }
    }

    public bool TryBind(string clientTurnId)
    {
        if (string.IsNullOrWhiteSpace(clientTurnId)) return false;
        lock (_gate)
        {
            if (_phase != ActiveTurnPhase.Reserved) return false;
            _clientTurnId = clientTurnId;
            _phase = ActiveTurnPhase.Bound;
            return true;
        }
    }

    public bool TryStartExecuting()
    {
        lock (_gate)
        {
            if (_phase is not (ActiveTurnPhase.Reserved or ActiveTurnPhase.Bound)) return false;
            _phase = ActiveTurnPhase.Executing;
            return true;
        }
    }

    public bool TryBeginFinalizing()
    {
        lock (_gate)
        {
            if (_phase is not (ActiveTurnPhase.Reserved or ActiveTurnPhase.Bound or ActiveTurnPhase.Executing))
                return false;
            _phase = ActiveTurnPhase.Finalizing;
            return true;
        }
    }

    public bool TryComplete()
    {
        lock (_gate)
        {
            if (_phase != ActiveTurnPhase.Finalizing) return false;
            _phase = ActiveTurnPhase.Completed;
            return true;
        }
    }

    public bool Matches(Guid executionId) => ExecutionId == executionId;
}
