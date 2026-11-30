using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using SeekClaw.Runtime.Acp;

namespace SeekClaw.Tests;

public sealed class AcpClientTests
{
    private static readonly string Workspace = Path.GetFullPath(Path.GetTempPath());
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task InitializeAndNewUseScopedCwdAndChoosePlan()
    {
        var wire = new FakeWire();
        await using var client = new AcpClient(wire, Workspace);
        await InitializeAsync(client, wire);
        var start = client.NewSessionAsync();
        var request = await wire.TakeAsync("session/new");
        Assert.Equal(Workspace, request.GetProperty("params").GetProperty("cwd").GetString());
        Assert.Empty(request.GetProperty("params").GetProperty("mcpServers").EnumerateArray());
        wire.Reply(request, """
            {"sessionId":"s","_meta":{"private":"secret"},"modes":{"currentModeId":"default","availableModes":[{"id":"plan"}]},
             "configOptions":[{"id":"mode","type":"select","category":"mode","currentValue":"default","options":[{"value":"plan","_meta":{"private":"secret"}}]}]}
            """);
        var set = await wire.TakeAsync("session/set_config_option");
        Assert.Equal("plan", set.GetProperty("params").GetProperty("value").GetString());
        wire.Reply(set, "{}");
        var result = await start.WaitAsync(TestTimeout);
        Assert.Equal("plan", result.GetProperty("modes").GetProperty("currentModeId").GetString());
        Assert.Equal("plan", result.GetProperty("configOptions")[0].GetProperty("currentValue").GetString());
        Assert.DoesNotContain("secret", result.GetRawText());
    }

    [Fact]
    public async Task LoadAndPromptDispatchUpdatesInOrderBeforeReturning()
    {
        var wire = new FakeWire();
        var delivered = new List<string>();
        var firstUpdateEntered = NewSignal();
        var firstUpdateReleased = NewSignal();
        await using var client = new AcpClient(wire, Workspace, async (notification, ct) =>
        {
            var text = notification.GetProperty("update").GetProperty("text").GetString()!;
            if (text == "first")
            {
                firstUpdateEntered.TrySetResult();
                await firstUpdateReleased.Task.WaitAsync(ct);
            }
            delivered.Add(text);
        });
        await InitializeAsync(client, wire);
        var load = client.LoadSessionAsync("s");
        var loadRequest = await wire.TakeAsync("session/load");
        Assert.Equal("s", loadRequest.GetProperty("params").GetProperty("sessionId").GetString());
        Assert.Equal(Workspace, loadRequest.GetProperty("params").GetProperty("cwd").GetString());
        wire.Receive(Update("history"));
        wire.Reply(loadRequest, "{}");
        Assert.Equal("s", (await load.WaitAsync(TestTimeout)).GetProperty("sessionId").GetString());

        var prompt = Prompt(client);
        var request = await wire.TakeAsync("session/prompt");
        wire.Receive(Update("first"));
        wire.Receive(Update("ignored", "other-session"));
        wire.Receive(Update("second"));
        wire.Reply(request, """{"stopReason":"end_turn","usage":{"inputTokens":5,"outputTokens":2,"totalTokens":7}}""");
        await firstUpdateEntered.Task.WaitAsync(TestTimeout);
        Assert.False(prompt.IsCompleted);
        firstUpdateReleased.SetResult();
        var result = await prompt.WaitAsync(TestTimeout);
        Assert.Equal(new[] { "history", "first", "second" }, delivered);
        Assert.Equal(7, result.GetProperty("usage").GetProperty("totalTokens").GetInt32());
    }

    [Theory]
    [InlineData("deny", "selected")]
    [InlineData("missing", "cancelled")]
    [InlineData(null, "cancelled")]
    public async Task MapsPermissionChoicesAndDeclinesClientFileRequests(string? selection, string expectedOutcome)
    {
        var wire = new FakeWire();
        await using var client = new AcpClient(wire, Workspace, requestPermission: (p, _) =>
        {
            Assert.Equal("s", p.GetProperty("sessionId").GetString());
            return Task.FromResult(selection);
        });
        await BindAsync(client, wire);
        var prompt = Prompt(client);
        var request = await wire.TakeAsync("session/prompt");
        wire.Receive(PermissionRequest);
        var approval = await wire.TakeAsync();
        Assert.Equal("permission", approval.GetProperty("id").GetString());
        var outcome = approval.GetProperty("result").GetProperty("outcome");
        Assert.Equal(expectedOutcome, outcome.GetProperty("outcome").GetString());
        if (expectedOutcome == "selected") Assert.Equal(selection, outcome.GetProperty("optionId").GetString());
        else Assert.False(outcome.TryGetProperty("optionId", out _));
        wire.Receive("""{"jsonrpc":"2.0","id":72,"method":"fs/read_text_file","params":{"path":"any"}}""");
        var unsupported = await wire.TakeAsync();
        Assert.Equal(72, unsupported.GetProperty("id").GetInt32());
        Assert.Equal(-32601, unsupported.GetProperty("error").GetProperty("code").GetInt32());
        wire.Reply(request, """{"stopReason":"end_turn"}""");
        await prompt.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task CancelClosesPendingPermissionAndWaitsForPromptResponse()
    {
        var wire = new FakeWire();
        var permissionEntered = NewSignal();
        await using var client = new AcpClient(wire, Workspace, requestPermission: async (_, ct) =>
        {
            permissionEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "allow";
        });
        await BindAsync(client, wire);
        var prompt = Prompt(client);
        var request = await wire.TakeAsync("session/prompt");
        wire.Receive(PermissionRequest);
        await permissionEntered.Task.WaitAsync(TestTimeout);
        var cancel = client.CancelAsync();
        var a = await wire.TakeAsync();
        var b = await wire.TakeAsync();
        var (cancelNotice, permissionResponse) = a.TryGetProperty("method", out _) ? (a, b) : (b, a);
        Assert.Equal("session/cancel", cancelNotice.GetProperty("method").GetString());
        Assert.False(cancelNotice.TryGetProperty("id", out _));
        Assert.Equal("cancelled", permissionResponse.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString());
        Assert.False(cancel.IsCompleted);
        Assert.False(prompt.IsCompleted);
        wire.Reply(request, """{"stopReason":"cancelled"}""");
        await cancel.WaitAsync(TestTimeout);
        Assert.Equal("cancelled", (await prompt.WaitAsync(TestTimeout)).GetProperty("stopReason").GetString());
    }

    [Fact]
    public async Task PromptTokenCancellationForcesTeardownAndWaitsForWorkerExit()
    {
        var wire = new FakeWire { ExitPermission = NewSignal() };
        await using var client = new AcpClient(wire, Workspace, cancelTimeout: TimeSpan.FromMilliseconds(200));
        using var cts = new CancellationTokenSource();
        await BindAsync(client, wire);
        var prompt = Prompt(client, cts.Token);
        await wire.TakeAsync("session/prompt");
        cts.Cancel();
        await wire.TakeAsync("session/cancel");
        await wire.TeardownStarted.Task.WaitAsync(TestTimeout);
        Assert.False(prompt.IsCompleted);
        var cancel = client.CancelAsync();
        Assert.False(cancel.IsCompleted);
        wire.ExitPermission.SetResult();
        await cancel.WaitAsync(TestTimeout);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prompt.WaitAsync(TestTimeout));
        Assert.True(wire.HasExited);
    }

    [Fact]
    public async Task UnexpectedEofDoesNotCompletePromptBeforeWorkerExit()
    {
        var wire = new FakeWire { ExitPermission = NewSignal() };
        await using var client = new AcpClient(wire, Workspace);
        await BindAsync(client, wire);
        var prompt = Prompt(client);
        await wire.TakeAsync("session/prompt");
        wire.EndInput();
        await wire.TeardownStarted.Task.WaitAsync(TestTimeout);
        Assert.False(prompt.IsCompleted);
        wire.ExitPermission.SetResult();
        var failure = await Assert.ThrowsAsync<AcpException>(() => prompt.WaitAsync(TestTimeout));
        Assert.Equal(AcpError.Unavailable, failure.Kind);
        Assert.True(wire.HasExited);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessExitDisconnectsWithPipesOpenEvenIfUpdateCallbackIsStalled(bool stallUpdate)
    {
        var wire = new FakeWire { LeavePipesOpen = true };
        var callbackEntered = NewSignal();
        var releaseCallback = NewSignal();
        await using var client = new AcpClient(wire, Workspace, (_, _) =>
        {
            if (stallUpdate)
            {
                callbackEntered.TrySetResult();
                releaseCallback.Task.GetAwaiter().GetResult();
            }
            return Task.CompletedTask;
        });
        try
        {
            await BindAsync(client, wire);
            var prompt = Prompt(client);
            await wire.TakeAsync("session/prompt");
            if (stallUpdate)
            {
                wire.Receive(Update("last update"));
                await callbackEntered.Task.WaitAsync(TestTimeout);
            }

            wire.ExitWorker();
            var failure = await Assert.ThrowsAsync<AcpException>(() => prompt.WaitAsync(TestTimeout));
            Assert.Equal(AcpError.Unavailable, failure.Kind);
            Assert.Contains("disconnected", failure.Message);
            await client.DisposeAsync().AsTask().WaitAsync(TestTimeout);
            Assert.True(wire.HasExited);
            Assert.False(wire.PipesClosed);
        }
        finally
        {
            releaseCallback.TrySetResult();
            wire.EndInput();
        }
    }

    [Fact]
    public async Task ProcessExitReleasesRequestWithAWriteStillInFlight()
    {
        var wire = new FakeWire { LeavePipesOpen = true, ReleasePromptWrite = NewSignal() };
        await using var client = new AcpClient(wire, Workspace);
        try
        {
            await BindAsync(client, wire);
            var prompt = Prompt(client);
            await wire.TakeAsync("session/prompt");
            wire.ExitWorker();

            var failure = await Assert.ThrowsAsync<AcpException>(() => prompt.WaitAsync(TestTimeout));
            Assert.Equal(AcpError.Unavailable, failure.Kind);
            Assert.False(wire.ReleasePromptWrite.Task.IsCompleted);
            Assert.False(wire.PipesClosed);
        }
        finally
        {
            wire.ReleasePromptWrite.TrySetResult();
            wire.EndInput();
        }
    }

    [Fact]
    public async Task TeardownHasADeadlineEvenWhenTransportDisposalStalls()
    {
        var wire = new FakeWire { ExitPermission = NewSignal() };
        var client = new AcpClient(wire, Workspace, teardownTimeout: TimeSpan.FromMilliseconds(200));
        try
        {
            await BindAsync(client, wire);
            var prompt = Prompt(client);
            await wire.TakeAsync("session/prompt");
            wire.EndInput();
            await wire.TeardownStarted.Task.WaitAsync(TestTimeout);

            var failure = await Assert.ThrowsAsync<AcpException>(() => prompt.WaitAsync(TestTimeout));
            Assert.Equal(AcpError.Unavailable, failure.Kind);
            Assert.Contains("teardown timed out", failure.Message);
            await Assert.ThrowsAsync<AcpException>(() => client.DisposeAsync().AsTask().WaitAsync(TestTimeout));
        }
        finally { wire.ExitPermission.TrySetResult(); }
    }

    [Fact]
    public async Task AuthenticationErrorUsesStaticMessage()
    {
        var wire = new FakeWire();
        await using var client = new AcpClient(wire, Workspace);
        await InitializeAsync(client, wire);
        var newSession = client.NewSessionAsync();
        var request = await wire.TakeAsync("session/new");
        wire.Receive($$$"""{"jsonrpc":"2.0","id":{{{request.GetProperty("id").GetInt32()}}},"error":{"code":-32000,"message":"opaque payload","data":{"private":"opaque payload"} } }""");
        var failure = await Assert.ThrowsAsync<AcpException>(() => newSession.WaitAsync(TestTimeout));
        Assert.Equal(AcpError.AuthenticationRequired, failure.Kind);
        Assert.DoesNotContain("opaque payload", failure.ToString());
    }

    [Fact]
    public void InvalidExplicitPathDoesNotFallBack()
    {
        Assert.Null(AcpExecutable.Resolve("agy"));
        Assert.Null(AcpExecutable.Resolve(Path.Combine(Workspace, $"missing-{Guid.NewGuid():N}", "agy.exe")));
    }

    private static Task<JsonElement> Prompt(AcpClient client, CancellationToken ct = default) =>
        client.PromptAsync("s", Parse("""[{"type":"text","text":"fake test prompt"}]"""), ct);

    private static async Task InitializeAsync(AcpClient client, FakeWire wire)
    {
        var initializing = client.InitializeAsync();
        var request = await wire.TakeAsync("initialize");
        Assert.Empty(request.GetProperty("params").GetProperty("clientCapabilities").EnumerateObject());
        wire.Reply(request, """{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"promptCapabilities":{"image":true,"embeddedContext":true}}}""");
        var result = await initializing.WaitAsync(TestTimeout);
        Assert.True(result.GetProperty("agentCapabilities").GetProperty("promptCapabilities").GetProperty("image").GetBoolean());
    }

    private static async Task BindAsync(AcpClient client, FakeWire wire)
    {
        await InitializeAsync(client, wire);
        var start = client.NewSessionAsync();
        var request = await wire.TakeAsync("session/new");
        wire.Reply(request, """{"sessionId":"s","modes":{"currentModeId":"default","availableModes":[{"id":"default"}]}}""");
        await start.WaitAsync(TestTimeout);
    }

    private static string Update(string text, string sessionId = "s") =>
        $$$"""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"{{{sessionId}}}","update":{"sessionUpdate":"agent_message_chunk","text":"{{{text}}}"} } }""";

    private const string PermissionRequest = """
        {"jsonrpc":"2.0","id":"permission","method":"session/request_permission","params":{"sessionId":"s","toolCall":{"toolCallId":"t"},"options":[{"optionId":"allow","kind":"allow_once"},{"optionId":"deny","kind":"reject_once"}]}}
        """;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class FakeWire : IAcpTransport
    {
        private readonly Channel<string> _incoming = Channel.CreateUnbounded<string>();
        private readonly Channel<JsonElement> _outgoing = Channel.CreateUnbounded<JsonElement>();
        private readonly TaskCompletionSource _processExited = NewSignal();
        public Task ProcessExited => _processExited.Task;
        public TaskCompletionSource TeardownStarted { get; } = NewSignal();
        public TaskCompletionSource? ExitPermission { get; init; }
        public TaskCompletionSource? ReleasePromptWrite { get; init; }
        public bool LeavePipesOpen { get; init; }
        public bool PipesClosed => _incoming.Reader.Completion.IsCompleted;
        public bool HasExited => ProcessExited.IsCompletedSuccessfully;

        public void ExitWorker() => _processExited.TrySetResult();
        public void Receive(string line) => Assert.True(_incoming.Writer.TryWrite(line));
        public void EndInput() => _incoming.Writer.TryComplete();

        public void Reply(JsonElement request, string result) =>
            Receive($$$"""{"jsonrpc":"2.0","id":{{{request.GetProperty("id").GetInt32()}}},"result":{{{result}}}}""");

        public async Task<JsonElement> TakeAsync(string? method = null)
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            var message = await _outgoing.Reader.ReadAsync(timeout.Token);
            if (method is not null) Assert.Equal(method, message.GetProperty("method").GetString());
            return message;
        }

        public async ValueTask<string?> ReadAsync(CancellationToken ct) =>
            await _incoming.Reader.WaitToReadAsync(ct) && _incoming.Reader.TryRead(out var line) ? line : null;

        public async Task SendAsync(JsonObject message, CancellationToken ct)
        {
            await _outgoing.Writer.WriteAsync(Parse(message.ToJsonString()), ct);
            if (ReleasePromptWrite is not null && message["method"]?.GetValue<string>() == "session/prompt")
                await ReleasePromptWrite.Task;
        }

        public async ValueTask DisposeAsync()
        {
            TeardownStarted.SetResult();
            if (ExitPermission is not null) await ExitPermission.Task.WaitAsync(TestTimeout);
            ExitWorker();
            if (!LeavePipesOpen) EndInput();
            _outgoing.Writer.TryComplete();
        }
    }
}
