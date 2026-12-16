using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Agents;

/// <summary>
/// Messages sent with "steer" while an agent turn is running. The agent drains this
/// queue between model/tool steps so guidance never cancels an in-flight request.
/// </summary>
public sealed class AgentSteeringQueue
{
    private readonly Lock _gate = new();
    private readonly Queue<ChatMessage> _messages = new();
    private TaskCompletionSource? _inputReady;
    private bool _accepting = true;
    private readonly int _capacity;

    public AgentSteeringQueue(int capacity = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
    }

    public bool TryEnqueue(ChatMessage message) => Enqueue(message) == AgentSteeringEnqueueResult.Accepted;

    internal AgentSteeringEnqueueResult Enqueue(ChatMessage message, Action? recordAcceptance = null)
    {
        lock (_gate)
        {
            if (!_accepting) return AgentSteeringEnqueueResult.Closed;
            if (_messages.Count >= _capacity) return AgentSteeringEnqueueResult.Full;
            if (recordAcceptance is not null)
            {
                _messages.EnsureCapacity(_messages.Count + 1);
                recordAcceptance();
            }
            _messages.Enqueue(message);
            SignalInput();
            return AgentSteeringEnqueueResult.Accepted;
        }
    }

    // Observing readiness does not drain input. The agent must finish pairing tool results first.
    internal Task InputReady
    {
        get
        {
            lock (_gate)
            {
                if (_messages.Count != 0 || !_accepting) return Task.CompletedTask;
                return (_inputReady ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
        }
    }

    private void SignalInput()
    {
        _inputReady?.TrySetResult();
        _inputReady = null;
    }

    public IReadOnlyList<ChatMessage> Drain()
    {
        lock (_gate)
        {
            var messages = new List<ChatMessage>(_messages.Count);
            while (_messages.Count > 0) messages.Add(_messages.Dequeue());
            return messages;
        }
    }

    /// <summary>
    /// Atomically closes an empty queue. When a message raced with completion the queue
    /// stays open so the Agent can run one more step and drain it.
    /// </summary>
    public bool TryCompleteIfEmpty()
    {
        lock (_gate)
        {
            if (_messages.Count > 0) return false;
            _accepting = false;
            SignalInput();
            return true;
        }
    }

    public void Complete()
    {
        lock (_gate)
        {
            _accepting = false;
            SignalInput();
        }
    }
}

internal enum AgentSteeringEnqueueResult { Accepted, Closed, Full }
