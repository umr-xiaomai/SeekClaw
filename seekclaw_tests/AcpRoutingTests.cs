using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using SeekClaw.Runtime.Acp;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Tools;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests
{
    [Fact]
    public async Task AcpRouting_OptInProbeAndSwitchDrainNativePostEffects()
    {
        var maintenance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = await StartServerAsync((_, _, _, _) =>
            Task.FromResult(new AgentTurnResult("native", false, null, maintenance.Task)));
        var binary = Path.Combine(_tempDir, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
        var versionChecks = 0;
        _server!.AcpProbeOverride = (path, _) =>
        {
            Interlocked.Increment(ref versionChecks);
            return Task.FromResult<(string?, string?)>((binary, path == binary ? "1.5.20" : null));
        };
        try
        {
            var status = ParseData(await AcpRequest(connection, 1, "acp.status"));
            Assert.False(status["enabled"]!.GetValue<bool>());
            Assert.Equal(0, versionChecks);

            var temporary = ParseData(await AcpRequest(connection, 2, "acp.probe", new() { ["executablePath"] = binary }));
            Assert.Null(temporary["executablePath"]);
            Assert.Equal(binary, temporary["resolvedExecutablePath"]!.GetValue<string>());
            Assert.Equal("error", (await AcpRequest(connection, 3, "acp.update", new() { ["enabled"] = true }))["event"]!.GetValue<string>());
            Assert.False(_runtime!.BackendGate.ReadSettings().Enabled);

            await connection.SendAsync(4, "chat", new() { ["message"] = "native" });
            Assert.Equal("done", (await connection.ReadUntilAsync(item => AcpEvent(item, 4, "done")))["event"]!.GetValue<string>());
            await connection.SendAsync(5, "acp.update", new() { ["enabled"] = true, ["executablePath"] = binary });
            await connection.ReadUntilAsync(item => AcpEvent(item, 0, "acp.changed") && item["details"]?["switching"]?.GetValue<bool>() == true);
            Assert.False(_runtime.BackendGate.ReadSettings().Enabled);
            Assert.Equal("error", (await AcpRequest(connection, 6, "chat", new() { ["message"] = "during switch" }))["event"]!.GetValue<string>());
            maintenance.TrySetResult();
            Assert.True(ParseData(await connection.ReadUntilAsync(item => AcpEvent(item, 5, "result")))["enabled"]!.GetValue<bool>());
            Assert.Equal("error", (await AcpRequest(connection, 7, "chat", new() { ["message"] = "missing Desktop" }))["event"]!.GetValue<string>());
            Assert.Equal("error", (await AcpRequest(connection, 8, "prompt.optimize"))["event"]!.GetValue<string>());
        }
        finally { maintenance.TrySetResult(); }
    }

    [Fact]
    public async Task AcpRouting_MidstreamWorkerCrashClearsApprovalPreservesTranscriptAndLetsNativeResume()
    {
        var nativeTurns = 0;
        var connection = await StartServerAsync((_, _, _, _) =>
        {
            Interlocked.Increment(ref nativeTurns);
            return Task.FromResult(new AgentTurnResult("native recovered", false, null));
        });
        var crashed = new RoutingWorker(crash: true, holdTeardown: true);
        _server!.AcpProbeOverride = (_, _) => Task.FromResult<(string?, string?)>((Path.Combine(_tempDir, "fake-agy"), "1.5.20"));
        _server.AcpClientOverride = (_, cwd, update, approval) => new AcpClient(crashed, cwd, update, approval, TimeSpan.FromMilliseconds(100));
        try
        {
            await AcpRequest(connection, 1, "acp.update", new() { ["enabled"] = true });
            var workspace = _runtime!.Workspace;
            var session = _runtime.Sessions.Create(workspace, modelRef: "native/reference");
            _runtime.Sessions.Append(session, ChatMessage.User("older text"));
            var preview = ParseData(await AcpRequest(connection, 2, "acp.historyPreview", new() { ["sessionId"] = session.Header.Id }));
            Assert.Contains("older text", preview["text"]!.GetValue<string>());

            await connection.SendAsync(3, "chat", new()
            {
                ["sessionId"] = session.Header.Id, ["clientSurface"] = "desktop", ["expectedBackend"] = "acp", ["message"] = "new prompt",
                ["acpHistoryRevision"] = preview["revision"]!.GetValue<string>()
            });
            var usage = await connection.ReadUntilAsync(item => AcpEvent(item, 3, "acp.usage") && item["details"]?["used"] is not null);
            Assert.Equal(21, usage["details"]!["used"]!.GetValue<int>());
            Assert.Equal(500, usage["details"]!["size"]!.GetValue<int>());
            var delta = await connection.ReadUntilAsync(item => AcpEvent(item, 3, "delta"));
            Assert.Equal("partial answer", delta["data"]!.GetValue<string>());
            var approval = await connection.ReadUntilAsync(item => AcpEvent(item, 3, "approval_request"));
            var approvalId = approval["details"]!["approvalId"]!.GetValue<string>();
            Assert.Equal("acp", approval["details"]!["backend"]!.GetValue<string>());
            Assert.Equal("plan", crashed.SelectedMode);
            Assert.Equal(preview["text"]!.GetValue<string>(), crashed.Prompt![0]!["text"]!.GetValue<string>());
            Assert.Equal("error", (await AcpRequest(connection, 4, "agent.approve", new()
            {
                ["clientSurface"] = "lan", ["approvalId"] = approvalId, ["approved"] = true
            }))["event"]!.GetValue<string>());
            Assert.Equal("error", (await AcpRequest(connection, 5, "agent.cancel", new()
            {
                ["clientSurface"] = "lan", ["requestId"] = 3
            }))["event"]!.GetValue<string>());

            crashed.Exit();
            await crashed.TeardownEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("pong", (await AcpRequest(connection, 6, "ping"))["event"]!.GetValue<string>());
            Assert.True(ParseData(await AcpRequest(connection, 7, "acp.status"))["enabled"]!.GetValue<bool>());
            Assert.Equal("result", (await AcpRequest(connection, 8, "session.list"))["event"]!.GetValue<string>());
            await connection.SendAsync(9, "acp.update", new() { ["enabled"] = false });
            await connection.ReadUntilAsync(item => AcpEvent(item, 0, "acp.changed") && item["details"]?["switching"]?.GetValue<bool>() == true);
            Assert.True(_runtime.BackendGate.ReadSettings().Enabled);
            crashed.ReleaseTeardown();
            var terminalEvents = new Dictionary<int, JsonObject>();
            while (terminalEvents.Count < 2)
            {
                var frame = await connection.ReadAsync();
                if (AcpEvent(frame, 3, "error") || AcpEvent(frame, 3, "cancelled") || AcpEvent(frame, 9, "result"))
                    terminalEvents.Add(frame["id"]!.GetValue<int>(), frame);
            }
            Assert.Equal("acp", terminalEvents[3]["details"]!["backend"]!.GetValue<string>());
            Assert.False(ParseData(terminalEvents[9])["enabled"]!.GetValue<bool>());
            var saved = _runtime.Sessions.Load(workspace, session.Header.Id)!;
            Assert.Equal("native/reference", saved.Header.ModelRef);
            Assert.Equal(new[] { "older text", "new prompt", "partial answer" }, saved.Messages.Select(message => message.Text));
            Assert.Contains(saved.Messages[^1].FinishReason, new[] { "cancelled", "error" });
            Assert.Equal("error", (await AcpRequest(connection, 10, "agent.approve", new()
            {
                ["clientSurface"] = "desktop", ["approvalId"] = approvalId, ["approved"] = true
            }))["event"]!.GetValue<string>());
            Assert.Equal(0, nativeTurns);
            await connection.SendAsync(11, "chat", new() { ["message"] = "back to SeekClaw", ["clientSurface"] = "desktop" });
            var native = await connection.ReadUntilAsync(item => AcpEvent(item, 11, "done"));
            Assert.Equal("native recovered", native["data"]!.GetValue<string>());
            Assert.Equal(1, nativeTurns);
        }
        finally { crashed.Exit(); crashed.ReleaseTeardown(); }
    }

    [Fact]
    public async Task AcpRouting_ExplicitDisableStopsHungWorkerAndSpawnFailureKeepsSelectedBackend()
    {
        var connection = await StartServerAsync((_, _, _, _) => throw new InvalidOperationException("Unexpected native call"));
        var hung = new RoutingWorker(crash: false, holdTeardown: false);
        _server!.AcpProbeOverride = (_, _) => Task.FromResult<(string?, string?)>((Path.Combine(_tempDir, "fake-agy"), "1.5.20"));
        _server.AcpClientOverride = (_, cwd, update, approval) => new AcpClient(hung, cwd, update, approval, TimeSpan.FromMilliseconds(100));
        try
        {
            await AcpRequest(connection, 1, "acp.update", new() { ["enabled"] = true });
            var first = _runtime!.Sessions.Create(_runtime.Workspace);
            var second = _runtime.Sessions.Create(_runtime.Workspace);
            await connection.SendAsync(2, "chat", new() { ["clientSurface"] = "desktop", ["expectedBackend"] = "acp", ["sessionId"] = first.Header.Id, ["message"] = "hung" });
            await connection.ReadUntilAsync(item => AcpEvent(item, 2, "delta"));
            _server.AcpClientOverride = (_, _, _, _) => throw new AcpException(AcpError.Unavailable, "Worker spawn failed.");
            var failure = await AcpRequest(connection, 3, "chat", new() { ["clientSurface"] = "desktop", ["expectedBackend"] = "acp", ["sessionId"] = second.Header.Id, ["message"] = "spawn failure" });
            Assert.True(AcpEvent(failure, 3, "error"));
            Assert.Equal("Worker spawn failed.", failure["data"]!.GetValue<string>());
            Assert.True(_runtime.BackendGate.ReadSettings().Enabled);
            Assert.Empty(_runtime.Sessions.Load(_runtime.Workspace, second.Header.Id)!.Messages);
            await connection.SendAsync(4, "acp.update", new() { ["enabled"] = false });
            var cancelled = await connection.ReadUntilAsync(item => AcpEvent(item, 2, "cancelled"));
            Assert.Equal("acp", cancelled["details"]!["backend"]!.GetValue<string>());
            Assert.False(ParseData(await connection.ReadUntilAsync(item => AcpEvent(item, 4, "result")))["enabled"]!.GetValue<bool>());
            Assert.True(hung.TeardownEntered.Task.IsCompletedSuccessfully);
        }
        finally { hung.Exit(); hung.ReleaseTeardown(); }
    }

    [Fact]
    public async Task AcpRouting_ColdStatusFindsSavedBinaryWithoutStartingIt()
    {
        var connection = await StartServerAsync((_, _, _, _) => throw new InvalidOperationException("Unexpected native call"));
        var binary = Path.Combine(_tempDir, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
        await File.WriteAllTextAsync(binary, "This mock file cannot be executed.");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        // Persist the configuration before probing anything, as on the first status call after restart.
        await _runtime!.BackendGate.UpdateAsync(new ExecutionBackendSettings(true, binary));
        var status = ParseData(await AcpRequest(connection, 1, "acp.status"));
        Assert.True(status["enabled"]!.GetValue<bool>());
        Assert.True(status["available"]!.GetValue<bool>());
        Assert.Equal(binary, status["resolvedExecutablePath"]!.GetValue<string>());
        Assert.Null(status["version"]);
    }

    [Fact]
    public async Task AcpRouting_LoadStreamsOnlyNewAnswerAndRequiresNewRevisionAfterNativeHistoryChanges()
    {
        var connection = await StartServerAsync((_, _, _, _) => throw new InvalidOperationException("Unexpected native call"));
        var worker = new RoutingWorker(crash: false, holdTeardown: false, complete: true);
        _server!.AcpProbeOverride = (_, _) => Task.FromResult<(string?, string?)>((Path.Combine(_tempDir, "fake-agy"), "1.5.20"));
        var spawns = 0;
        _server.AcpClientOverride = (_, cwd, update, approval) =>
        {
            Interlocked.Increment(ref spawns);
            return new AcpClient(worker, cwd, update, approval);
        };
        await AcpRequest(connection, 1, "acp.update", new() { ["enabled"] = true });
        var workspace = _runtime!.Workspace;
        var store = (SessionStore)_runtime.Sessions;
        var session = store.Create(workspace, modelRef: "native/reference");
        store.BeginAcpTurn(session, ChatMessage.User("first ACP user input"), "remote", workspace.WorkingDirectory, null);
        store.CompleteAcpTurn(session, ChatMessage.Assistant("first ACP answer"), "remote", workspace.WorkingDirectory);
        store.Append(session, ChatMessage.User("first native message"));
        var previewParams = new JsonObject { ["sessionId"] = session.Header.Id };
        var before = ParseData(await AcpRequest(connection, 2, "acp.historyPreview", previewParams));
        store.Append(session, ChatMessage.Assistant("native reply"));
        var request = new JsonObject
        {
            ["sessionId"] = session.Header.Id, ["clientSurface"] = "desktop", ["expectedBackend"] = "acp", ["message"] = "continue",
            ["acpHistoryRevision"] = before["revision"]!.GetValue<string>(), ["acpModel"] = "second", ["acpReasoning"] = "high"
        };
        Assert.True(AcpEvent(await AcpRequest(connection, 3, "chat", request), 3, "error"));
        Assert.Equal(0, spawns);
        var current = ParseData(await AcpRequest(connection, 4, "acp.historyPreview", previewParams));
        var text = current["text"]!.GetValue<string>();
        Assert.Contains("native reply", text);
        Assert.DoesNotContain("first ACP", text);
        request["acpHistoryRevision"] = current["revision"]!.GetValue<string>();
        await connection.SendAsync(5, "chat", request);
        var visibleDeltas = new List<string>();
        while (true)
        {
            var frame = await connection.ReadAsync();
            Assert.False(AcpEvent(frame, 5, "error"), frame.ToJsonString());
            if (AcpEvent(frame, 5, "done")) break;
            if (AcpEvent(frame, 5, "delta")) visibleDeltas.Add(frame["data"]!.GetValue<string>());
        }
        Assert.Equal(new[] { "partial answer" }, visibleDeltas);
        Assert.Equal("remote", worker.LoadedSession);
        Assert.Equal(new[] { "model:second", "thought_level:high" }, worker.Changes);
        Assert.Equal(text, worker.Prompt![0]!["text"]!.GetValue<string>());
        Assert.False(ParseData(await AcpRequest(connection, 6, "acp.historyPreview", previewParams))["required"]!.GetValue<bool>());
        var saved = store.Load(workspace, session.Header.Id)!;
        Assert.Equal("native/reference", saved.Header.ModelRef);
        Assert.Equal(6, saved.Messages.Count);
        store.Truncate(workspace, saved.Header.Id, 2);
        Assert.Null(store.ReadAcpBinding(store.Load(workspace, session.Header.Id)!));
    }

    [Fact]
    public async Task AcpRouting_RealStdioExitIsReportedByDaemonAsTurnError()
    {
        var connection = await StartServerAsync((_, _, _, _) => throw new InvalidOperationException("Unexpected native call"));
        const string initialize = """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1}}""";
        const string session = """{"jsonrpc":"2.0","id":2,"result":{"sessionId":"stdio","modes":{"currentModeId":"plan","availableModes":[{"id":"plan"}]}}}""";
        const string delta = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"stdio","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"stdio before exit"}}}}""";
        var windows = OperatingSystem.IsWindows();
        var script = Path.Combine(_tempDir, windows ? "worker.ps1" : "worker.sh");
        var source = windows
            ? $"$null = [Console]::ReadLine()\n[Console]::WriteLine('{initialize}')\n$null = [Console]::ReadLine()\n[Console]::WriteLine('{session}')\n$null = [Console]::ReadLine()\n[Console]::WriteLine('{delta}')\nexit 71\n"
            : $"read -r line\nprintf '%s\\n' '{initialize}'\nread -r line\nprintf '%s\\n' '{session}'\nread -r line\nprintf '%s\\n' '{delta}'\nexit 71\n";
        await File.WriteAllTextAsync(script, source);
        _server!.AcpProbeOverride = (_, _) => Task.FromResult<(string?, string?)>((script, "1.5.20"));
        _server.AcpClientOverride = (_, cwd, update, approval) =>
        {
            var shell = windows ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") : "/bin/sh";
            var start = new ProcessStartInfo(shell)
            {
                WorkingDirectory = cwd, CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            if (windows)
                foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File" })
                    start.ArgumentList.Add(argument);
            start.ArgumentList.Add(script);
            var process = Process.Start(start)!;
            var job = new ProcessJobScope();
            job.AssignProcess(process);
            return new AcpClient(new AcpStdioTransport(process, job), cwd, update, approval);
        };
        await AcpRequest(connection, 1, "acp.update", new() { ["enabled"] = true });
        var saved = _runtime!.Sessions.Create(_runtime.Workspace);
        await connection.SendAsync(2, "chat", new()
        {
            ["sessionId"] = saved.Header.Id, ["message"] = "mock stdio", ["expectedBackend"] = "acp", ["clientSurface"] = "desktop"
        });
        var first = await connection.ReadUntilAsync(frame => AcpEvent(frame, 2, "delta") || AcpEvent(frame, 2, "error"));
        Assert.True(AcpEvent(first, 2, "delta"), first.ToJsonString());
        var terminal = await connection.ReadUntilAsync(frame => AcpEvent(frame, 2, "error"));
        Assert.Contains("disconnected", terminal["data"]!.GetValue<string>());
        Assert.Equal("stdio before exit", _runtime.Sessions.Load(_runtime.Workspace, saved.Header.Id)!.Messages[^1].Text);
        Assert.Equal("pong", (await AcpRequest(connection, 3, "ping"))["event"]!.GetValue<string>());
        Assert.False(ParseData(await AcpRequest(connection, 4, "acp.update", new() { ["enabled"] = false }))["enabled"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(false, "acp", "SeekClaw")]
    [InlineData(true, "native", "Antigravity ACP")]
    [InlineData(true, null, "Antigravity ACP")]
    public async Task AcpRouting_EmptyConversationRequiresIntentBeforeStartingOrPersisting(bool enabled, string? expected, string selected)
    {
        var nativeTurns = 0;
        var acpTurns = 0;
        var connection = await StartServerAsync((_, _, _, _) =>
        {
            Interlocked.Increment(ref nativeTurns);
            return Task.FromResult(new AgentTurnResult("unexpected native call", false, null));
        });
        _server!.AcpProbeOverride = (_, _) => Task.FromResult<(string?, string?)>((Path.Combine(_tempDir, "fake-agy"), "1.5.20"));
        _server.AcpClientOverride = (_, _, _, _) =>
        {
            Interlocked.Increment(ref acpTurns);
            throw new AcpException(AcpError.Unavailable, "Unexpected ACP spawn.");
        };
        if (enabled)
            Assert.True(ParseData(await AcpRequest(connection, 1, "acp.update", new() { ["enabled"] = true }))["enabled"]!.GetValue<bool>());

        var workspace = _runtime!.Workspace;
        var session = _runtime.Sessions.Create(workspace, modelRef: "native/reference");
        var request = new JsonObject { ["clientSurface"] = "desktop", ["sessionId"] = session.Header.Id, ["message"] = "unsent draft" };
        if (expected is not null) request["expectedBackend"] = expected;
        var reply = await AcpRequest(connection, 2, "chat", request);
        Assert.True(AcpEvent(reply, 2, "error"));
        Assert.Contains(selected, reply["data"]!.GetValue<string>());
        Assert.Equal(0, nativeTurns);
        Assert.Equal(0, acpTurns);
        var saved = _runtime.Sessions.Load(workspace, session.Header.Id)!;
        Assert.Empty(saved.Messages);
        Assert.False(saved.Header.HasStarted);
        Assert.Equal("native/reference", saved.Header.ModelRef);
    }

    [Fact]
    public async Task AcpRouting_TitlePublishesPersistedFirstInputBeforeStreaming()
    {
        var worker = new RoutingWorker(crash: false, holdTeardown: false);
        var connection = await StartAcpTitleServerAsync(worker);
        var workspace = _runtime!.Workspace;
        var store = _runtime.Sessions;
        var session = store.Create(workspace);
        var cluster = "👩‍💻";
        var emoji = string.Concat(Enumerable.Repeat(cluster, 38));
        var message = DesktopFileEnvelope + "\n\n用户指示：\n \u200b看\t e\u0301\r\n " + emoji + "尾";
        var expected = "看 e\u0301 " + emoji + "…";
        await connection.SendAsync(2, "chat", AcpTitleChat(session, message));

        var notice = await connection.ReadUntilAsync(frame => AcpEvent(frame, 0, "session.title")
            || AcpEvent(frame, 2, "delta") || AcpEvent(frame, 2, "error"));
        AssertAcpTitle(notice, session, expected);
        var saved = store.Load(workspace, session.Header.Id)!;
        Assert.Equal("generated", saved.Header.TitleSource);
        Assert.Equal(expected, saved.Header.Title);
        Assert.Equal(message, Assert.Single(saved.Messages).Text);
        await connection.ReadUntilAsync(frame => AcpEvent(frame, 2, "delta"));
        worker.CompletePrompt();
        Assert.True(AcpEvent(await ReadTitleChatAsync(connection), 2, "done"));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public async Task AcpRouting_AttachmentTitleWaitsForCompletedFirstReplyAndRespectsManualRename(
        bool imageOnly, bool rename, bool workerFails)
    {
        var worker = new RoutingWorker(crash: false, holdTeardown: false);
        var connection = await StartAcpTitleServerAsync(worker);
        var workspace = _runtime!.Workspace;
        var store = _runtime.Sessions;
        var session = store.Create(workspace);
        var request = AcpTitleChat(session, imageOnly ? "" : DesktopFileEnvelope + "\n\n" + DesktopFilePlaceholder);
        if (imageOnly)
            request["images"] = new JsonArray(new JsonObject { ["name"] = "chart.png", ["mediaType"] = "image/png", ["data"] = "AQID" });
        await connection.SendAsync(2, "chat", request);
        var streamed = await connection.ReadUntilAsync(frame => AcpEvent(frame, 0, "session.title")
            || AcpEvent(frame, 2, "delta") || AcpEvent(frame, 2, "error"));
        Assert.True(AcpEvent(streamed, 2, "delta"), streamed.ToJsonString());
        Assert.Null(store.Load(workspace, session.Header.Id)!.Header.Title);

        const string manual = "手动标题";
        if (rename)
            Assert.True(AcpEvent(await AcpRequest(connection, 3, "session.update", new() { ["id"] = session.Header.Id, ["title"] = manual }), 3, "result"));
        if (workerFails) worker.Exit();
        else worker.CompletePrompt();

        var frame = await ReadTitleChatAsync(connection);
        if (!rename && !workerFails)
        {
            AssertAcpTitle(frame, session, "partial answer");
            frame = await ReadTitleChatAsync(connection);
        }
        Assert.True(AcpEvent(frame, 2, workerFails ? "error" : "done"), frame.ToJsonString());
        var saved = store.Load(workspace, session.Header.Id)!;
        Assert.Equal(rename ? manual : workerFails ? null : "partial answer", saved.Header.Title);
        Assert.Equal(rename ? "manual" : workerFails ? "pending" : "generated", saved.Header.TitleSource);
        Assert.Equal(2, saved.Messages.Count);
    }

    [Fact]
    public async Task AcpRouting_EmptyAttachmentReplyLeavesTitlePending()
    {
        var worker = new RoutingWorker(crash: false, holdTeardown: false, complete: true, includeReply: false);
        var connection = await StartAcpTitleServerAsync(worker);
        var workspace = _runtime!.Workspace;
        var store = _runtime.Sessions;
        var session = store.Create(workspace);
        await connection.SendAsync(2, "chat", AcpTitleChat(session, DesktopFileEnvelope + "\n\n" + DesktopFilePlaceholder));
        var frame = await ReadTitleChatAsync(connection);
        Assert.True(AcpEvent(frame, 2, "done"), frame.ToJsonString());
        var saved = store.Load(workspace, session.Header.Id)!;
        Assert.Null(saved.Header.Title);
        Assert.Equal("pending", saved.Header.TitleSource);
        Assert.Equal(2, saved.Messages.Count);
    }

    [Theory]
    [InlineData("input", false, false)]
    [InlineData("pending", false, false)]
    [InlineData("input", true, false)]
    [InlineData("input", true, true)]
    [InlineData("generated", false, false)]
    [InlineData("input", true, true, true)]
    public async Task AcpRouting_LegacyTitleUsesFirstTurnInsteadOfLaterInput(
        string source, bool attachmentOnly, bool earlierReplyFailed, bool markedTurns = false)
    {
        var worker = new RoutingWorker(crash: false, holdTeardown: false, complete: true);
        var connection = await StartAcpTitleServerAsync(worker);
        var workspace = _runtime!.Workspace;
        var store = _runtime.Sessions;
        var session = store.Create(workspace);
        var firstInput = attachmentOnly ? DesktopFileEnvelope + "\n\n" + DesktopFilePlaceholder : "原始\t用户提问";
        store.Append(session, ChatMessage.User(firstInput, null, startsTurn: markedTurns), suggestInputTitle: source == "input");
        var reply = ChatMessage.Assistant("原始\n附件答复");
        if (earlierReplyFailed) reply.FinishReason = "error";
        store.Append(session, reply);
        store.Append(session, ChatMessage.User("不应覆盖首轮的后续提问", null, startsTurn: markedTurns), suggestInputTitle: source == "input");
        store.Append(session, ChatMessage.Assistant("后续提问的答复"));
        if (source == "generated") Assert.NotNull(store.TrySetGeneratedTitle(workspace, session.Header.Id, "已生成标题"));
        Assert.Equal(source, store.Load(workspace, session.Header.Id)!.Header.TitleSource);
        var preview = ParseData(await AcpRequest(connection, 2, "acp.historyPreview", new() { ["sessionId"] = session.Header.Id }));
        var request = AcpTitleChat(session, "本次提问");
        request["acpHistoryRevision"] = preview["revision"]!.GetValue<string>();
        await connection.SendAsync(3, "chat", request);

        var expected = (source, attachmentOnly, earlierReplyFailed) switch
        {
            ("generated", _, _) => "已生成标题",
            (_, false, _) => "原始 用户提问",
            (_, true, false) => "原始 附件答复",
            _ => null,
        };
        if (source != "generated")
        {
            var notice = await connection.ReadUntilAsync(frame => AcpEvent(frame, 0, "session.title")
                || AcpEvent(frame, 3, "delta") || AcpEvent(frame, 3, "error"));
            AssertAcpTitle(notice, session, expected);
        }
        var terminal = await ReadTitleChatAsync(connection);
        Assert.True(AcpEvent(terminal, 3, "done"), terminal.ToJsonString());
        var saved = store.Load(workspace, session.Header.Id)!;
        Assert.Equal(expected, saved.Header.Title);
        Assert.Equal(expected is null ? "pending" : "generated", saved.Header.TitleSource);
    }

    private const string ModernAcpModes = """
        {"sessionId":"remote","modes":{"currentModeId":"default","availableModes":[{"id":"turbo"}]},
         "configOptions":[{"id":"execution_mode","category":"mode","currentValue":"default","options":[
           {"value":"default"},{"value":"accept-edits"},{"value":"auto"},{"value":"plan"},{"value":"turbo"}]}]}
        """;
    private const string LegacyAcpModes = """
        {"sessionId":"remote","modes":{"currentModeId":"auto","availableModes":[
          {"id":"plan"},{"id":"default"},{"id":"auto"},{"id":"accept-edits"}]}}
        """;

    [Theory]
    [InlineData("accept-edits", true, false)]
    [InlineData("auto", true, true)]
    [InlineData("default", false, false)]
    [InlineData("accept-edits", false, true)]
    public async Task AcpRouting_SetsAdvertisedExecutionMode(string mode, bool modern, bool restore)
    {
        var worker = new RoutingWorker(crash: false, holdTeardown: false, complete: true,
            modeSession: modern ? ModernAcpModes : LegacyAcpModes);
        var connection = await StartAcpTitleServerAsync(worker);
        var request = AcpTitleChat(CreateAcpModeSession(restore), "change execution mode");
        request["acpMode"] = mode;
        await connection.SendAsync(2, "chat", request);
        var capability = await connection.ReadUntilAsync(item => AcpEvent(item, 2, "acp.session") || AcpEvent(item, 2, "error"));
        Assert.True(AcpEvent(capability, 2, "acp.session"), capability.ToJsonString());
        Assert.Equal(mode, capability["details"]!["modes"]!["currentModeId"]!.GetValue<string>());
        var terminal = await connection.ReadUntilAsync(item => AcpEvent(item, 2, "done") || AcpEvent(item, 2, "error"));
        Assert.True(AcpEvent(terminal, 2, "done"), terminal.ToJsonString());
        Assert.Equal(restore ? "remote" : null, worker.LoadedSession);
        Assert.Equal(modern ? null : mode, worker.SelectedMode);
        Assert.Equal(modern ? new[] { $"execution_mode:{mode}" } : [], worker.Changes.ToArray());
        Assert.Equal("remote", worker.ModeSessionId);
        Assert.NotNull(worker.Prompt);
    }

    [Theory]
    [InlineData("auto", "plan-only")]
    [InlineData("accept-edits", "modern-list-wins")]
    [InlineData("auto", "missing")]
    [InlineData("turbo", "modern")]
    [InlineData("request-review", "modern")]
    public async Task AcpRouting_RejectsUnknownOrUnavailableModesBeforePrompt(string mode, string source)
    {
        var state = source switch
        {
            "missing" => """{"sessionId":"remote"}""",
            "plan-only" => """{"sessionId":"remote","modes":{"currentModeId":"plan","availableModes":[{"id":"plan"}]}}""",
            "modern-list-wins" => """
                {"sessionId":"remote","modes":{"availableModes":[{"id":"accept-edits"}]},
                 "configOptions":[{"id":"mode","currentValue":"plan","options":[]}]}
                """,
            _ => ModernAcpModes
        };
        var worker = new RoutingWorker(crash: false, holdTeardown: false, complete: true, modeSession: state);
        var connection = await StartAcpTitleServerAsync(worker);
        var session = CreateAcpModeSession(restore: false);
        var request = AcpTitleChat(session, "do not send");
        request["acpMode"] = mode;
        await connection.SendAsync(2, "chat", request);
        if (source != "modern")
        {
            var refreshed = await connection.ReadUntilAsync(item => AcpEvent(item, 2, "acp.session") || AcpEvent(item, 2, "error"));
            Assert.True(AcpEvent(refreshed, 2, "acp.session"), refreshed.ToJsonString());
        }
        var terminal = await connection.ReadUntilAsync(item => AcpEvent(item, 2, "done") || AcpEvent(item, 2, "error"));
        Assert.True(AcpEvent(terminal, 2, "error"), terminal.ToJsonString());
        Assert.Null(worker.SelectedMode);
        Assert.Empty(worker.Changes);
        Assert.Null(worker.Prompt);
        Assert.Empty(_runtime!.Sessions.Load(_runtime.Workspace, session.Header.Id)!.Messages);
    }

    [Theory]
    [InlineData(false, null, "missing", "plan")]
    [InlineData(false, "default", "missing", "default")]
    [InlineData(false, null, "default-only", "default")]
    [InlineData(true, null, "legacy", "plan")]
    public async Task AcpRouting_UsesSafeInitialModeWithoutAnExplicitChoice(bool restore, string? requested, string source, string setMode)
    {
        var state = source switch
        {
            "legacy" => LegacyAcpModes,
            "default-only" => """{"sessionId":"remote","modes":{"currentModeId":"auto","availableModes":[{"id":"default"},{"id":"auto"}]}}""",
            _ => """{"sessionId":"remote"}"""
        };
        var worker = new RoutingWorker(crash: false, holdTeardown: false, complete: true, modeSession: state);
        var connection = await StartAcpTitleServerAsync(worker);
        var request = AcpTitleChat(CreateAcpModeSession(restore), "continue");
        if (requested is not null) request["acpMode"] = requested;
        await connection.SendAsync(2, "chat", request);
        var capabilities = await connection.ReadUntilAsync(item => AcpEvent(item, 2, "acp.session") || AcpEvent(item, 2, "error"));
        Assert.True(AcpEvent(capabilities, 2, "acp.session"), capabilities.ToJsonString());
        Assert.Equal(setMode, capabilities["details"]!["modes"]!["currentModeId"]!.GetValue<string>());
        Assert.True(AcpEvent(await connection.ReadUntilAsync(item => AcpEvent(item, 2, "done") || AcpEvent(item, 2, "error")), 2, "done"));
        Assert.Equal(setMode, worker.SelectedMode);
        Assert.Empty(worker.Changes);
    }

    private AgentSession CreateAcpModeSession(bool restore)
    {
        var store = (SessionStore)_runtime!.Sessions;
        var workspace = _runtime.Workspace;
        var session = store.Create(workspace);
        if (restore)
        {
            store.BeginAcpTurn(session, ChatMessage.User("previous prompt"), "remote", workspace.WorkingDirectory, null);
            store.CompleteAcpTurn(session, ChatMessage.Assistant("previous answer"), "remote", workspace.WorkingDirectory);
        }
        return session;
    }

    private async Task<TestConnection> StartAcpTitleServerAsync(RoutingWorker worker)
    {
        var connection = await StartServerAsync((_, _, _, _) => throw new InvalidOperationException("Unexpected native turn"));
        _server!.AcpProbeOverride = (_, _) => Task.FromResult<(string?, string?)>((Path.Combine(_tempDir, "fake-agy"), "1.5.20"));
        _server.AcpClientOverride = (_, cwd, update, approval) => new AcpClient(worker, cwd, update, approval);
        Assert.True(ParseData(await AcpRequest(connection, 1, "acp.update", new() { ["enabled"] = true }))["enabled"]!.GetValue<bool>());
        return connection;
    }

    private static JsonObject AcpTitleChat(AgentSession session, string message) => new()
    {
        ["sessionId"] = session.Header.Id, ["clientSurface"] = "desktop", ["expectedBackend"] = "acp", ["message"] = message,
    };

    private static void AssertAcpTitle(JsonObject notice, AgentSession session, string? expected)
    {
        Assert.True(AcpEvent(notice, 0, "session.title"), notice.ToJsonString());
        AssertTitleNotice(notice, session, false, expected);
        Assert.Equal(expected, notice["details"]!["title"]?.GetValue<string>());
        Assert.Equal("acp", notice["details"]!["backend"]!.GetValue<string>());
    }

    private static async Task<JsonObject> AcpRequest(TestConnection connection, int id, string method, JsonObject? parameters = null)
    {
        await connection.SendAsync(id, method, parameters?.DeepClone().AsObject());
        return await connection.ReadUntilAsync(frame => frame["id"]!.GetValue<int>() == id
            && frame["event"]!.GetValue<string>() is "result" or "error" or "pong");
    }

    private static bool AcpEvent(JsonObject frame, int id, string name) =>
        frame["id"]!.GetValue<int>() == id && frame["event"]!.GetValue<string>() == name;

    private sealed class RoutingWorker(bool crash, bool holdTeardown, bool complete = false, bool includeReply = true,
        string? modeSession = null, bool canLoad = true, bool canResume = false, int? restoreError = null,
        bool dropOnRestore = false, string[]? replayChunks = null) : IAcpTransport
    {
        private readonly Channel<string> _responses = Channel.CreateUnbounded<string>();
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private JsonNode? _promptId;
        internal TaskCompletionSource TeardownEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? SelectedMode { get; private set; }
        internal string? ModeSessionId { get; private set; }
        internal JsonArray? Prompt { get; private set; }
        internal string? LoadedSession { get; private set; }
        internal List<string> Changes { get; } = [];
        internal List<string> Calls { get; } = [];
        internal void CompletePrompt() => Reply(_promptId?.DeepClone(), """{"stopReason":"end_turn"}""");
        internal void Exit() => _responses.Writer.TryComplete();
        internal void ReleaseTeardown() => _release.TrySetResult();

        public async ValueTask<string?> ReadAsync(CancellationToken ct) =>
            await _responses.Reader.WaitToReadAsync(ct) && _responses.Reader.TryRead(out var response) ? response : null;

        public Task SendAsync(JsonObject message, CancellationToken ct)
        {
            var method = message["method"]?.GetValue<string>();
            var id = message["id"]?.DeepClone();
            if (method is not null) Calls.Add(method);
            switch (method)
            {
                case "initialize":
                    var capabilities = new JsonObject
                    {
                        ["loadSession"] = canLoad,
                        ["promptCapabilities"] = new JsonObject { ["image"] = true },
                    };
                    if (canResume) capabilities["sessionCapabilities"] = new JsonObject { ["resume"] = new JsonObject() };
                    Reply(id, new JsonObject { ["protocolVersion"] = 1, ["agentCapabilities"] = capabilities }.ToJsonString());
                    break;
                case "session/new":
                    Reply(id, modeSession ?? """{"sessionId":"remote","modes":{"currentModeId":"default","availableModes":[{"id":"plan"},{"id":"default"}]}}""");
                    break;
                case "session/load":
                case "session/resume":
                    LoadedSession = message["params"]?["sessionId"]?.GetValue<string>();
                    if (dropOnRestore) { Exit(); break; }
                    if (restoreError is { } code)
                    {
                        Enqueue(new() { ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = "Mock restore rejected" } });
                        break;
                    }
                    if (method == "session/load")
                        foreach (var chunk in replayChunks ?? ["assistant:ignored replay"])
                        {
                            var separator = chunk.IndexOf(':');
                            var updateType = chunk[..separator] == "user" ? "user_message_chunk" : "agent_message_chunk";
                            Emit("session/update", new JsonObject
                            {
                                ["sessionId"] = LoadedSession,
                                ["update"] = new JsonObject
                                {
                                    ["sessionUpdate"] = updateType,
                                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = chunk[(separator + 1)..] },
                                },
                            }.ToJsonString());
                        }
                    Reply(id, modeSession ?? """
                        {"sessionId":"remote","modes":{"currentModeId":"plan"},"configOptions":[
                          {"id":"model","category":"model","currentValue":"first","options":[{"value":"first"},{"value":"second"}]},
                          {"id":"thought_level","category":"thought_level","currentValue":"low","options":[{"value":"low"}]}
                        ]}
                        """);
                    break;
                case "session/set_config_option":
                    var key = message["params"]!["configId"]!.GetValue<string>();
                    var value = message["params"]!["value"]!.GetValue<string>();
                    Changes.Add($"{key}:{value}");
                    if (key == "execution_mode")
                    {
                        ModeSessionId = message["params"]?["sessionId"]?.GetValue<string>();
                        var configs = JsonNode.Parse(modeSession!)!["configOptions"]!.DeepClone().AsArray();
                        configs[0]!["currentValue"] = value;
                        Reply(id, new JsonObject { ["configOptions"] = configs }.ToJsonString());
                        break;
                    }
                    Reply(id, key == "model"
                        ? """{"configOptions":[{"id":"model","category":"model","currentValue":"second","options":[{"value":"second"}]},{"id":"thought_level","category":"thought_level","options":[{"value":"high"}]}]}"""
                        : """{"configOptions":[{"id":"model","category":"model","currentValue":"second","options":[{"value":"second"}]},{"id":"thought_level","category":"thought_level","currentValue":"high","options":[{"value":"high"}]}]}""");
                    break;
                case "session/set_mode":
                    ModeSessionId = message["params"]?["sessionId"]?.GetValue<string>();
                    SelectedMode = message["params"]?["modeId"]?.GetValue<string>();
                    Reply(id, "{}");
                    break;
                case "session/cancel":
                    Reply(_promptId?.DeepClone(), """{"stopReason":"cancelled"}""");
                    break;
                case "session/prompt":
                    _promptId = id;
                    Prompt = message["params"]!["prompt"]!.DeepClone().AsArray();
                    Emit("session/update", """{"sessionId":"remote","update":{"sessionUpdate":"usage_update","used":21,"size":500,"irrelevant":"ignored"}}""");
                    if (includeReply)
                        Emit("session/update", """{"sessionId":"remote","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"partial answer"}}}""");
                    if (complete) CompletePrompt();
                    if (crash)
                        Emit("session/request_permission", """{"sessionId":"remote","toolCall":{"toolCallId":"edit","title":"Edit file"},"options":[{"optionId":"yes","kind":"allow_once"}]}""", 800);
                    break;
            }
            return Task.CompletedTask;
        }

        private void Reply(JsonNode? id, string result) => Enqueue(new() { ["id"] = id, ["result"] = JsonNode.Parse(result) });

        private void Emit(string method, string parameters, int? id = null)
        {
            var frame = new JsonObject { ["method"] = method, ["params"] = JsonNode.Parse(parameters) };
            if (id is not null) frame["id"] = id.Value;
            Enqueue(frame);
        }

        private void Enqueue(JsonObject frame)
        {
            frame["jsonrpc"] = "2.0";
            _responses.Writer.TryWrite(frame.ToJsonString());
        }

        public async ValueTask DisposeAsync()
        {
            TeardownEntered.TrySetResult();
            Exit();
            if (holdTeardown) await _release.Task;
        }
    }
}
