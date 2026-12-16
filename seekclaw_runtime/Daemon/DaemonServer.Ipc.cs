using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using SeekClaw.Runtime.Events;

namespace SeekClaw.Runtime.Daemon;

public sealed partial class DaemonServer
{
    internal const int GlobalRequestLimit = 32;
    internal const int ConnectionRequestLimit = 12;
    private const int ConnectionControlLimit = 8;
    private const int OutboundQueueLimit = 64;
    // Charge ordinary backlog by encoded bytes, including the write in progress.
    // A successful direct reply can use the single oversize allowance (e.g. session.get).
    private const long OutboundQueueByteLimit = 128L * 1024 * 1024;
    private const int TurnEventLimit = 256;
    private const int BroadcastEventLimit = 512;
    // 40 MiB of attachments take about 53.4 MiB in base64. Leave room for
    // JSON escaping and for the rest of the request alongside the attachments.
    private const int MaxIpcFrameBytes = 128 * 1024 * 1024;
    private static readonly TimeSpan OutputWriteTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EofDrainTimeout = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _requestSlots = new(GlobalRequestLimit, GlobalRequestLimit);

    private static bool IsControlRequest(string method, JsonObject request) => method is
        "agent.cancel" or "agent.steer" or "agent.approve" or "agent.approval" or "agent.answer"
        or "browser.attach" or "browser.reply" or "command.write" or "command.terminate" or "command.close"
        or "subagent.cancel" or "agent.turnStatus"
        || (method == "session.compact" && Params(request)["cancel"] is JsonValue cancel
            && cancel.TryGetValue<bool>(out var requested) && requested);

    private static async ValueTask<JsonObject?> DeserializeFrameAsync(ReadOnlySequence<byte> frame, CancellationToken ct)
    {
        var reader = PipeReader.Create(frame);
        try
        {
            return await JsonSerializer.DeserializeAsync(reader, DaemonIpcJsonContext.Default.JsonObject, ct)
                .ConfigureAwait(false);
        }
        catch (JsonException) { return null; }
        finally { await reader.CompleteAsync().ConfigureAwait(false); }
    }

    private static bool IsBlankFrame(ReadOnlySequence<byte> frame)
    {
        foreach (var segment in frame)
            foreach (var b in segment.Span)
                if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r')) return false;
        return true;
    }

    private static ReadOnlySequence<byte> StripUtf8Bom(ReadOnlySequence<byte> frame)
    {
        var reader = new SequenceReader<byte>(frame);
        return reader.IsNext("\uFEFF"u8, advancePast: true) ? frame.Slice(reader.Position) : frame;
    }

    private static async Task AbortOnTurnEventOverflowAsync(DaemonEventSubscription subscription, ConnectionOutput output)
    {
        if (await subscription.Overflowed.ConfigureAwait(false))
            _ = output.AbortAsync("turn event backlog exceeded its limit");
    }

    internal sealed class ConnectionOutput(
        Stream stream, CancellationTokenSource connectionCts, long byteLimit = OutboundQueueByteLimit)
    {
        private readonly Channel<OutboundFrame> _queue = Channel.CreateBounded<OutboundFrame>(
            new BoundedChannelOptions(OutboundQueueLimit) { SingleReader = true });
        private readonly Lock _gate = new();
        private long _outstandingBytes;
        private bool _oversizedReplyOutstanding;
        private Task? _abort;
        private bool _completed;
        public string? Failure { get; private set; }

        public void Post(byte[] bytes) => Enqueue(new(bytes, CancellationToken.None, null));

        public Task SendAsync(byte[] bytes, CancellationToken ct) => SendAsync(bytes, ct, null);

        public Task SendReplyAsync(byte[] bytes, long requestId, CancellationToken ct) => SendAsync(bytes, ct, requestId);

        private Task SendAsync(byte[] bytes, CancellationToken ct, long? replyId)
        {
            ct.ThrowIfCancellationRequested();
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Enqueue(new(bytes, ct, sent), replyId);
            return sent.Task.WaitAsync(ct);
        }

        private void Enqueue(OutboundFrame frame, long? replyId = null)
        {
            lock (_gate)
            {
                if (!_completed && !connectionCts.IsCancellationRequested)
                {
                    if (frame.Bytes.Length > byteLimit && replyId is { } id)
                    {
                        // Keep at most one oversized reply across the queue and the in-flight write.
                        // Retryable busy replies use the ordinary queue budget and preserve wire ordering.
                        frame = _oversizedReplyOutstanding
                            ? frame with { Bytes = CreateBusyResponse(id) }
                            : frame with { IsOversizedReply = true };
                    }

                    if (frame.IsOversizedReply || frame.Bytes.Length <= byteLimit - _outstandingBytes)
                    {
                        if (_queue.Writer.TryWrite(frame))
                        {
                            if (frame.IsOversizedReply) _oversizedReplyOutstanding = true;
                            else _outstandingBytes += frame.Bytes.Length;
                            return;
                        }
                        _ = AbortAsync("outbound queue exceeded its frame limit");
                    }
                    else _ = AbortAsync("outbound queue exceeded its byte limit");
                }
            }
            frame.Sent?.TrySetCanceled(connectionCts.Token);
        }

        public Task AbortAsync(string? reason = null)
        {
            lock (_gate)
            {
                if (_abort is not null) return _abort;
                if (!connectionCts.IsCancellationRequested) Failure = reason;
                return _abort = connectionCts.CancelAsync();
            }
        }

        public void Complete()
        {
            lock (_gate)
            {
                _completed = true;
                _queue.Writer.TryComplete();
            }
        }

        private void Release(OutboundFrame frame)
        {
            lock (_gate)
            {
                if (frame.IsOversizedReply) _oversizedReplyOutstanding = false;
                else _outstandingBytes -= frame.Bytes.Length;
            }
        }

        public async Task RunAsync()
        {
            OutboundFrame? current = null;
            try
            {
                await foreach (var frame in _queue.Reader.ReadAllAsync(connectionCts.Token).ConfigureAwait(false))
                {
                    current = frame;
                    connectionCts.Token.ThrowIfCancellationRequested();
                    if (frame.Cancellation.IsCancellationRequested)
                    {
                        Release(frame);
                        current = null;
                        frame.Sent?.TrySetCanceled(frame.Cancellation);
                        continue;
                    }
                    using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(connectionCts.Token);
                    writeCts.CancelAfter(OutputWriteTimeout);
                    await stream.WriteAsync(frame.Bytes.AsMemory(), writeCts.Token).ConfigureAwait(false);
                    Release(frame);
                    current = null;
                    frame.Sent?.TrySetResult();
                }
            }
            catch (OperationCanceledException) when (connectionCts.IsCancellationRequested) { }
            catch (OperationCanceledException) { _ = AbortAsync("write timed out"); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _ = AbortAsync("write failed");
            }
            finally
            {
                Complete();
                if (current is not null) Cancel(current);
                while (_queue.Reader.TryRead(out var pending)) Cancel(pending);
            }
        }

        private void Cancel(OutboundFrame frame)
        {
            Release(frame);
            frame.Sent?.TrySetCanceled(connectionCts.Token);
        }

        private sealed record OutboundFrame(
            byte[] Bytes, CancellationToken Cancellation, TaskCompletionSource? Sent, bool IsOversizedReply = false);
    }
}

[JsonSerializable(typeof(JsonObject))]
internal sealed partial class DaemonIpcJsonContext : JsonSerializerContext;
