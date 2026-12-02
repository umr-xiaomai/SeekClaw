using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Daemon;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests
{
    [Fact]
    public async Task IpcAdmission_RejectsLocalAndGlobalOverload_AndAdmitsControlRequests()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var started = Enumerable.Range(0, DaemonServer.GlobalRequestLimit)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        async Task<AgentTurnResult> HoldTurn(AgentSession _, WorkspaceInfo __, string message, CancellationToken ct)
        {
            started[int.Parse(message)].SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The turn should be cancelled.");
        }

        var first = await StartServerAsync(HoldTurn);
        var second = await ConnectServerAsync(_server!);
        var third = await ConnectServerAsync(_server!);
        var spare = await ConnectServerAsync(_server!);

        await FillAsync(first, 0, DaemonServer.ConnectionRequestLimit);
        await first.SendAsync(500, "ping");
        AssertBusy(await first.ReadAsync(), 500);
        await spare.SendAsync(501, "ping");
        Assert.Equal("pong", (await spare.ReadAsync())["event"]!.GetValue<string>());

        await FillAsync(second, DaemonServer.ConnectionRequestLimit, DaemonServer.ConnectionRequestLimit);
        await FillAsync(third, 2 * DaemonServer.ConnectionRequestLimit,
            DaemonServer.GlobalRequestLimit - 2 * DaemonServer.ConnectionRequestLimit);
        await spare.SendAsync(502, "ping");
        AssertBusy(await spare.ReadAsync(), 502);

        await first.SendAsync(503, "agent.approve", new JsonObject { ["approvalId"] = "expired", ["decision"] = "approve" });
        Assert.Equal("approval request is no longer pending", (await first.ReadAsync())["data"]!.GetValue<string>());
        await first.SendAsync(504, "agent.answer", new JsonObject { ["questionId"] = "expired", ["answer"] = "yes" });
        Assert.Equal("This question is no longer pending.", (await first.ReadAsync())["data"]!.GetValue<string>());
        await first.SendAsync(505, "agent.cancel", new JsonObject { ["requestId"] = 100 });
        var replies = new[] { await first.ReadAsync(), await first.ReadAsync() };
        Assert.Contains(replies, reply => reply["id"]!.GetValue<long>() == 505 && reply["event"]!.GetValue<string>() == "result");
        Assert.Contains(replies, reply => reply["id"]!.GetValue<long>() == 100 && reply["event"]!.GetValue<string>() == "cancelled");

        // The terminal write may precede release of the slot by the dispatch worker.
        while (true)
        {
            await first.SendAsync(506, "ping");
            var reply = await first.ReadAsync();
            if (reply["event"]!.GetValue<string>() == "pong") break;
            AssertBusy(reply, 506);
            await Task.Delay(10, timeout.Token);
        }

        async Task FillAsync(TestConnection connection, int offset, int count)
        {
            for (var i = offset; i < offset + count; i++)
            {
                var session = _runtime!.Sessions.Create(_runtime.Workspace);
                await connection.SendAsync(100 + i, "chat", new JsonObject
                {
                    ["sessionId"] = session.Header.Id,
                    ["message"] = i.ToString(),
                });
            }
            await Task.WhenAll(started.Skip(offset).Take(count).Select(signal => signal.Task)).WaitAsync(timeout.Token);
        }

        static void AssertBusy(JsonObject reply, long id)
        {
            Assert.Equal(id, reply["id"]!.GetValue<long>());
            Assert.Equal("error", reply["event"]!.GetValue<string>());
            Assert.Equal("busy", reply["details"]!["code"]!.GetValue<string>());
            Assert.True(reply["details"]!["retryable"]!.GetValue<bool>());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IpcFrames_HandleMalformedLinesAndSegmentedAttachmentsAtEof(bool trailingNewline)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await StartServerAsync((_, _, message, _) => Task.FromResult(new AgentTurnResult(message, false, null)));
        var (client, serverTask) = await ConnectIpcSocketAsync();
        using (client)
        await using (var stream = new NetworkStream(client))
        using (var responseReader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
        {
            await stream.WriteAsync("\uFEFF \t\r\n{\r\n{\"id\":\"invalid\",\"method\":\"ping\"}\n{\"id\":1,\"method\":\"ping\"}\r\n"u8.ToArray(), timeout.Token);
            var firstReplies = new[] { await ReadAsync(), await ReadAsync(), await ReadAsync() };
            Assert.Contains(firstReplies, reply => reply["data"]!.GetValue<string>() == "Invalid JSON request");
            Assert.Contains(firstReplies, reply => reply["data"]!.GetValue<string>() == "Request id and method have invalid types");
            Assert.Contains(firstReplies, reply => reply["id"]!.GetValue<long>() == 1 && reply["event"]!.GetValue<string>() == "pong");

            const string message = "图像 🐾";
            var prefix = Encoding.UTF8.GetBytes(
                $$"""
                {"id":2,"method":"chat","params":{"message":"{{message}}","images":[{"name":"test.png","mediaType":"image/png","data":"
                """);
            await stream.WriteAsync(prefix, timeout.Token);
            var base64 = Convert.ToBase64String(new byte[2 * 1024 * 1024]);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(base64), timeout.Token);
            await stream.WriteAsync("\"}]}}"u8.ToArray(), timeout.Token);
            if (trailingNewline) await stream.WriteAsync("\n"u8.ToArray(), timeout.Token);
            client.Shutdown(SocketShutdown.Send);

            var done = await ReadAsync();
            Assert.Equal(2, done["id"]!.GetValue<long>());
            Assert.Equal("done", done["event"]!.GetValue<string>());
            Assert.Equal(message, done["data"]!.GetValue<string>());
            await serverTask.WaitAsync(timeout.Token);
            Assert.Null(await responseReader.ReadLineAsync(timeout.Token));

            async Task<JsonObject> ReadAsync() => JsonNode.Parse(
                Assert.IsType<string>(await responseReader.ReadLineAsync(timeout.Token)))!.AsObject();
        }
    }

    [Fact]
    public async Task NamedPipeDisconnect_CancelsAWaitingTurnWithoutAnEofGracePeriod()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await StartServerAsync(async (_, _, _, ct) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException("The turn should be cancelled.");
            }
            finally { if (ct.IsCancellationRequested) cancelled.SetResult(); }
        });
        var pipeName = $"seekclaw-disconnect-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accepted = server.WaitForConnectionAsync(timeout.Token);
        await client.ConnectAsync(timeout.Token);
        await accepted;
        var serverTask = _server!.HandleConnectionAsync(server, timeout.Token);
        await client.WriteAsync("{\"id\":1,\"method\":\"chat\",\"params\":{\"message\":\"wait\"}}\n"u8.ToArray(), timeout.Token);
        await started.Task.WaitAsync(timeout.Token);

        client.Dispose();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), timeout.Token);
        await serverTask.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task DaemonEvents_MergeOnlyAdjacentDeltasAndDrainCriticalEventsInOrder()
    {
        var bus = new EventBus();
        using var daemon = bus.SubscribeDaemon(7);
        using var legacy = bus.Subscribe();
        var reset = new AssistantStreamResetEvent("model", 3, 2);
        var usage = new UsageRecordedEvent("provider", "model", 1, 2, 0m, TimeSpan.Zero, 1, 0);
        var end = new TurnCompletedEvent("session", false, null);
        var largeDelta = new string('x', DaemonEventSubscription.MaxBatchChars);
        RuntimeEvent[] published = [
            new AssistantTextDeltaEvent("a"), new AssistantTextDeltaEvent("b"),
            new ThinkingDeltaEvent("r"), new ThinkingDeltaEvent("s"), reset,
            new AssistantTextDeltaEvent(largeDelta), new AssistantTextDeltaEvent("c"), usage, end,
        ];
        foreach (var evt in published) bus.Publish(evt);
        daemon.Dispose();
        legacy.Dispose();
        var batches = new List<RuntimeEvent>();
        await foreach (var evt in daemon.ReadAllAsync(CancellationToken.None)) batches.Add(evt);

        Assert.False(await daemon.Overflowed);
        Assert.Collection(batches,
            evt => Assert.Equal("ab", Assert.IsType<AssistantTextDeltaEvent>(evt).Delta),
            evt => Assert.Equal("rs", Assert.IsType<ThinkingDeltaEvent>(evt).Delta),
            evt => Assert.Same(reset, evt),
            evt => Assert.Equal(largeDelta, Assert.IsType<AssistantTextDeltaEvent>(evt).Delta),
            evt => Assert.Equal("c", Assert.IsType<AssistantTextDeltaEvent>(evt).Delta),
            evt => Assert.Same(usage, evt),
            evt => Assert.Same(end, evt));
        foreach (var expected in published) Assert.Same(expected, await legacy.Reader.ReadAsync());
    }

    [Fact]
    public async Task DaemonEvents_OverflowDisconnectsBlockedPeerAndCancelsTurn_WhileAnotherPeerReceivesBroadcasts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overflowNow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var healthy = await StartServerAsync(async (_, _, _, ct) =>
        {
            try
            {
                _runtime!.Events.Publish(new AssistantTextDeltaEvent("first"));
                await overflowNow.Task.WaitAsync(ct);
                for (var i = 0; i < 1024; i++)
                {
                    _runtime.Events.Publish(new AssistantTextDeltaEvent("delta"));
                    _runtime.Events.Publish(new AssistantStreamResetEvent("model", 5, 0));
                }
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException("The turn should be cancelled.");
            }
            finally { if (ct.IsCancellationRequested) cancelled.TrySetResult(); }
        });
        var (slow, slowServer) = await ConnectIpcSocketAsync(socket => new BlockedIpcOutput(socket, writeStarted));
        using (slow)
        await using (var stream = new NetworkStream(slow))
        {
            await stream.WriteAsync("{\"id\":1,\"method\":\"chat\",\"params\":{\"message\":\"hold\"}}\n"u8.ToArray(), timeout.Token);
            await writeStarted.Task.WaitAsync(timeout.Token);
            _runtime!.Events.Publish(new ScheduledTaskUpdatedEvent());
            Assert.Equal("schedule.changed", (await healthy.ReadAsync())["event"]!.GetValue<string>());
            Assert.False(cancelled.Task.IsCompleted);

            overflowNow.SetResult();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), timeout.Token);
            await slowServer.WaitAsync(timeout.Token);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], timeout.Token));
            await healthy.SendAsync(3, "ping");
            Assert.Equal("pong", (await healthy.ReadAsync())["event"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task IpcOutput_CountsInFlightAndQueuedBytesAgainstTheSameLimit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var connection = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new BlockedOutput(started);
        var output = new DaemonServer.ConnectionOutput(stream, connection, byteLimit: 64);
        var pump = output.RunAsync();
        var pending = output.SendAsync(new byte[40], timeout.Token);
        await started.Task.WaitAsync(timeout.Token);
        output.Post(new byte[24]);
        Assert.False(connection.IsCancellationRequested);
        output.Post(new byte[1]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(timeout.Token));
        await pump.WaitAsync(timeout.Token);
        await output.AbortAsync();
        Assert.True(connection.IsCancellationRequested);
        Assert.Equal("outbound queue exceeded its byte limit", output.Failure);
    }

    [Fact]
    public async Task IpcOutput_AllowsOneOversizedReplyAndReturnsBusyForAnother()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new GatedOutput(started, resume.Task);
        var output = new DaemonServer.ConnectionOutput(stream, connection, byteLimit: 256);
        var pump = output.RunAsync();
        var firstReply = ReplyBytes(1);
        var ordinaryFrame = "{\"id\":0,\"event\":\"notice\"}\n"u8.ToArray();
        var first = output.SendReplyAsync(firstReply, 1, timeout.Token);
        await started.Task.WaitAsync(timeout.Token);
        output.Post(ordinaryFrame);
        var second = output.SendReplyAsync(ReplyBytes(2), 2, timeout.Token);
        resume.SetResult();
        await Task.WhenAll(first, second).WaitAsync(timeout.Token);

        var written = stream.ToArray();
        Assert.True(written.AsSpan(0, firstReply.Length).SequenceEqual(firstReply));
        Assert.True(written.AsSpan(firstReply.Length, ordinaryFrame.Length).SequenceEqual(ordinaryFrame));
        var busy = JsonNode.Parse(written.AsSpan(firstReply.Length + ordinaryFrame.Length))!.AsObject();
        Assert.Equal(2, busy["id"]!.GetValue<long>());
        Assert.Equal("error", busy["event"]!.GetValue<string>());
        Assert.Equal("busy", busy["details"]!["code"]!.GetValue<string>());
        Assert.True(busy["details"]!["retryable"]!.GetValue<bool>());

        var thirdReply = ReplyBytes(3);
        await output.SendReplyAsync(thirdReply, 3, timeout.Token);
        output.Complete();
        await pump.WaitAsync(timeout.Token);
        Assert.True(stream.ToArray().AsSpan(written.Length).SequenceEqual(thirdReply));
        Assert.False(connection.IsCancellationRequested);
        Assert.Null(output.Failure);

        static byte[] ReplyBytes(long id) => Encoding.UTF8.GetBytes(new JsonObject
        {
            ["id"] = id,
            ["event"] = "result",
            ["data"] = new string('a', 384),
        }.ToJsonString() + "\n");
    }

    private sealed class GatedOutput(TaskCompletionSource started, Task resume) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await resume.WaitAsync(cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class BlockedOutput(TaskCompletionSource started) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private async Task<(Socket Client, Task Server)> ConnectIpcSocketAsync(Func<Socket, NetworkStream>? createStream = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await client.ConnectAsync(listener.LocalEndpoint, _serverCts.Token);
            var socket = await listener.AcceptSocketAsync(_serverCts.Token);
            return (client, RunAsync(socket));
        }
        finally { listener.Stop(); }

        async Task RunAsync(Socket socket)
        {
            await using var stream = createStream?.Invoke(socket) ?? new NetworkStream(socket, ownsSocket: true);
            await _server!.HandleConnectionAsync(stream, _serverCts.Token);
        }
    }

    private sealed class BlockedIpcOutput(Socket socket, TaskCompletionSource started) : NetworkStream(socket, ownsSocket: true)
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }
}
