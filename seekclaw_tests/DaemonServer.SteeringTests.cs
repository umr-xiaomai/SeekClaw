using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingUltraChatCanWakeFromLongWaitOrCancel(bool cancel)
    {
        var providers = new StubTitleProviders(new LlmCompletion
        {
            FinishReason = "tool_calls",
            ToolCalls = [new ToolCallRequest("wait", "ultra_wait", """{"duration_ms":43200000,"reason":"Monitor a job"}""")],
        }, followUp: new LlmCompletion { Text = "Received.", FinishReason = "stop" });
        providers.ReleaseTurn.TrySetResult();
        providers.ReleaseTitle.TrySetResult();
        var owner = await StartServerAsync(null, providers: providers);
        var sessionId = _runtime!.Sessions.Create(_runtime.Workspace).Header.Id;
        var turnId = Guid.NewGuid().ToString("D");
        await owner.SendAsync(1, "chat", new JsonObject
        {
            ["message"] = "Monitor a job", ["sessionId"] = sessionId, ["clientTurnId"] = turnId,
            ["reasoningLevel"] = "ultra", ["clientSurface"] = "desktop", ["keepRunning"] = true,
        });
        var start = await owner.ReadUntilAsync(row => (string?)row["event"] is "tool_start" or "error" or "done");
        Assert.Equal("wait", (string?)start["details"]?["callId"]);
        var request = await providers.TurnRequest.Task;
        Assert.Equal(ReasoningLevel.Ultra, request.ReasoningLevel);
        Assert.Contains(request.Tools, tool => tool.Name == "ultra_wait");
        const string guidance = "Stop monitoring and reply now.";
        if (cancel)
            await owner.SendAsync(2, "agent.cancel", new JsonObject { ["requestId"] = 1 });
        else
        {
            var observer = await ConnectServerAsync(_server!);
            Assert.Equal("accepted", await SteerReplyAsync(observer, sessionId, turnId, Guid.NewGuid().ToString("D"), guidance));
        }
        var terminal = await owner.ReadUntilAsync(row => (long?)row["id"] == 1 && (string?)row["event"] is "done" or "cancelled" or "error");
        Assert.Equal(cancel ? "cancelled" : "done", (string?)terminal["event"]);
        var stored = _runtime.Sessions.Load(_runtime.Workspace, sessionId)!;
        var output = Assert.Single(stored.Messages, message => message.ToolCallId == "wait");
        Assert.Equal(!cancel, output.ToolSuccess);
        if (!cancel)
        {
            Assert.Equal(guidance, stored.Messages[stored.Messages.IndexOf(output) + 1].Text);
            Assert.Equal("Received.", stored.Messages[^1].Text);
        }
    }

    [Fact]
    public async Task SteerReceipt_ConcurrentSubmissionsAreConsumedOnce()
    {
        var providers = new StubTitleProviders(new LlmCompletion { Text = "reply" });
        providers.ReleaseTitle.TrySetResult();
        var owner = await StartServerAsync(null, providers: providers);
        var first = await ConnectServerAsync(_server!);
        var second = await ConnectServerAsync(_server!);
        var session = _runtime!.Sessions.Create(_runtime.Workspace);
        var turnId = Guid.NewGuid().ToString("D");
        var steerId = Guid.NewGuid().ToString("D");
        var rejectedId = Guid.NewGuid().ToString("D");
        const string guidance = "Consider the retry boundary.";

        await owner.SendAsync(1, "chat", new JsonObject
        {
            ["sessionId"] = session.Header.Id, ["clientTurnId"] = turnId, ["message"] = "Start"
        });
        await providers.TurnRequest.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var firstAck = SteerReplyAsync(first, session.Header.Id, turnId, steerId, guidance);
        var secondAck = SteerReplyAsync(second, session.Header.Id, turnId, steerId, guidance);
        Assert.Equal(new[] { "accepted", "accepted" }, await Task.WhenAll(firstAck, secondAck));

        Assert.Equal("notAccepted", await SteerReplyAsync(second, session.Header.Id, turnId, rejectedId));
        Assert.Equal("notAccepted", await SteerReplyAsync(first, session.Header.Id, turnId, rejectedId, "Late"));
        providers.ReleaseTurn.TrySetResult();
        await owner.ReadUntilAsync(row => row["event"]?.GetValue<string>() == "done");
        var stored = _runtime.Sessions.Load(_runtime.Workspace, session.Header.Id)!;
        Assert.Single(stored.Messages, message => message.Text == guidance);
        Assert.DoesNotContain(stored.Messages, message => message.Text == "Late");
        Assert.Equal("accepted", await SteerReplyAsync(second, session.Header.Id, turnId, steerId));
    }

    [Fact]
    public async Task SteerReceipt_ReconnectAndRestartConfirmWithoutResending()
    {
        var workspace = CreateWorkspace("steering-reconnect");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await StartServerAsync(async (_, _, _, ct) =>
        {
            started.TrySetResult();
            await finish.Task.WaitAsync(ct);
            return new AgentTurnResult("reply", false, null);
        }, workspace);
        var sessionId = _runtime!.Sessions.Create(_runtime.Workspace).Header.Id;
        var turnId = Guid.NewGuid().ToString("D");
        var steerId = Guid.NewGuid().ToString("D");
        var beforeAdmission = Guid.NewGuid().ToString("D");
        Assert.Equal("notAccepted", await SteerReplyAsync(first, sessionId, turnId, beforeAdmission));
        await first.SendAsync(1, "chat", new JsonObject
        {
            ["sessionId"] = sessionId, ["clientTurnId"] = turnId, ["message"] = "Start", ["keepRunning"] = true,
            ["clientSurface"] = "desktop"
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("notAccepted", await SteerReplyAsync(first, sessionId, turnId, beforeAdmission, "Too late"));
        await first.SendAsync(2, "agent.steer", SteerParameters(sessionId, turnId, steerId, "Guidance"));
        // Wait for admission to finish, then discard the original ACK.
        await first.ReadUntilAsync(row => row["id"]?.GetValue<long>() == 2);
        await first.DisposeAsync();

        var observer = await ConnectServerAsync(_server!);
        Assert.Equal("accepted", await SteerReplyAsync(observer, sessionId, turnId, steerId));
        finish.TrySetResult();
        await _server!.DisposeAsync();
        _asyncDisposables.Remove(_server);
        await _runtime.DisposeAsync();

        var restarted = await StartServerAsync((_, _, _, _) => throw new InvalidOperationException("Unexpected replay"), workspace);
        Assert.Equal("accepted", await SteerReplyAsync(restarted, sessionId, turnId, steerId));
        Assert.Equal("notAccepted", await SteerReplyAsync(restarted, sessionId, turnId, beforeAdmission));
        var otherId = _runtime!.Sessions.Create(_runtime.Workspace).Header.Id;
        Assert.Equal("notAccepted", await SteerReplyAsync(restarted, otherId, turnId, steerId));
        _runtime.Sessions.Delete(_runtime.Workspace, sessionId);
        Assert.Equal("unknown", await SteerReplyAsync(restarted, sessionId, turnId, steerId));
    }

    private static JsonObject SteerParameters(string sessionId, string turnId, string steerId, string? text)
    {
        var parameters = new JsonObject { ["sessionId"] = sessionId, ["clientTurnId"] = turnId, ["steerId"] = steerId };
        if (text is null) parameters["statusOnly"] = true;
        else parameters["message"] = text;
        return parameters;
    }

    private static async Task<string> SteerReplyAsync(TestConnection client, string sessionId, string turnId, string steerId,
        string? text = null)
    {
        const long id = 71;
        await client.SendAsync(id, "agent.steer", SteerParameters(sessionId, turnId, steerId, text));
        var reply = await client.ReadUntilAsync(row => row["id"]?.GetValue<long>() == id);
        Assert.Equal("result", reply["event"]!.GetValue<string>());
        return reply["data"]!.GetValue<string>();
    }
}
