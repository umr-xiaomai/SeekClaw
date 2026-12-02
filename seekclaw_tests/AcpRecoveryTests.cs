using System.Text.Json.Nodes;
using SeekClaw.Runtime.Acp;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests
{
    [Theory]
    [InlineData("cancelled", true)]
    [InlineData("cancelled", true, true)]
    [InlineData("error", false)]
    [InlineData("timeout", false)]
    public async Task AcpRouting_InterruptedTurnKeepsBindingAndOnlyResumesVerifiedReplay(string outcome, bool verifyReplay, bool replayChangesAfterPreview = false)
    {
        var first = new RoutingWorker(false, false, complete: true, canResume: true);
        var interrupted = new RoutingWorker(false, false, canResume: true);
        var chunks = verifyReplay
            ? new[] { "user:first question", "assistant:partial answer", "user:interrupted ", "user:question", "assistant:partial ", "assistant:answer" }
            : outcome == "timeout" ? [] : new[] { "user:first question", "assistant:partial answer", "user:interrupted question", "assistant:remote-only answer" };
        var probe = new RoutingWorker(false, false, canResume: true, replayChunks: chunks);
        var next = new RoutingWorker(false, false, complete: true, canResume: true, replayChunks: replayChangesAfterPreview ? [] : chunks);
        var migration = new RoutingWorker(false, false, complete: true);
        var workers = new Queue<RoutingWorker>([first, interrupted, probe, next]);
        if (replayChangesAfterPreview) workers.Enqueue(new RoutingWorker(false, false, replayChunks: []));
        workers.Enqueue(migration);
        var connection = await StartAcpRecoveryAsync(workers);
        var workspace = _runtime!.Workspace;
        var store = (SessionStore)_runtime.Sessions;
        var session = store.Create(workspace);
        var previewParams = new JsonObject { ["sessionId"] = session.Header.Id };
        Assert.True(AcpEvent(await SendRecoveryChatAsync(connection, 2, session, "first question"), 2, "done"));
        session = store.Load(workspace, session.Header.Id)!;
        var confirmed = store.ReadAcpBinding(session)!;
        Assert.NotNull(confirmed.ReplayDigest);
        if (outcome == "timeout") _server!.AcpPromptTimeout = TimeSpan.FromSeconds(2);
        await connection.SendAsync(3, "chat", AcpTitleChat(session, "interrupted question"));
        await connection.ReadUntilAsync(frame => AcpEvent(frame, 3, "delta"));
        Assert.Contains("session/resume", interrupted.Calls);
        Assert.Equal(confirmed, store.ReadAcpBinding(session));
        Assert.Equal("pending", store.ReadAcpResumeState(session).Interrupted!.Status);
        if (outcome == "error") interrupted.Exit();
        if (outcome == "cancelled")
            await connection.SendAsync(4, "agent.cancel", new() { ["requestId"] = 3, ["clientSurface"] = "desktop" });
        var terminal = await ReadRecoveryChatAsync(connection, 3);
        Assert.Equal(outcome == "cancelled" ? "cancelled" : "error", terminal["event"]!.GetValue<string>());
        session = store.Load(workspace, session.Header.Id)!;
        var recovery = store.ReadAcpResumeState(session);
        Assert.Equal(confirmed, recovery.Binding);
        Assert.Equal(outcome, recovery.Interrupted!.Status);
        Assert.Equal(4, session.Messages.Count);
        Assert.Equal(session.MessageIds[^2], recovery.Interrupted.UserMessageId);
        Assert.Equal(session.MessageIds[^1], recovery.Interrupted.PartialMessageId);
        _server!.AcpPromptTimeout = TimeSpan.FromSeconds(10);

        var preview = ParseData(await AcpRequest(connection, 5, "acp.historyPreview", previewParams));
        Assert.Equal(!verifyReplay, preview["required"]!.GetValue<bool>());
        Assert.Equal(new[] { "initialize", "session/load" }, probe.Calls);
        var reuseBinding = verifyReplay && !replayChangesAfterPreview;
        if (!reuseBinding)
        {
            var rejected = await SendRecoveryChatAsync(connection, 6, session, "continue");
            AssertHistoryConfirmation(rejected);
            Assert.DoesNotContain("session/prompt", next.Calls);
            Assert.Equal(4, store.Load(workspace, session.Header.Id)!.Messages.Count);
            if (replayChangesAfterPreview)
                preview = ParseData(await AcpRequest(connection, 8, "acp.historyPreview", previewParams));
            Assert.Contains("Interrupted local turn", preview["text"]!.GetValue<string>());
        }
        var done = await SendRecoveryChatAsync(connection, 7, session, "continue", preview["revision"]?.GetValue<string>());
        Assert.True(AcpEvent(done, 7, "done"), done.ToJsonString());
        var sent = reuseBinding ? next : migration;
        Assert.Equal(1, sent.Calls.Count(call => call == "session/prompt"));
        Assert.Contains(reuseBinding ? "session/load" : "session/new", sent.Calls);
        Assert.DoesNotContain("session/resume", sent.Calls);
        Assert.Equal("continue", sent.Prompt![^1]!["text"]!.GetValue<string>());
        if (reuseBinding) Assert.Single(sent.Prompt);
        else Assert.Equal(preview["text"]!.GetValue<string>(), sent.Prompt[0]!["text"]!.GetValue<string>());
        var final = store.Load(workspace, session.Header.Id)!;
        Assert.Equal(6, final.Messages.Count);
        Assert.Null(store.ReadAcpResumeState(final).Interrupted);
    }

    [Fact]
    public async Task AcpRouting_TruncatingPendingTurnStillRequiresMigrationConsent()
    {
        var worker = new RoutingWorker(false, false, complete: true);
        var connection = await StartAcpRecoveryAsync(new Queue<RoutingWorker>([worker]));
        var workspace = _runtime!.Workspace;
        var store = (SessionStore)_runtime.Sessions;
        var session = store.Create(workspace);
        store.Append(session, ChatMessage.User("first question"));
        store.CompleteAcpTurn(session, ChatMessage.Assistant("first answer"), "remote", workspace.WorkingDirectory);
        var binding = store.ReadAcpBinding(session);
        store.BeginAcpTurn(session, ChatMessage.User("removed question"), "remote", workspace.WorkingDirectory, "digest");
        store.Truncate(workspace, session.Header.Id, 2);
        session = store.Load(workspace, session.Header.Id)!;
        Assert.Equal(binding, store.ReadAcpBinding(session));
        Assert.Equal("pending", store.ReadAcpResumeState(session).Interrupted!.Status);
        var preview = ParseData(await AcpRequest(connection, 2, "acp.historyPreview", new() { ["sessionId"] = session.Header.Id }));
        Assert.True(preview["required"]!.GetValue<bool>());
        Assert.DoesNotContain("removed question", preview["text"]!.GetValue<string>());
        AssertHistoryConfirmation(await SendRecoveryChatAsync(connection, 3, session, "next question"));
        Assert.Empty(worker.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcpRouting_InvalidBindingRequiresConsentBeforeAppendingOrCreatingRemoteSession(bool resume)
    {
        var expired = new RoutingWorker(false, false, canResume: resume, restoreError: -32002);
        var migrated = new RoutingWorker(false, false, complete: true);
        var workers = new Queue<RoutingWorker>([expired, migrated]);
        var connection = await StartAcpRecoveryAsync(workers);
        var workspace = _runtime!.Workspace;
        var store = (SessionStore)_runtime.Sessions;
        var session = store.Create(workspace);
        store.Append(session, ChatMessage.User("completed question"));
        store.CompleteAcpTurn(session, ChatMessage.Assistant("completed answer"), "remote", workspace.WorkingDirectory);
        var binding = store.ReadAcpBinding(session)!;
        var previewParams = new JsonObject { ["sessionId"] = session.Header.Id };
        Assert.False(ParseData(await AcpRequest(connection, 2, "acp.historyPreview", previewParams))["required"]!.GetValue<bool>());
        AssertHistoryConfirmation(await SendRecoveryChatAsync(connection, 3, session, "draft"));
        Assert.Equal(new[] { "initialize", resume ? "session/resume" : "session/load" }, expired.Calls);
        var saved = store.Load(workspace, session.Header.Id)!;
        Assert.Equal(2, saved.Messages.Count);
        Assert.Equal(binding, store.ReadAcpBinding(saved));
        Assert.True(store.ReadAcpResumeState(saved).BindingUnavailable);
        var preview = ParseData(await AcpRequest(connection, 4, "acp.historyPreview", previewParams));
        Assert.Contains("completed answer", preview["text"]!.GetValue<string>());
        AssertHistoryConfirmation(await SendRecoveryChatAsync(connection, 5, session, "draft", "old revision"));
        Assert.Empty(migrated.Calls);
        Assert.Equal(2, store.Load(workspace, session.Header.Id)!.Messages.Count);
        Assert.True(AcpEvent(await SendRecoveryChatAsync(connection, 6, session, "draft", preview["revision"]!.GetValue<string>()), 6, "done"));
        Assert.Equal(1, migrated.Calls.Count(call => call == "session/prompt"));
        Assert.Equal(4, store.Load(workspace, session.Header.Id)!.Messages.Count);
    }

    [Fact]
    public async Task AcpRouting_TransportFailureLeavesLegacyBindingAvailableForRetry()
    {
        var failed = new RoutingWorker(false, false, dropOnRestore: true);
        var restored = new RoutingWorker(false, false, complete: true);
        var connection = await StartAcpRecoveryAsync(new Queue<RoutingWorker>([failed, restored]));
        var workspace = _runtime!.Workspace;
        var store = (SessionStore)_runtime.Sessions;
        var session = store.Create(workspace);
        store.Append(session, ChatMessage.User("legacy question"));
        store.CompleteAcpTurn(session, ChatMessage.Assistant("legacy answer"), "remote", workspace.WorkingDirectory);
        var error = await SendRecoveryChatAsync(connection, 2, session, "try again");
        Assert.True(AcpEvent(error, 2, "error"));
        Assert.Null(error["details"]?["code"]);
        Assert.False(store.ReadAcpResumeState(session).BindingUnavailable);
        Assert.Equal(2, store.Load(workspace, session.Header.Id)!.Messages.Count);
        Assert.True(AcpEvent(await SendRecoveryChatAsync(connection, 3, session, "try again"), 3, "done"));
        Assert.Equal("remote", restored.LoadedSession);
        Assert.DoesNotContain("session/new", restored.Calls);
        Assert.Single(restored.Prompt!);
    }

    [Fact]
    public async Task AcpRouting_HistorySelectionIncludesCheckpointAndBothSidesWithinBudget()
    {
        var worker = new RoutingWorker(false, false, complete: true);
        var connection = await StartAcpRecoveryAsync(new Queue<RoutingWorker>([worker]));
        var workspace = _runtime!.Workspace;
        var store = (SessionStore)_runtime.Sessions;
        var session = store.Create(workspace);
        for (var i = 0; i < 12; i++)
        {
            store.Append(session, ChatMessage.User($"question {i}\n" + new string('x', 7_000), null, startsTurn: true));
            store.Append(session, ChatMessage.Assistant($"reply {i}\n" + new string('y', 7_000)));
        }
        Assert.True(store.TrySaveContextCheckpoint(session, 18, session.Messages[17], "summary anchor"));
        var previewParams = new JsonObject { ["sessionId"] = session.Header.Id };
        var before = ParseData(await AcpRequest(connection, 2, "acp.historyPreview", previewParams));
        Assert.DoesNotContain("question 8", before["text"]!.GetValue<string>());
        Assert.Contains(before["options"]!.AsArray(), item => item!["messageId"]!.GetValue<long>() == session.MessageIds[0]);
        var ids = new JsonArray(JsonValue.Create(session.MessageIds[0]));
        previewParams["acpHistoryMessageIds"] = ids;
        var selected = ParseData(await AcpRequest(connection, 3, "acp.historyPreview", previewParams));
        var text = selected["text"]!.GetValue<string>();
        Assert.InRange(text.Length, 1, 24_000);
        Assert.Contains("summary anchor", text);
        Assert.Contains("Selected SeekClaw turn", text);
        Assert.Contains("User: question 0\n", text);
        Assert.Contains("Assistant: reply 0\n", text);
        Assert.Contains("User: question 11\n", text);
        Assert.Contains("Assistant: reply 11\n", text);
        AssertHistoryConfirmation(await SendRecoveryChatAsync(connection, 4, session, "send", selected["revision"]!.GetValue<string>()));
        Assert.Empty(worker.Calls);
        Assert.True(AcpEvent(await SendRecoveryChatAsync(connection, 5, session, "send", selected["revision"]!.GetValue<string>(), ids), 5, "done"));
        Assert.Equal(text, worker.Prompt![0]!["text"]!.GetValue<string>());
    }

    private async Task<TestConnection> StartAcpRecoveryAsync(Queue<RoutingWorker> workers)
    {
        var connection = await StartServerAsync((_, _, _, _) => throw new InvalidOperationException("Unexpected native call"));
        _server!.AcpProbeOverride = (_, _) => Task.FromResult<(string?, string?)>((Path.Combine(_tempDir, "fake-agy"), "1.5.20"));
        _server.AcpClientOverride = (_, cwd, update, approval) => new AcpClient(workers.Dequeue(), cwd, update, approval, TimeSpan.FromMilliseconds(100));
        Assert.Equal("result", (await AcpRequest(connection, 1, "acp.update", new() { ["enabled"] = true }))["event"]!.GetValue<string>());
        return connection;
    }

    private static async Task<JsonObject> SendRecoveryChatAsync(TestConnection connection, int id, AgentSession session,
        string message, string? revision = null, JsonArray? selected = null)
    {
        var parameters = AcpTitleChat(session, message);
        if (revision is not null) parameters["acpHistoryRevision"] = revision;
        if (selected is not null) parameters["acpHistoryMessageIds"] = selected.DeepClone();
        await connection.SendAsync(id, "chat", parameters);
        return await ReadRecoveryChatAsync(connection, id);
    }

    private static Task<JsonObject> ReadRecoveryChatAsync(TestConnection connection, int id) =>
        connection.ReadUntilAsync(frame => AcpEvent(frame, id, "done") || AcpEvent(frame, id, "error") || AcpEvent(frame, id, "cancelled"));

    private static void AssertHistoryConfirmation(JsonObject frame)
    {
        Assert.Equal("error", frame["event"]!.GetValue<string>());
        Assert.Equal("acp_history_confirmation_required", frame["details"]?["code"]?.GetValue<string>());
    }
}
