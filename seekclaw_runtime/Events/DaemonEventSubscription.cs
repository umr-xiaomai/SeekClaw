using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;

namespace SeekClaw.Runtime.Events;

/// <summary>
/// Daemon-only subscription. Its pending tail can coalesce contiguous deltas before
/// the reader claims it. An overflow ends the subscription and signals its owner even
/// if the reader is blocked writing the previous event.
/// </summary>
internal sealed class DaemonEventSubscription : IDisposable
{
    internal const int MaxBatchChars = 16 * 1024;

    private readonly Lock _gate = new();
    private readonly Channel<PendingEvent> _pending;
    private readonly TaskCompletionSource<bool> _overflow = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly EventBus _owner;
    private readonly Func<RuntimeEvent, bool>? _filter;
    private PendingEvent? _tail;
    private bool _closed;

    internal DaemonEventSubscription(EventBus owner, int capacity, Func<RuntimeEvent, bool>? filter)
    {
        _owner = owner;
        _filter = filter;
        _pending = Channel.CreateBounded<PendingEvent>(new BoundedChannelOptions(capacity) { SingleReader = true });
    }

    internal Task<bool> Overflowed => _overflow.Task;

    // Called in publish order under the bus gate. The reader only takes our local gate.
    internal bool TryPublish(RuntimeEvent evt)
    {
        if (_filter is not null && !_filter(evt)) return true;
        lock (_gate)
        {
            if (_closed) return false;
            if (_tail?.TryAppend(evt) == true) return true;

            var item = new PendingEvent(evt);
            if (_pending.Writer.TryWrite(item))
            {
                _tail = item;
                return true;
            }

            Complete(overflowed: true);
            return false;
        }
    }

    internal async IAsyncEnumerable<RuntimeEvent> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        while (await _pending.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            PendingEvent? item;
            lock (_gate)
            {
                if (!_pending.Reader.TryRead(out item)) continue;
                if (ReferenceEquals(_tail, item)) _tail = null;
            }
            yield return item.ToEvent();
        }
    }

    public void Dispose()
    {
        _owner.Remove(this);
        lock (_gate) Complete(overflowed: false);
    }

    private void Complete(bool overflowed)
    {
        if (_closed) return;
        _closed = true;
        _tail = null;
        _overflow.SetResult(overflowed);
        _pending.Writer.TryComplete();
    }

    private sealed class PendingEvent(RuntimeEvent evt)
    {
        private StringBuilder? _merged;

        internal bool TryAppend(RuntimeEvent next)
        {
            var (first, added) = (evt, next) switch
            {
                (AssistantTextDeltaEvent a, AssistantTextDeltaEvent b) => (a.Delta, b.Delta),
                (ThinkingDeltaEvent a, ThinkingDeltaEvent b) => (a.Delta, b.Delta),
                _ => (null, null),
            };
            if (first is null || added is null || added.Length > MaxBatchChars - (_merged?.Length ?? first.Length))
                return false;
            (_merged ??= new StringBuilder(first)).Append(added);
            return true;
        }

        internal RuntimeEvent ToEvent() => (evt, _merged) switch
        {
            (AssistantTextDeltaEvent text, { } merged) => text with { Delta = merged.ToString() },
            (ThinkingDeltaEvent thinking, { } merged) => thinking with { Delta = merged.ToString() },
            _ => evt,
        };
    }
}
