using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests
{
    [Fact]
    public async Task TurnReceipt_RejectsDuplicatesAcrossConnectionsAndSurvivesCompletion()
    {
        var calls = 0;
        var first = await StartServerAsync((_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new AgentTurnResult("reply", false, null));
        });
        var session = _runtime!.Sessions.Create(_runtime.Workspace);
        var other = _runtime.Sessions.Create(_runtime.Workspace);
        var clientId = Guid.NewGuid().ToString("D");
        JsonObject Send() => new() { ["message"] = "one", ["sessionId"] = session.Header.Id, ["clientTurnId"] = clientId };
        await first.SendAsync(1, "chat", Send());
        await first.ReadUntilAsync(row => row["event"]?.GetValue<string>() == "done");
        var second = await ConnectServerAsync(_server!);
        var previousLevel = _runtime.Sessions.Load(_runtime.Workspace, session.Header.Id)!.Header.ReasoningLevel;
        var replay = Send();
        replay["reasoningLevel"] = previousLevel == ReasoningLevel.High ? "low" : "high";
        await second.SendAsync(1, "chat", replay);
        var duplicate = await second.ReadUntilAsync(row => row["id"]?.GetValue<long>() == 1);
        Assert.Equal("error", duplicate["event"]!.GetValue<string>());
        Assert.Contains("already", duplicate["data"]!.GetValue<string>());
        Assert.Equal(1, calls);
        Assert.Equal(previousLevel, _runtime.Sessions.Load(_runtime.Workspace, session.Header.Id)!.Header.ReasoningLevel);
        Assert.Equal("done", (await GetTurnStatusAsync(second, clientId, session.Header.Id))["status"]!.GetValue<string>());
        Assert.Equal("unknown", (await GetTurnStatusAsync(second, clientId, other.Header.Id))["status"]!.GetValue<string>());
        _runtime.Sessions.Delete(_runtime.Workspace, session.Header.Id);
        Assert.Equal("unknown", (await GetTurnStatusAsync(second, clientId, session.Header.Id))["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task TurnReceipt_DefaultDisconnectCancelsEvenWhenTheRequestHasAnId()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await StartServerAsync(async (_, _, _, ct) =>
        {
            using var registration = ct.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        });
        var second = await ConnectServerAsync(_server!);
        var sessionId = _runtime!.Sessions.Create(_runtime.Workspace).Header.Id;
        var clientId = Guid.NewGuid().ToString("D");
        await first.SendAsync(12, "chat", new JsonObject
        {
            ["message"] = "one", ["sessionId"] = sessionId, ["clientTurnId"] = clientId, ["clientSurface"] = "desktop"
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await first.DisposeAsync();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("cancelled", (await GetTurnStatusAsync(second, clientId, sessionId))["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task TurnReceipt_AfterRestartDistinguishesPausedAndInterruptedWithoutResubmission()
    {
        var workspace = CreateWorkspace("reopened");
        var first = await StartServerAsync((owner, _, text, _) =>
        {
            _runtime!.Sessions.Append(owner, ChatMessage.User(text, images: null, startsTurn: true));
            return Task.FromResult(new AgentTurnResult("partial", false, null) { Paused = true, StopReason = "step_limit" });
        }, workspace);
        var session = _runtime!.Sessions.Create(_runtime.Workspace);
        var pausedId = Guid.NewGuid().ToString("D");
        var interruptedId = Guid.NewGuid().ToString("D");
        await first.SendAsync(2, "chat", new JsonObject
        {
            ["message"] = "pause", ["sessionId"] = session.Header.Id, ["clientTurnId"] = pausedId
        });
        await first.ReadUntilAsync(row => row["event"]?.GetValue<string>() == "done");
        await first.DisposeAsync();
        await _server!.DisposeAsync();
        _asyncDisposables.Remove(_server);
        // An abruptly terminated process could only have written the admission receipt.
        using (var db = _runtime.Database.OpenConnection())
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO turn_receipts (scope, session_id, client_turn_id, status)
                VALUES ($scope, $session, $id, 'running')
                """;
            command.Parameters.AddWithValue("$scope", session.Scope);
            command.Parameters.AddWithValue("$session", session.Header.Id);
            command.Parameters.AddWithValue("$id", interruptedId);
            command.ExecuteNonQuery();
        }
        await _runtime.DisposeAsync();
        var calls = 0;
        var second = await StartServerAsync((_, _, _, _) =>
        {
            calls++;
            return Task.FromResult(new AgentTurnResult("unexpected", false, null));
        }, workspace);
        var paused = await GetTurnStatusAsync(second, pausedId, session.Header.Id);
        var interrupted = await GetTurnStatusAsync(second, interruptedId, session.Header.Id);
        Assert.Equal("paused", paused["status"]!.GetValue<string>());
        Assert.True(paused["inputStored"]!.GetValue<bool>());
        Assert.Equal("interrupted", interrupted["status"]!.GetValue<string>());
        Assert.False(interrupted["inputStored"]!.GetValue<bool>());
        await second.SendAsync(3, "chat", new JsonObject
        {
            ["message"] = "duplicate", ["sessionId"] = session.Header.Id, ["clientTurnId"] = interruptedId
        });
        var duplicate = await second.ReadUntilAsync(row => row["id"]?.GetValue<long>() == 3);
        Assert.Equal("error", duplicate["event"]!.GetValue<string>());
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task TurnReceipt_RecoversLiveOutputAfterDisconnectAndAllowsScopedCancellation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await StartServerAsync(async (_, _, _, ct) =>
        {
            _runtime!.Events.Publish(new AssistantTextDeltaEvent("partial"));
            _runtime.Events.Publish(new AssistantStreamResetEvent("model", 3, 0));
            _runtime.Events.Publish(new AssistantTextDeltaEvent(" two"));
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { if (ct.IsCancellationRequested) cancelled.TrySetResult(); }
            throw new InvalidOperationException();
        });
        var sessionId = _runtime!.Sessions.Create(_runtime.Workspace).Header.Id;
        var clientId = Guid.NewGuid().ToString("D");
        var second = await ConnectServerAsync(_server!);
        await first.SendAsync(1, "chat", new JsonObject
        {
            ["message"] = "one", ["sessionId"] = sessionId, ["clientTurnId"] = clientId,
            ["clientSurface"] = "desktop", ["keepRunning"] = true,
        });
        await first.ReadUntilAsync(row => row["data"]?.GetValue<string>() == " two");
        var disconnect = first.DisposeAsync().AsTask();
        var live = await GetTurnStatusAsync(second, clientId, sessionId);
        Assert.Equal("running", live["status"]!.GetValue<string>());
        Assert.True(live["background"]!.GetValue<bool>());
        Assert.Equal("part two", live["text"]!.GetValue<string>());
        var unchanged = await GetTurnStatusAsync(second, clientId, sessionId, live["revision"]!.GetValue<long>());
        Assert.False(unchanged.ContainsKey("text"));
        await second.SendAsync(2, "agent.cancel", new JsonObject
        {
            ["sessionId"] = sessionId, ["clientTurnId"] = Guid.NewGuid().ToString("D"),
        });
        var unrelated = await second.ReadUntilAsync(row => row["id"]?.GetValue<long>() == 2);
        Assert.Equal("no active turn", unrelated["data"]!.GetValue<string>());
        Assert.False(cancelled.Task.IsCompleted);
        await second.SendAsync(3, "agent.cancel", new JsonObject { ["sessionId"] = sessionId, ["clientTurnId"] = clientId });
        await cancelled.Task.WaitAsync(timeout.Token);
        await disconnect.WaitAsync(timeout.Token);
        Assert.Equal("cancelled", (await GetTurnStatusAsync(second, clientId, sessionId))["status"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("lan", true)]
    [InlineData("desktop", false)]
    public async Task TurnReceipt_RejectsUnsupportedBackgroundExecution(string surface, bool withId)
    {
        var calls = 0;
        var client = await StartServerAsync((_, _, _, _) =>
        {
            calls++;
            return Task.FromResult(new AgentTurnResult("reply", false, null));
        });
        var request = new JsonObject
        {
            ["message"] = "one", ["sessionId"] = _runtime!.Sessions.Create(_runtime.Workspace).Header.Id,
            ["clientSurface"] = surface, ["keepRunning"] = true,
        };
        if (withId) request["clientTurnId"] = Guid.NewGuid().ToString("D");
        await client.SendAsync(17, "chat", request);
        var reply = await client.ReadUntilAsync(row => row["id"]?.GetValue<long>() == 17);
        Assert.Equal("error", reply["event"]!.GetValue<string>());
        Assert.Equal(0, calls);
    }

    private static async Task<JsonObject> GetTurnStatusAsync(TestConnection client, string clientId, string sessionId,
        long? revision = null)
    {
        await client.SendAsync(42, "agent.turnStatus", new JsonObject
        {
            ["clientTurnId"] = clientId, ["sessionId"] = sessionId, ["revision"] = revision,
        });
        var reply = await client.ReadUntilAsync(row => row["id"]?.GetValue<long>() == 42);
        Assert.Equal("result", reply["event"]!.GetValue<string>());
        return JsonNode.Parse(reply["data"]!.GetValue<string>())!.AsObject();
    }
}
