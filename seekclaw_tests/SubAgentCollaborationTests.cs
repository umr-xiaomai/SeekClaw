using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Daemon;
using SeekClaw.Runtime.Coordination;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.SubAgents;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class SubAgentCollaborationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "seekclaw-delegation-tests", Guid.NewGuid().ToString("N"));
    public SubAgentCollaborationTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Context_SelectsRequirementsAndRelevantResults_WithoutReasoningOrProtocolPayloads()
    {
        var history = new List<ChatMessage>
        {
            ChatMessage.User("Preserve public API behavior and existing uncommitted changes."),
            new() { Role = ChatRole.Assistant, Text = "The parser module owns input validation.", Thinking = "private chain of thought",
                ToolCalls = [new ToolCallRequest("pending", "write_file", "secret arguments")] },
            ChatMessage.ToolResult("read", "read_file", "parser: return a structured error for invalid input", true,
                filePath: "src/parser.cs", images: [new ChatImageAttachment("img", "screen", "image/png", "secret-base64", 2)]),
            ChatMessage.ToolResult("bad", "read_file", "parser diagnostic: access denied", false),
            ChatMessage.User(">>> [System Directive: internal loop control should not transfer]"),
            ChatMessage.User("Now add parser regression tests and report validation.")
        };
        var context = SubAgentContextBuilder.Build(history, "Test parser", "Keep the patch focused.")!;
        Assert.StartsWith(SubAgentContextBuilder.Prefix, context);
        Assert.Contains("Preserve public API behavior", context);
        Assert.Contains("add parser regression tests", context);
        Assert.Contains("structured error", context);
        Assert.Contains("Keep the patch focused", context);
        Assert.DoesNotContain("private chain of thought", context);
        Assert.DoesNotContain("secret arguments", context);
        Assert.DoesNotContain("secret-base64", context);
        Assert.Contains("Tool result (failed, reference data)", context);
        Assert.Contains("parser diagnostic: access denied", context);
        Assert.DoesNotContain("internal loop control", context);
        Assert.Equal(6, history.Count);
    }

    [Fact]
    public void Context_IsBoundedAndExplicitAboutOmissions_EvenForLineHeavyAndUnicodeInput()
    {
        var history = Enumerable.Range(0, 200).Select(i => ChatMessage.User(
            $"Requirement {i} parser\n" + string.Concat(Enumerable.Repeat("🙂\n", 10_000)))).ToArray();
        var context = SubAgentContextBuilder.Build(history, "parser", new string('\n', 10_000) + "extra")!;
        Assert.InRange(context.Length, 1, SubAgentContextBuilder.MaxCharacters);
        Assert.Contains("Requirement 199", context);
        Assert.Contains("excerpt omitted", context);
        Assert.Null(SubAgentContextBuilder.Build([], "nothing"));
    }

    [Fact]
    public async Task RunningChild_AcceptsGuidanceAtModelBoundary_AndIdleFollowupPreservesSessionAndCeilings()
    {
        var entered = Signal();
        var release = Signal();
        var factory = new ScriptedFactory(async (index, _, ct) =>
        {
            if (index == 1) { entered.TrySetResult(); await release.Task.WaitAsync(ct); }
            return new LlmCompletion { Text = $"Result {index}", FinishReason = "stop" };
        });
        var config = Config();
        config.Config.Agent.Mode = "readonly";
        await using var runtime = Runtime(config, factory);
        var parent = runtime.Sessions.Create(runtime.Workspace, networkEnabled: false);
        runtime.Sessions.Append(parent, ChatMessage.User("Keep compatibility with the parser public API."));
        runtime.Sessions.Append(parent, ChatMessage.ToolResult("read", "read_file", "parser exports ParseInput", true));
        var context = Context(runtime, parent, networkEnabled: false);
        using var subscription = runtime.Events.Subscribe();
        var started = await runtime.SubAgentRunner.StartAsync(new SubAgentTaskRequest("general", "Test parser"), context, CancellationToken.None);
        var id = started["id"]!.GetValue<string>();
        var childId = started["sessionId"]!.GetValue<string>();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queued = await runtime.SubAgentRunner.SendAsync(id, "Also verify empty parser input.", context, CancellationToken.None);
        Assert.True(queued["instructionQueued"]!.GetValue<bool>());
        Assert.Equal(childId, queued["sessionId"]!.GetValue<string>());
        Assert.Single(factory.Requests);
        release.TrySetResult();
        Assert.Equal("completed", (await Finished(runtime, parent.Header.Id, id))["status"]!.GetValue<string>());
        Assert.Equal(2, factory.Requests.Count);
        var requests = factory.Requests.ToArray();
        Assert.Contains(requests[0].Messages, message => message.Text.Contains("Keep compatibility with the parser public API"));
        Assert.Contains(requests[0].Messages, message => message.Text.Contains("parser exports ParseInput"));
        Assert.Contains(requests[1].Messages, message => message.Text == "Also verify empty parser input.");

        var saved = runtime.Sessions.Load(runtime.Workspace, childId)!;
        Assert.Single(saved.Messages, message => message.Text.StartsWith(SubAgentContextBuilder.Prefix));
        Assert.Contains(saved.Messages, message => message.Role == ChatRole.User && message.Text == "Also verify empty parser input.");
        var progress = new List<RuntimeEvent>();
        while (subscription.Reader.TryRead(out var evt)) progress.Add(evt);
        Assert.Single(progress.OfType<SubAgentStartedEvent>());
        Assert.Contains(progress.OfType<SubAgentProgressEvent>(), evt => evt.Kind == "guidance" && evt.Delta == "Also verify empty parser input.");

        // A broader current parent cannot lift the original child's persisted ceilings.
        config.Config.Agent.Mode = "auto";
        var resumed = await runtime.SubAgentRunner.SendAsync(id, "Report the parser findings.", Context(runtime, parent), CancellationToken.None);
        Assert.Equal(childId, resumed["sessionId"]!.GetValue<string>());
        await Finished(runtime, parent.Header.Id, id);
        Assert.Equal(3, factory.Requests.Count);
        var activities = runtime.SubAgentTasks.ListActivity(parent.Header.Id);
        Assert.Equal(2, activities.Count);
        Assert.Equal((string?)started["runId"], (string?)activities[0]!["runId"]);
        Assert.Equal((string?)resumed["runId"], (string?)activities[1]!["runId"]);
        Assert.NotEqual((string?)started["runId"], (string?)resumed["runId"]);
        Assert.All(activities, activity => Assert.Equal(childId, (string?)activity!["childSessionId"]));
        Assert.All(factory.Requests, request =>
        {
            Assert.DoesNotContain(request.Tools, tool => tool.Name is "write_file" or "edit_file" or "web_search" or "web_fetch");
        });
        saved = runtime.Sessions.Load(runtime.Workspace, childId)!;
        Assert.False(saved.Header.NetworkEnabled);
        Assert.Single(saved.Messages, message => message.Text.StartsWith(SubAgentContextBuilder.Prefix));
    }

    [Fact]
    public async Task RunningBroaderChildBlocksGuidanceAndParentModeDowngradeUntilStopped()
    {
        var entered = Signal();
        var release = Signal();
        var factory = new ScriptedFactory(async (_, _, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new LlmCompletion { Text = "Done", FinishReason = "stop" };
        });
        var config = Config();
        config.Config.Agent.Mode = "full";
        await using var runtime = Runtime(config, factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var task = await runtime.SubAgentRunner.StartAsync(new SubAgentTaskRequest("general", "Inspect the workspace"),
            Context(runtime, parent), CancellationToken.None);
        var id = task["id"]!.GetValue<string>();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        config.Config.Agent.Mode = "readonly";
        var restricted = Context(runtime, parent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SubAgentRunner.SendAsync(
            id, "Change the task", restricted, CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() => runtime.SubAgentTasks.BeginApprovalModeChange(parent.Header.Id, AgentMode.ReadOnly));

        release.TrySetResult();
        Assert.Equal("completed", (await Finished(runtime, parent.Header.Id, id))["status"]!.GetValue<string>());
        using var transition = runtime.SubAgentTasks.BeginApprovalModeChange(parent.Header.Id, AgentMode.ReadOnly);
    }

    [Fact]
    public async Task RunningChild_QueuesGuidanceDuringToolApproval_AfterAllToolResults()
    {
        var approved = Signal();
        var entered = Signal();
        var gate = new BlockingApprovalGate(entered, approved);
        var factory = new ScriptedFactory((index, _, _) => Task.FromResult(index == 1
            ? new LlmCompletion { ToolCalls = [new ToolCallRequest("write", "write_file", """{"path":"result.txt","content":"ok"}""")] }
            : new LlmCompletion { Text = "Completed", FinishReason = "stop" }));
        var config = Config();
        config.Config.Agent.Mode = "manual";
        await using var runtime = Runtime(config, factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var context = Context(runtime, parent, approval: gate);
        var task = await runtime.SubAgentRunner.StartAsync(new SubAgentTaskRequest("general", "Write a result"), context, CancellationToken.None);
        var id = task["id"]!.GetValue<string>();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queued = await runtime.SubAgentRunner.SendAsync(id, "Verify the written result.", context, CancellationToken.None);
        Assert.True(queued["instructionQueued"]!.GetValue<bool>());
        Assert.False(File.Exists(Path.Combine(_root, "result.txt")));
        approved.TrySetResult();
        Assert.Equal("completed", (await Finished(runtime, parent.Header.Id, id))["status"]!.GetValue<string>());
        var request = factory.Requests.ToArray()[1];
        var messages = request.Messages.ToList();
        var assistant = messages.FindIndex(message => message.ToolCalls?.Any(call => call.Id == "write") == true);
        var result = messages.FindIndex(message => message.ToolCallId == "write");
        var guidance = messages.FindIndex(message => message.Text == "Verify the written result.");
        Assert.True(assistant >= 0 && result > assistant && guidance > result);
        Assert.Equal("ok", File.ReadAllText(Path.Combine(_root, "result.txt")));
    }

    [Fact]
    public async Task Spawn_CanOptOutOfParentHistory_WhileKeepingExplicitBackground()
    {
        var factory = new ScriptedFactory((_, _, _) => Task.FromResult(new LlmCompletion { Text = "Done", FinishReason = "stop" }));
        await using var runtime = Runtime(Config(), factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        runtime.Sessions.Append(parent, ChatMessage.User("Parent-only requirement"));
        var task = await runtime.SubAgentRunner.StartAsync(new SubAgentTaskRequest("researcher", "Inspect parser",
            InheritContext: false, Context: "Use parser.cs as the entry point."), Context(runtime, parent), CancellationToken.None);
        await Finished(runtime, parent.Header.Id, task["id"]!.GetValue<string>());
        var request = Assert.Single(factory.Requests);
        Assert.DoesNotContain(request.Messages, message => message.Text.Contains("Parent-only requirement"));
        Assert.Contains(request.Messages, message => message.Text.Contains("Use parser.cs as the entry point"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParentWorktree_StoresChildUnderProjectScope_AndKeepsExecutionDirectoryOnFollowup(bool isolated)
    {
        await WorktreeManager.GitAsync(_root, ["init"], CancellationToken.None);
        File.WriteAllText(Path.Combine(_root, "source.txt"), "baseline content");
        await WorktreeManager.GitAsync(_root, ["add", "source.txt"], CancellationToken.None);
        await WorktreeManager.GitAsync(_root, ["-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-m", "initial"], CancellationToken.None);
        var factory = new ScriptedFactory((index, _, _) => Task.FromResult(index is 1 or 3
            ? new LlmCompletion { ToolCalls = [new ToolCallRequest($"read-{index}", "read_file", """{"path":"source.txt"}""")] }
            : new LlmCompletion { Text = "Read the expected file", FinishReason = "stop" }));
        await using var runtime = Runtime(Config(), factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        runtime.Sessions.Append(parent, ChatMessage.User("Preserve the source file while inspecting it."));
        await runtime.Worktrees.CreateAsync(_root, parent.Header.Id);
        var execution = runtime.Worktrees.Resolve(runtime.Workspace, parent.Header.Id);
        File.WriteAllText(Path.Combine(execution.Root, "source.txt"), "parent worktree content");
        var context = new ToolContext { Workspace = execution, SessionWorkspace = runtime.Workspace,
            Events = runtime.Events, Agent = runtime.ConfigStore.Config.Agent, SessionId = parent.Header.Id, Owner = parent.Header.Id };
        var task = await runtime.SubAgentRunner.StartAsync(new SubAgentTaskRequest("researcher", "Read source.txt", Isolated: isolated), context, CancellationToken.None);
        var id = task["id"]!.GetValue<string>();
        var childId = task["sessionId"]!.GetValue<string>();
        var result = await Finished(runtime, parent.Header.Id, id);
        Assert.Equal("completed", result["status"]!.GetValue<string>());
        Assert.Equal(_root, result["workspace"]!.GetValue<string>());
        Assert.Equal(execution.Root, result["executionWorkspace"]!.GetValue<string>());
        Assert.Equal(_root, result["sessionWorkspace"]!.GetValue<string>());
        var saved = runtime.Sessions.Load(runtime.Workspace, childId)!;
        Assert.NotNull(saved);
        Assert.Equal(_root, saved.Header.Workspace);
        Assert.Contains(saved.Messages, message => message.Text.Contains("Preserve the source file"));
        var expected = isolated ? "baseline content" : "parent worktree content";
        Assert.Contains(expected, Assert.Single(saved.Messages, message => message.Role == ChatRole.Tool).Text);
        Assert.Equal("baseline content", File.ReadAllText(Path.Combine(_root, "source.txt")));

        // The orchestrator can send from the project scope without redirecting the child's checkout.
        await runtime.SubAgentRunner.SendAsync(id, "Read source.txt again.", Context(runtime, parent), CancellationToken.None);
        Assert.Equal("completed", (await Finished(runtime, parent.Header.Id, id))["status"]!.GetValue<string>());
        saved = runtime.Sessions.Load(runtime.Workspace, childId)!;
        Assert.Equal(2, saved.Messages.Count(message => message.Role == ChatRole.Tool));
        Assert.All(saved.Messages.Where(message => message.Role == ChatRole.Tool), message => Assert.Contains(expected, message.Text));
    }

    [Fact]
    public async Task Guidance_CompletionRaceWaitsForRelease_AndChecksParentScope()
    {
        var records = new ExecutionRecordStore(new SeekClawDatabase(Path.Combine(_root, "race.db")));
        await using var manager = new SubAgentTaskManager(records);
        var closed = Signal();
        var finish = Signal();
        await manager.StartAsync("parent", new JsonObject { ["id"] = "child" }, async (queue, ct) =>
        {
            Assert.True(queue.TryCompleteIfEmpty());
            closed.TrySetResult();
            await finish.Task.WaitAsync(ct);
            return new AgentTurnResult("done", false, null);
        }, CancellationToken.None);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => manager.TrySteerAsync("other", "child", "wrong parent", CancellationToken.None));
        var send = manager.TrySteerAsync("parent", "child", "next task", CancellationToken.None);
        Assert.False(send.IsCompleted);
        finish.TrySetResult();
        Assert.Null(await send.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("completed", manager.Get("parent", "child")["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task LegacyChild_ResumesItsExistingWorktreeStorageScope_WithoutCopyingHistory()
    {
        var factory = new ScriptedFactory((_, _, _) => Task.FromResult(new LlmCompletion { Text = "Resumed legacy child", FinishReason = "stop" }));
        await using var runtime = Runtime(Config(), factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var legacyWorkspace = new WorkspaceInfo { Root = Path.Combine(_root, "legacy-worktree"), ProjectKinds = [], ConfigurationRoot = _root };
        Directory.CreateDirectory(legacyWorkspace.Root);
        var child = runtime.Sessions.Create(legacyWorkspace, parentSessionId: parent.Header.Id);
        runtime.Sessions.Append(child, ChatMessage.User("Original legacy assignment"));
        runtime.ExecutionRecords.Put("subagent", "legacy-child", parent.Header.Id, new JsonObject
        {
            ["id"] = "legacy-child", ["parent"] = parent.Header.Id, ["sessionId"] = child.Header.Id,
            ["workspace"] = legacyWorkspace.Root, ["role"] = "researcher", ["mode"] = "readonly",
            ["networkEnabled"] = false, ["status"] = "interrupted"
        });
        var context = new ToolContext { Workspace = legacyWorkspace, SessionWorkspace = runtime.Workspace,
            Events = runtime.Events, Agent = runtime.ConfigStore.Config.Agent, SessionId = parent.Header.Id, Owner = parent.Header.Id };
        var task = await runtime.SubAgentRunner.SendAsync("legacy-child", "Continue existing work.", context, CancellationToken.None);
        Assert.Equal(child.Header.Id, task["sessionId"]!.GetValue<string>());
        Assert.Equal("completed", (await Finished(runtime, parent.Header.Id, "legacy-child"))["status"]!.GetValue<string>());
        Assert.Null(runtime.Sessions.Load(runtime.Workspace, child.Header.Id));
        var saved = runtime.Sessions.Load(legacyWorkspace, child.Header.Id)!;
        Assert.Contains(saved.Messages, message => message.Text == "Original legacy assignment");
        Assert.Contains(saved.Messages, message => message.Text == "Continue existing work.");
    }

    [Fact]
    public async Task Guidance_AcceptedBeforeProviderFailure_RemainsInChildHistoryForResume()
    {
        var entered = Signal();
        var release = Signal();
        var factory = new ScriptedFactory(async (index, _, ct) =>
        {
            if (index == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return new LlmCompletion { ErrorMessage = "upstream response failed", FinishReason = "error" };
            }
            return new LlmCompletion { Text = "Recovered", FinishReason = "stop" };
        });
        await using var runtime = Runtime(Config(), factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var context = Context(runtime, parent);
        var task = await runtime.SubAgentRunner.StartAsync(new SubAgentTaskRequest("general", "Inspect parser"), context, CancellationToken.None);
        var id = task["id"]!.GetValue<string>();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await runtime.SubAgentRunner.SendAsync(id, "Remember to check invalid input.", context, CancellationToken.None);
        release.TrySetResult();
        Assert.Equal("failed", (await Finished(runtime, parent.Header.Id, id))["status"]!.GetValue<string>());
        var child = runtime.Sessions.Load(runtime.Workspace, task["sessionId"]!.GetValue<string>())!;
        Assert.Contains(child.Messages, message => message.Text == "Remember to check invalid input.");
        await runtime.SubAgentRunner.SendAsync(id, "Resume and report.", context, CancellationToken.None);
        Assert.Equal("completed", (await Finished(runtime, parent.Header.Id, id))["status"]!.GetValue<string>());
        Assert.Contains(factory.Requests.Last().Messages, message => message.Text == "Remember to check invalid input.");
    }

    [Fact]
    public async Task Guidance_RejectsAnOverfullQueueWithoutInterruptingTheChild()
    {
        var records = new ExecutionRecordStore(new SeekClawDatabase(Path.Combine(_root, "bounded.db")));
        await using var manager = new SubAgentTaskManager(records);
        var entered = Signal();
        var release = Signal();
        await manager.StartAsync("parent", new JsonObject { ["id"] = "child" }, async (queue, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            Assert.Equal(32, queue.Drain().Count);
            return new AgentTurnResult("done", false, null);
        }, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 32; i++)
            Assert.NotNull(await manager.TrySteerAsync("parent", "child", $"Guidance {i}", CancellationToken.None));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.TrySteerAsync("parent", "child", "Too many", CancellationToken.None));
        Assert.Contains("queue is full", error.Message);
        Assert.Equal("running", manager.Get("parent", "child")["status"]!.GetValue<string>());
        release.TrySetResult();
        Assert.Equal("completed", (await manager.WaitAsync("parent", "child", 1000, CancellationToken.None))["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Ultra_FailoverRebuildsCommanderList_AndInvalidOverrideUsesActualMain()
    {
        var config = Config();
        config.Config.Agent.Mode = "auto";
        config.Config.Routing.Retry.MaxAttempts = 1;
        config.Config.ReasoningPreferences["test/model"] = ReasoningLevel.Ultra;
        config.Config.Providers[0].Models.Add(new ModelConfig { Id = "selected-only", SubAgentEnabled = true });
        var actual = RoutingProvider("actual", new ModelConfig { Id = "primary" },
            new ModelConfig { Id = "legacy" },
            new ModelConfig { Id = "hidden", SubAgentEnabled = false },
            new ModelConfig { Id = new string('z', 200), SubAgentEnabled = true });
        actual.Models.AddRange(Enumerable.Range(0, 15).Select(i => new ModelConfig
        {
            Id = $"option-{i:00}", Alias = i == 0 ? "Quick reader" : null, SubAgentEnabled = true,
        }));
        config.Config.Providers.Add(actual);
        config.Config.Routing.Fallback = ["actual/primary"];

        var issued = false;
        var factory = new ScriptedFactory((_, request, _) =>
        {
            if (request.Provider.Id == "test") throw new LlmException("Selected route is temporarily unavailable", 503);
            if (!request.System!.Contains("# Commander mode", StringComparison.Ordinal))
                return Task.FromResult(new LlmCompletion { Text = "Child findings", FinishReason = "stop" });
            if (issued) return Task.FromResult(new LlmCompletion { Text = "Parent report", FinishReason = "stop" });
            issued = true;
            return Task.FromResult(new LlmCompletion
            {
                ToolCalls = [new ToolCallRequest("delegation", "invoke_subagent",
                    """{"role":"researcher","task":"Review the parser","model":"test/selected-only"}""")],
            });
        });
        await using var runtime = Runtime(config, factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var result = await runtime.Agent.RunTurnAsync(parent, runtime.Workspace, "Review the code", CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal("Parent report", result.Text);
        var selectedRequest = factory.Requests.First(request => request.Provider.Id == "test");
        Assert.Contains("test/selected-only", selectedRequest.System);
        var actualRequest = factory.Requests.First(request => request.Provider.Id == "actual");
        Assert.Equal(ReasoningLevel.Ultra, actualRequest.ReasoningLevel);
        Assert.Contains(actualRequest.Tools, tool => tool.Name == "invoke_subagent");
        Assert.Contains("actual/option-00 (Quick reader)", actualRequest.System);
        Assert.Equal(12, actualRequest.System!.Split('\n').Count(line => line.StartsWith("- actual/option-", StringComparison.Ordinal)));
        Assert.DoesNotContain("actual/option-12", actualRequest.System);
        Assert.DoesNotContain("test/selected-only", actualRequest.System);
        Assert.DoesNotContain("actual/legacy", actualRequest.System);
        Assert.DoesNotContain("actual/hidden", actualRequest.System);
        Assert.DoesNotContain(new string('z', 200), actualRequest.System);
        var child = Assert.Single(factory.Requests, request => request.ReasoningLevel != ReasoningLevel.Ultra);
        Assert.Equal("actual", child.Provider.Id);
        Assert.Equal("primary", child.Model.Id);
        Assert.Equal(ReasoningLevel.Auto, child.ReasoningLevel);
        Assert.DoesNotContain("# Commander mode", child.System);
        Assert.DoesNotContain(child.Tools, tool => tool.Name is "invoke_subagent" or "subagent");
        var task = Assert.Single(runtime.SubAgentTasks.List(parent.Header.Id))!;
        Assert.Equal("delegation", task["sourceToolId"]!.GetValue<string>());
        Assert.Equal("actual/primary", task["model"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("auto", 0, ReasoningLevel.Auto)]
    [InlineData("auto", 0, ReasoningLevel.Ultra)]
    [InlineData("manual", 3, ReasoningLevel.Ultra)]
    public async Task SubAgentConcurrency_TurnUsesSessionWavesAndClearsItsBudget(string approvalMode, int expectedApprovals, ReasoningLevel level)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var entered = Enumerable.Range(0, 3).Select(_ => Signal()).ToArray();
        var release = Enumerable.Range(0, 3).Select(_ => Signal()).ToArray();
        var parentRequests = 0;
        var childRequests = 0;
        var config = Config();
        config.Config.Agent.Mode = "auto";
        var factory = new ScriptedFactory(async (_, request, token) =>
        {
            if (request.Tools.Any(tool => tool.Name == InvokeSubAgentTool.ToolName))
            {
                if (Interlocked.Increment(ref parentRequests) != 1)
                    return new LlmCompletion { Text = "Parent report", FinishReason = "stop" };
                return new LlmCompletion
                {
                    ToolCalls = Enumerable.Range(0, 3).Select(index => new ToolCallRequest($"child-{index}",
                        InvokeSubAgentTool.ToolName, $$"""{"role":"researcher","task":"Check case {{index}}"}""")).ToArray(),
                    FinishReason = "tool_calls",
                };
            }

            var child = Interlocked.Increment(ref childRequests) - 1;
            entered[child].SetResult();
            await release[child].Task.WaitAsync(token);
            return new LlmCompletion { Text = "Child report", FinishReason = "stop" };
        });
        await using var runtime = Runtime(config, factory);
        var parent = runtime.Sessions.Create(runtime.Workspace, approvalMode: approvalMode);
        var approvals = new ConcurrentQueue<ToolApprovalRequest>();
        runtime.Approvals.SetHandler((request, _) =>
        {
            approvals.Enqueue(request);
            return ValueTask.FromResult(ToolApprovalDecision.Allow);
        });
        runtime.SubAgentTasks.SetConcurrency(parent.Header.Id, 1);

        var turn = runtime.Agent.RunTurnAsync(parent, runtime.Workspace, "Inspect three mock cases", ct, level);
        try
        {
            for (var i = 0; i < entered.Length; i++)
            {
                if (await Task.WhenAny(entered[i].Task, turn).WaitAsync(ct) == turn)
                {
                    var earlyResult = await turn;
                    var toolResults = parent.Messages.Where(message => message.Role == ChatRole.Tool)
                        .Select(message => $"{message.ToolCallId}: {message.Text}");
                    Assert.Fail($"Turn completed before child {i} entered. Error: {earlyResult.Error}; text: {earlyResult.Text}; "
                        + $"tool results: {string.Join(" | ", toolResults)}");
                }
                var snapshot = runtime.SubAgentTasks.GetConcurrency(parent.Header.Id);
                Assert.Equal(1, snapshot.Running);
                Assert.Equal(level == ReasoningLevel.Ultra ? i + 1 : (int?)null, snapshot.TurnStarted);
                Assert.Equal(level == ReasoningLevel.Ultra ? entered.Length - i - 1 : 0, snapshot.Waiting);
                release[i].SetResult();
            }
        }
        finally
        {
            foreach (var signal in release) signal.TrySetResult();
            await turn.WaitAsync(ct);
        }

        var finalResult = await turn;
        Assert.Null(finalResult.Error);
        Assert.Equal("Parent report", finalResult.Text);
        var results = parent.Messages.Where(message => message.ToolName == InvokeSubAgentTool.ToolName).ToArray();
        Assert.Equal(new[] { "child-0", "child-1", "child-2" }, results.Select(message => message.ToolCallId));
        Assert.All(results, result => Assert.True(result.ToolSuccess));
        Assert.Equal(expectedApprovals, approvals.Count);
        Assert.All(approvals, approval =>
        {
            Assert.Equal(parent.Header.Id, approval.SessionId);
            Assert.Equal(InvokeSubAgentTool.ToolName, approval.ToolName);
            Assert.Equal(AgentMode.Manual, approval.Mode);
        });
        Assert.Null(runtime.SubAgentTasks.GetConcurrency(parent.Header.Id).TurnStarted);
    }

    [Fact]
    public async Task Ultra_UsesDirectoryDefaultAndPinsChild_WhenTargetRequestFails()
    {
        var config = Config();
        config.Config.Routing.Retry.MaxAttempts = 1;
        config.Config.Providers[0].Models.Add(new ModelConfig { Id = "alternative", Alias = "quick", SubAgentEnabled = true,
            Capabilities = new ModelCapabilities { DefaultReasoningLevel = ReasoningLevel.Ultra },
            CatalogCapabilities = new ModelCatalogCapabilities
            {
                SupportedReasoningLevels = [ReasoningLevel.Low, ReasoningLevel.Medium, ReasoningLevel.Max],
                DefaultReasoningLevel = ReasoningLevel.Low,
            },
        });
        config.Config.ReasoningPreferences["test/alternative"] = ReasoningLevel.Max;
        config.Config.Providers.Add(RoutingProvider("failover", new ModelConfig { Id = "available" }));
        config.Config.Routing.Fallback = ["failover/available"];
        var factory = new ScriptedFactory((_, request, _) => request.Model.Id == "alternative"
            ? throw new LlmException("Child endpoint timed out", 503)
            : Task.FromResult(new LlmCompletion { Text = "unexpected", FinishReason = "stop" }));
        await using var runtime = Runtime(config, factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var context = Context(runtime, parent, invokedModel: runtime.Models.Resolve("test/model"), reasoning: ReasoningLevel.Ultra);
        var task = await runtime.SubAgentRunner.StartAsync(new SubAgentTaskRequest("researcher", "Analyze parser", "quick"),
            context, CancellationToken.None);
        var record = await Finished(runtime, parent.Header.Id, task["id"]!.GetValue<string>());
        Assert.Equal("failed", record["status"]!.GetValue<string>());
        Assert.Equal("test/alternative", record["model"]!.GetValue<string>());
        var attempt = Assert.Single(factory.Requests);
        Assert.Equal("alternative", attempt.Model.Id);
        Assert.Equal(ReasoningLevel.Low, attempt.ReasoningLevel);
        Assert.DoesNotContain("# Commander mode", attempt.System);
    }

    [Theory]
    [InlineData("other/vendor/legacy", ReasoningLevel.High, "other/vendor/legacy")]
    [InlineData("other/vendor/legacy", ReasoningLevel.Ultra, "test/model")]
    [InlineData("other/disabled", ReasoningLevel.High, "test/model")]
    [InlineData("off/legacy", ReasoningLevel.High, "test/model")]
    [InlineData("other/missing", ReasoningLevel.High, "test/model")]
    [InlineData("ambiguous", ReasoningLevel.Ultra, "test/model")]
    public async Task Delegation_ValidatesTargetAndRecordsActualModelThroughContinuation(
        string target, ReasoningLevel reasoning, string expected)
    {
        var config = Config();
        config.Config.Providers[0].Models.AddRange([
            new ModelConfig { Id = "one", Alias = "ambiguous", SubAgentEnabled = true },
            new ModelConfig { Id = "two", Alias = "ambiguous", SubAgentEnabled = true },
        ]);
        config.Config.Providers.Add(RoutingProvider("other", new ModelConfig { Id = "vendor/legacy" },
            new ModelConfig { Id = "disabled", SubAgentEnabled = false },
            new ModelConfig { Id = "different-model", Alias = "disabled" }));
        var disabledProvider = RoutingProvider("off", new ModelConfig { Id = "legacy", SubAgentEnabled = true });
        disabledProvider.Enabled = false;
        config.Config.Providers.Add(disabledProvider);
        var factory = new ScriptedFactory((_, _, _) => Task.FromResult(new LlmCompletion { Text = "Done", FinishReason = "stop" }));
        await using var runtime = Runtime(config, factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var context = Context(runtime, parent, invokedModel: runtime.Models.Resolve("test/model"), reasoning: reasoning);
        var task = await runtime.SubAgentRunner.StartAsync(new SubAgentTaskRequest("researcher", "Review source", target),
            context, CancellationToken.None);
        var id = task["id"]!.GetValue<string>();
        Assert.Equal(expected, (await Finished(runtime, parent.Header.Id, id))["model"]!.GetValue<string>());
        await runtime.SubAgentRunner.SendAsync(id, "Check another path", context, CancellationToken.None, target);
        var record = await Finished(runtime, parent.Header.Id, id);
        Assert.Equal("completed", record["status"]!.GetValue<string>());
        Assert.Equal(expected, record["model"]!.GetValue<string>());
        Assert.Equal(new[] { expected, expected }, factory.Requests.Select(request => $"{request.Provider.Id}/{request.Model.Id}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ultra_NoToolCapability_DiscardsForgedToolsAndPromptsForTextOnce(bool repeatsForgery)
    {
        var config = Config();
        config.Config.Agent.Mode = "auto";
        config.Config.Providers[0].Models[0].Capabilities.ToolCalling = false;
        config.Config.Providers[0].Models.Add(new ModelConfig { Id = "option", SubAgentEnabled = true });
        var factory = new ScriptedFactory((index, _, _) => Task.FromResult(index == 1 || (index == 2 && repeatsForgery)
            ? new LlmCompletion { ToolCalls = [new ToolCallRequest($"forged-{index}", "invoke_subagent",
                """{"role":"general","task":"This provider call must never execute"}""")], FinishReason = "tool_calls" }
            : new LlmCompletion { Text = "Done", FinishReason = "stop" }));
        await using var runtime = Runtime(config, factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var result = await runtime.Agent.RunTurnAsync(parent, runtime.Workspace, "Review the source", CancellationToken.None,
            reasoningLevel: ReasoningLevel.Ultra);
        Assert.Null(result.Error);
        if (!repeatsForgery) Assert.Equal("Done", result.Text);
        Assert.Empty(runtime.SubAgentTasks.List(parent.Header.Id));
        var requests = factory.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.All(requests, request =>
        {
            Assert.Equal(ReasoningLevel.Ultra, request.ReasoningLevel);
            Assert.DoesNotContain("Optional child model IDs", request.System);
            Assert.Empty(request.Tools);
            Assert.DoesNotContain(request.Messages, message => message.Role == ChatRole.Tool || message.ToolCalls is { Count: > 0 });
        });
        Assert.Single(requests[1].Messages, message => message.Role == ChatRole.User
            && message.Text.Contains("This model cannot call tools", StringComparison.Ordinal));
        Assert.DoesNotContain(parent.Messages, message => message.Role == ChatRole.Tool || message.ToolCalls is { Count: > 0 });
    }

    [Fact]
    public async Task Ultra_FollowupRevalidatesPreviouslyEligibleModel_AndUsesActualMainWhenDisabled()
    {
        var config = Config();
        var model = new ModelConfig { Id = "temporary", SubAgentEnabled = true };
        config.Config.Providers[0].Models.Add(model);
        var factory = new ScriptedFactory((_, _, _) => Task.FromResult(new LlmCompletion { Text = "Done", FinishReason = "stop" }));
        await using var runtime = Runtime(config, factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var context = Context(runtime, parent, invokedModel: runtime.Models.Resolve("test/model"), reasoning: ReasoningLevel.Ultra);
        var task = await runtime.SubAgentRunner.StartAsync(new SubAgentTaskRequest("researcher", "Inspect source", "test/temporary"),
            context, CancellationToken.None);
        var id = task["id"]!.GetValue<string>();
        Assert.Equal("test/temporary", (await Finished(runtime, parent.Header.Id, id))["model"]!.GetValue<string>());

        model.SubAgentEnabled = false;
        await runtime.SubAgentRunner.SendAsync(id, "Continue reviewing", context, CancellationToken.None);
        var record = await Finished(runtime, parent.Header.Id, id);
        Assert.Equal("completed", record["status"]!.GetValue<string>());
        Assert.Equal("test/model", record["model"]!.GetValue<string>());
        Assert.Equal(new[] { "temporary", "model" }, factory.Requests.Select(request => request.Model.Id));
    }

    [Fact]
    public async Task OrdinaryChild_RecordsSuccessfulFailoverAndRejectsFurtherDelegation()
    {
        var config = Config();
        config.Config.Routing.Retry.MaxAttempts = 1;
        config.Config.Providers.Add(RoutingProvider("other", new ModelConfig { Id = "candidate" }));
        config.Config.Providers.Add(RoutingProvider("last", new ModelConfig { Id = "worker" }));
        config.Config.Routing.Fallback = ["last/worker"];
        var delegated = false;
        var factory = new ScriptedFactory((_, request, _) =>
        {
            if (request.Provider.Id == "other") throw new LlmException("Child route unavailable", 503);
            if (delegated) return Task.FromResult(new LlmCompletion { Text = "Done", FinishReason = "stop" });
            delegated = true;
            return Task.FromResult(new LlmCompletion
            {
                ToolCalls = [new ToolCallRequest("recursive", "subagent",
                    """{"action":"spawn","task":"Spawn another child"}""")],
            });
        });
        await using var runtime = Runtime(config, factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var context = Context(runtime, parent, invokedModel: runtime.Models.Resolve("test/model"));
        var task = await runtime.SubAgentRunner.StartAsync(new SubAgentTaskRequest("general", "Review source", "other/candidate"),
            context, CancellationToken.None);
        var record = await Finished(runtime, parent.Header.Id, task["id"]!.GetValue<string>());
        Assert.Equal("completed", record["status"]!.GetValue<string>());
        Assert.Equal("last/worker", record["model"]!.GetValue<string>());
        var childId = record["sessionId"]!.GetValue<string>();
        Assert.Empty(runtime.SubAgentTasks.List(childId));
        var transcript = runtime.Sessions.Load(runtime.Workspace, childId)!;
        Assert.Contains(transcript.Messages, message => message.Role == ChatRole.Tool && !message.ToolSuccess
            && message.Text.Contains("Unknown tool: subagent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ParallelDispatch_CorrelatesOwnedToolsAndPersistedBatchesAcrossTurns()
    {
        var config = Config();
        config.Config.Agent.Mode = "auto";
        var parentCalls = 0;
        var factory = new ScriptedFactory((index, request, _) =>
        {
            if (request.Tools.Any(tool => tool.Name == "invoke_subagent"))
                return Task.FromResult(Interlocked.Increment(ref parentCalls) % 2 == 1
                    ? new LlmCompletion { ToolCalls = [
                        new("dispatch-a", "invoke_subagent", """{"role":"coder","task":"Write alpha"}"""),
                        new("dispatch-b", "invoke_subagent", """{"role":"coder","task":"Write beta"}""")] }
                    : new LlmCompletion { Text = "Parent finished" });
            var path = request.Messages.Last(message => message.Role == ChatRole.User).Text.EndsWith("alpha", StringComparison.Ordinal)
                ? "alpha.txt" : "beta.txt";
            return Task.FromResult(request.Messages.Any(message => message.Role == ChatRole.Tool)
                ? new LlmCompletion { Text = "Child finished " + new string('x', 8_200) }
                : new LlmCompletion { ToolCalls = [new("child-write", "write_file",
                    new JsonObject { ["path"] = path, ["content"] = $"test output {index}" }.ToJsonString())] });
        });
        await using var runtime = Runtime(config, factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        using var subscription = runtime.Events.Subscribe();
        foreach (var instruction in new[] { "First dispatch", "Second dispatch" })
            Assert.Null((await runtime.Agent.RunTurnAsync(parent, runtime.Workspace, instruction, CancellationToken.None)).Error);

        var events = new List<RuntimeEvent>();
        while (subscription.Reader.TryRead(out var evt)) events.Add(evt);
        Assert.DoesNotContain(events, evt => evt is FileDiffEvent);
        var starts = events.OfType<SubAgentStartedEvent>().ToArray();
        Assert.Equal(4, starts.Length);
        Assert.Equal(2, starts.Select(evt => evt.BatchId).Distinct().Count());
        Assert.All(starts.GroupBy(evt => evt.BatchId), batch => Assert.Equal(2, batch.Count()));

        var api = new DaemonAdminApi(runtime, runtime.Workspace, new FileLockCoordinator());
        JsonNode GetSession(string id) => JsonNode.Parse(api.GetSession(new JsonObject { ["id"] = id }))!;
        var history = GetSession(parent.Header.Id);
        var records = history["subAgentTasks"]!.AsArray();
        Assert.Equal(4, records.Count);
        foreach (var start in starts)
        {
            Assert.Equal(start.SourceToolId, start.RunId);
            var record = Assert.Single(records, record => (string?)record!["subAgentId"] == start.SubAgentId)!;
            Assert.Equal(start.BatchId, (string?)record["batchId"]);
            Assert.Equal(start.RunId, (string?)record["runId"]);
            Assert.Equal(start.ChildSessionId, (string?)record["childSessionId"]);
            Assert.Equal("completed", (string?)record["status"]);
            Assert.False(record.AsObject().ContainsKey("output"));
            var batchMessage = Assert.Single(history["messages"]!.AsArray(), message => (string?)message!["toolBatchId"] == start.BatchId)!;
            Assert.Contains(batchMessage["toolCalls"]!.AsArray(), call => (string?)call!["id"] == start.SourceToolId);
            var child = GetSession(start.ChildSessionId!);
            Assert.Contains(child["messages"]!.AsArray(), message => (string?)message!["subAgentRunId"] == start.RunId);
            var progress = events.OfType<SubAgentProgressEvent>().Where(evt => evt.SubAgentId == start.SubAgentId).ToArray();
            var toolEvents = progress.Where(evt => evt.Tool is not null).ToArray();
            Assert.Equal(new[] { "tool_start", "file_diff", "tool_done" }, toolEvents.Select(evt => evt.Kind));
            Assert.All(toolEvents, evt =>
            {
                var payload = DaemonServer.SubAgentPayload(evt).Details;
                Assert.Equal(start.BatchId, (string?)payload["batchId"]);
                Assert.Equal(start.RunId, (string?)payload["runId"]);
                Assert.Equal(start.ChildSessionId, (string?)payload["childSessionId"]);
                Assert.Equal("child-write", (string?)payload["tool"]!["callId"]);
            });
            var finishedTool = toolEvents[^1].Tool!;
            Assert.Equal(start.TaskPrompt.EndsWith("alpha", StringComparison.Ordinal) ? "alpha.txt" : "beta.txt", finishedTool.FilePath);
            Assert.Contains("+test output", finishedTool.Diff);
            Assert.Equal("done", finishedTool.State);
            var done = Assert.Single(events.OfType<SubAgentCompletedEvent>(), evt => evt.SubAgentId == start.SubAgentId);
            Assert.Equal(start.ChildSessionId, done.ChildSessionId);
            Assert.Equal("test/model", done.ModelRef);
            var donePayload = DaemonServer.SubAgentPayload(done).Details;
            Assert.False((bool?)donePayload["cancelled"]);
            var output = (string?)donePayload["output"];
            Assert.StartsWith("Child finished ", output);
            Assert.Equal(8_192, output!.Length);
            Assert.EndsWith("…", output);
            Assert.Equal(start.Timestamp.ToUnixTimeMilliseconds(), (long?)DaemonServer.SubAgentPayload(start).Details["startedAt"]);
        }
    }

    [Fact]
    public async Task CancelledSubAgent_PublishesDistinctCancellationAndRunIdentity()
    {
        var entered = Signal();
        var release = Signal();
        var factory = new ScriptedFactory(async (_, _, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new LlmCompletion { Text = "Unexpected completion" };
        });
        await using var runtime = Runtime(Config(), factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        using var subscription = runtime.Events.Subscribe();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task = await runtime.SubAgentRunner.StartAsync(new("researcher", "Inspect the files"), Context(runtime, parent), timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        var record = await runtime.SubAgentTasks.CancelAsync(parent.Header.Id, (string)task["id"]!, timeout.Token);
        Assert.Equal("cancelled", (string?)record["status"]);
        var events = new List<RuntimeEvent>();
        while (subscription.Reader.TryRead(out var evt)) events.Add(evt);
        var done = Assert.Single(events.OfType<SubAgentCompletedEvent>());
        var details = DaemonServer.SubAgentPayload(done).Details;
        Assert.True((bool?)details["cancelled"]);
        Assert.False((bool?)details["success"]);
        Assert.Equal((string?)task["runId"], (string?)details["runId"]);
        Assert.Equal("test/model", (string?)details["model"]);
    }

    [Fact]
    public async Task Concurrency_ParallelStartsReserveBeforePreparation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var records = new ExecutionRecordStore(new SeekClawDatabase(Path.Combine(_root, "limits.db")));
        await using var manager = new SubAgentTaskManager(records);
        const int contenders = 16;
        var start = Signal();
        var everyoneDecided = Signal();
        var finishPreparation = Signal();
        var decided = 0;
        void Decided()
        {
            if (Interlocked.Increment(ref decided) == contenders) everyoneDecided.SetResult();
        }
        var attempts = Enumerable.Range(0, contenders).Select(i => Task.Run(async () =>
        {
            await start.Task.WaitAsync(timeout.Token);
            try
            {
                await manager.StartAsync("shared-session", async ct =>
                {
                    Decided();
                    await finishPreparation.Task.WaitAsync(ct);
                    return new SubAgentTaskManager.StartPlan(new JsonObject { ["id"] = $"child-{i}" },
                        (_, _) => Task.FromResult(new AgentTurnResult("done", false, null)));
                }, timeout.Token);
                return null;
            }
            catch (SubAgentBusyException ex)
            {
                Decided();
                return ex.Message;
            }
        })).ToArray();

        start.SetResult();
        await everyoneDecided.Task.WaitAsync(timeout.Token);
        finishPreparation.SetResult();
        var results = await Task.WhenAll(attempts).WaitAsync(timeout.Token);
        Assert.Equal(SubAgentTaskManager.DefaultConcurrentRunsPerParent, results.Count(result => result is null));
        Assert.All(results.OfType<string>(), reason => Assert.Contains("parent session", reason));
        Assert.Equal(SubAgentTaskManager.DefaultConcurrentRunsPerParent, records.List("subagent").Count);
    }

    [Fact]
    public async Task Concurrency_SameProviderDoesNotBlockOtherSessionsOrSavedResume()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var config = Config();
        var formerTarget = new ModelConfig { Id = "former" };
        config.Config.Providers.Add(RoutingProvider("other", formerTarget, new ModelConfig { Id = "available" }));
        config.Config.Providers[0].Models.Add(new ModelConfig { Id = "alternative", SubAgentEnabled = true });
        var blocked = Signal();
        var factory = new ScriptedFactory(async (index, _, ct) =>
        {
            if (index != 1) await blocked.Task.WaitAsync(ct);
            return new LlmCompletion { Text = "Done", FinishReason = "stop" };
        });
        await using var runtime = Runtime(config, factory);
        var primary = runtime.Models.Resolve("test/model");
        var runner = runtime.SubAgentRunner;
        var resumeParent = runtime.Sessions.Create(runtime.Workspace);
        var resumeContext = Context(runtime, resumeParent, invokedModel: primary);
        var former = await runner.StartAsync(new("researcher", "Initial task", "other/former"), resumeContext, timeout.Token);
        var formerId = former["id"]!.GetValue<string>();
        Assert.Equal("other/former", (string?)(await Finished(runtime, resumeParent.Header.Id, formerId))["model"]);
        formerTarget.SubAgentEnabled = false;

        for (var i = 0; i < 9; i++)
        {
            var parent = runtime.Sessions.Create(runtime.Workspace);
            var reasoning = i % 2 == 0 ? ReasoningLevel.Auto : ReasoningLevel.Ultra;
            var task = await runner.StartAsync(new("researcher", "Hold one session slot", i % 2 == 0 ? "TEST/ALTERNATIVE" : "test/model"),
                Context(runtime, parent, invokedModel: primary, reasoning: reasoning), timeout.Token);
            Assert.Equal("running", (string?)task["status"]);
        }

        var ultra = Context(runtime, resumeParent, invokedModel: primary, reasoning: ReasoningLevel.Ultra);
        var spawn = await runner.StartAsync(new("researcher", "Ultra must fall back", "other/available"), ultra, timeout.Token);
        Assert.Equal("test/model", (string?)spawn["model"]);
        var resumed = await runner.SendAsync(formerId, "Use the saved route", resumeContext, timeout.Token);
        Assert.Equal("test/model", (string?)resumed["model"]);
        Assert.Equal("other/former", (string?)Assert.Single(resumed["runs"]!.AsArray())!["model"]);
        var other = await runner.StartAsync(new("researcher", "Non-Ultra cross-provider route", "other/available"), resumeContext, timeout.Token);
        Assert.Equal("other/available", (string?)other["model"]);
        for (var i = 0; i < SubAgentTaskManager.DefaultConcurrentRunsPerParent - 3; i++)
            await runner.StartAsync(new("researcher", "Fill parent session slots", "test/model"), resumeContext, timeout.Token);
        var busy = await Assert.ThrowsAsync<SubAgentBusyException>(() =>
            runner.StartAsync(new("researcher", "Overflow in same parent"), ultra, timeout.Token));
        Assert.Contains($"parent session is busy ({SubAgentTaskManager.DefaultConcurrentRunsPerParent}", busy.Message);
        blocked.SetResult();
    }

    [Fact]
    public async Task Concurrency_BusyBackupProviderStillAllowsFailoverAndDirectRuns()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var config = Config();
        config.Config.Routing.Retry.MaxAttempts = 1;
        config.Config.Routing.FailoverEnabled = true;
        config.Config.Providers.Add(RoutingProvider("backup", new ModelConfig { Id = "model" }));
        config.Config.Routing.Fallback = ["backup/model"];
        var release = Signal();
        const int directRuns = 5;
        var directStarted = Signal();
        var failedOver = Signal();
        var downstreamCalls = 0;
        var factory = new ScriptedFactory(async (_, request, ct) =>
        {
            if (request.Provider.Id == "test") throw new LlmException("Initial endpoint unavailable", 503);
            var count = Interlocked.Increment(ref downstreamCalls);
            if (count == directRuns) directStarted.SetResult();
            if (count == directRuns + 1) failedOver.SetResult();
            await release.Task.WaitAsync(ct);
            return new LlmCompletion { Text = "Done", FinishReason = "stop" };
        });
        await using var runtime = Runtime(config, factory);
        var runner = runtime.SubAgentRunner;
        var primary = runtime.Models.Resolve("test/model");
        for (var i = 0; i < directRuns; i++)
        {
            var directParent = runtime.Sessions.Create(runtime.Workspace);
            await runner.StartAsync(new("researcher", "Hold a direct backup slot", "backup/model"),
                Context(runtime, directParent, invokedModel: primary), timeout.Token);
        }
        await directStarted.Task.WaitAsync(timeout.Token);

        var parent = runtime.Sessions.Create(runtime.Workspace);
        var context = Context(runtime, parent, invokedModel: primary);
        var task = await runner.StartAsync(new("researcher", "Fail over from the initial route"), context, timeout.Token);
        Assert.Equal("test/model", (string?)task["model"]);
        Assert.False((bool)task["pinnedModel"]!);
        await failedOver.Task.WaitAsync(timeout.Token);
        var direct = await runner.StartAsync(new("researcher", "Request a direct backup slot", "backup/model"), context, timeout.Token);
        Assert.Equal("backup/model", (string?)direct["model"]);

        release.SetResult();
        var record = await Finished(runtime, parent.Header.Id, (string)task["id"]!);
        Assert.Equal("completed", (string?)record["status"]);
        Assert.Equal("backup/model", (string?)record["model"]);
    }

    [Fact]
    public async Task Concurrency_ParentUsesSessionAcrossTurnsAndRerouteWaitsForCurrentRun()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await WorktreeManager.GitAsync(_root, ["init"], timeout.Token);
        await WorktreeManager.GitAsync(_root,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "--allow-empty", "-m", "initial"], timeout.Token);
        var worktreesBefore = await WorktreeManager.GitAsync(_root, ["worktree", "list", "--porcelain"], timeout.Token);
        var config = Config();
        config.Config.Providers.Add(RoutingProvider("other", new ModelConfig { Id = "available" }));
        var blocked = Signal();
        var factory = new ScriptedFactory(async (_, _, ct) =>
        {
            await blocked.Task.WaitAsync(ct);
            return new LlmCompletion { Text = "Done", FinishReason = "stop" };
        });
        await using var runtime = Runtime(config, factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var runner = runtime.SubAgentRunner;
        var context = Context(runtime, parent);
        var first = await runner.StartAsync(new("researcher", "Original run"), context, timeout.Token);
        for (var i = 1; i < SubAgentTaskManager.DefaultConcurrentRunsPerParent; i++)
            await runner.StartAsync(new("researcher", "Hold parent slot"), context, timeout.Token);

        var nextTurn = Context(runtime, parent, owner: "different-turn-owner");
        var childCountBefore = CountChildSessions(runtime);
        var busy = await runner.ExecuteSubTaskAsync(new("researcher", "Busy synchronous request", "other/available"),
            nextTurn, timeout.Token);
        Assert.False(busy.Success);
        Assert.Contains("parent session", busy.Error);
        var control = new SubAgentControlTool(runtime.Prompts, runner, runtime.SubAgentTasks);
        var rejected = await control.ExecuteAsync(new JsonObject
        {
            ["action"] = "spawn", ["task"] = "Busy isolated request", ["model"] = "other/available", ["worktree"] = true,
        }, nextTurn, timeout.Token);
        Assert.False(rejected.Success);
        Assert.Contains("parent session", rejected.Output);
        Assert.Equal(SubAgentTaskManager.DefaultConcurrentRunsPerParent, runtime.SubAgentTasks.List(parent.Header.Id).Count);
        Assert.Equal(childCountBefore, CountChildSessions(runtime));
        Assert.Empty(runtime.Worktrees.List());
        Assert.Equal(worktreesBefore, await WorktreeManager.GitAsync(_root, ["worktree", "list", "--porcelain"], timeout.Token));

        var separateParent = runtime.Sessions.Create(runtime.Workspace);
        await runner.StartAsync(new("researcher", "Another session", "other/available"),
            Context(runtime, separateParent, owner: "different-turn-owner"), timeout.Token);
        var id = first["id"]!.GetValue<string>();
        var reroute = runner.SendAsync(id, "Change route after the original run", nextTurn, timeout.Token, "other/available");
        Assert.False(reroute.IsCompleted);
        await runtime.SubAgentTasks.CancelAsync(parent.Header.Id, id, timeout.Token);
        var resumed = await reroute.WaitAsync(timeout.Token);
        Assert.Equal("other/available", (string?)resumed["model"]);
        Assert.Equal("cancelled", (string?)Assert.Single(resumed["runs"]!.AsArray())!["status"]);
        blocked.SetResult();
    }

    [Fact]
    public async Task Concurrency_FailedWorktreeStartupDoesNotLeaveAChildOrConsumeCapacity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var factory = new ScriptedFactory((_, _, _) => Task.FromResult(new LlmCompletion { Text = "Done", FinishReason = "stop" }));
        await using var runtime = Runtime(Config(), factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var runner = runtime.SubAgentRunner;
        var context = Context(runtime, parent);
        for (var i = 0; i <= SubAgentTaskManager.DefaultConcurrentRunsPerParent; i++)
            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.StartAsync(
                new("researcher", "Isolated startup outside a repository", Isolated: true), context, timeout.Token));
        Assert.Empty(runtime.SubAgentTasks.List(parent.Header.Id));
        Assert.Equal(0L, CountChildSessions(runtime));
        var task = await runner.StartAsync(new("researcher", "Retry without worktree"), context, timeout.Token);
        Assert.Equal("completed", (string?)(await Finished(runtime, parent.Header.Id, (string)task["id"]!))["status"]);
    }

    [Fact]
    public async Task Concurrency_CancelledPreparationAndRejectedRecordReleaseAllReservations()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var records = new ExecutionRecordStore(new SeekClawDatabase(Path.Combine(_root, "limits.db")));
        await using var manager = new SubAgentTaskManager(records);
        const string parent = "session";

        var release = Signal();
        SubAgentTaskManager.StartPlan Plan(string id) => new(new JsonObject { ["id"] = id }, async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return new AgentTurnResult("done", false, null);
        });

        records.Put("subagent", "foreign", "other", new JsonObject { ["id"] = "foreign", ["parent"] = "other" });
        var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.StartAsync(parent, _ => Task.FromResult(Plan("foreign")), timeout.Token));
        Assert.Contains("another conversation", invalid.Message);
        using var cancelStartup = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var enteredPreparation = Signal();
        var pending = manager.StartAsync(parent, async ct =>
        {
            enteredPreparation.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Plan("cancelled");
        }, cancelStartup.Token);
        await enteredPreparation.Task.WaitAsync(timeout.Token);
        cancelStartup.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Null(records.Get("subagent", "cancelled"));

        for (var i = 0; i < SubAgentTaskManager.DefaultConcurrentRunsPerParent; i++)
            await manager.StartAsync(parent, _ => Task.FromResult(Plan($"child-{i}")), timeout.Token);
        await manager.StartAsync("other-session", _ => Task.FromResult(Plan("another-child")), timeout.Token);
        Assert.Equal(SubAgentTaskManager.DefaultConcurrentRunsPerParent, manager.List(parent).Count);
        release.SetResult();
    }

    private static long CountChildSessions(SeekClawRuntime runtime)
    {
        using var connection = runtime.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sessions WHERE parent_session_id IS NOT NULL";
        return (long)command.ExecuteScalar()!;
    }

    private static ProviderConfig RoutingProvider(string id, params ModelConfig[] models) => new()
    {
        Id = id, Kind = "openai", BaseUrl = $"https://{id}.invalid/v1", Models = [.. models],
    };

    private ConfigStore Config()
    {
        var config = new ConfigStore(Path.Combine(_root, "config.json"), Path.Combine(_root, "state.json"));
        config.Config.Providers.Clear();
        config.Config.Providers.Add(new ProviderConfig { Id = "test", Kind = "openai", BaseUrl = "https://test.invalid/v1",
            Models = [new ModelConfig { Id = "model", ContextWindow = 128_000, MaxOutput = 512 }] });
        config.Config.Provider = "test";
        config.Config.Model = "model";
        config.Config.Routing.Fallback = ["test/model"];
        config.Config.Agent.EnableCrossSessionMemory = false;
        config.Config.Agent.AutoVerify = false;
        return config;
    }

    private SeekClawRuntime Runtime(IConfigStore config, ILlmClientFactory factory)
    {
        var database = new SeekClawDatabase(Path.Combine(_root, "data.db"));
        return SeekClawRuntime.CreateIsolated(new WorkspaceInfo { Root = _root, ProjectKinds = [] }, configureServices: services =>
        {
            services.AddSingleton(config);
            services.AddSingleton(database);
            services.AddSingleton(new WorktreeManager(new ExecutionRecordStore(database), new WorkspaceManager(), Path.Combine(_root, "managed")));
            services.AddSingleton(factory);
        });
    }

    private static ToolContext Context(SeekClawRuntime runtime, AgentSession parent, bool networkEnabled = true,
        IToolApprovalGate? approval = null, ModelInfo? invokedModel = null, ReasoningLevel reasoning = ReasoningLevel.Auto, string? owner = null) => new()
    {
        Workspace = runtime.Workspace, SessionWorkspace = runtime.Workspace, Events = runtime.Events, Agent = runtime.ConfigStore.Config.Agent,
        SessionId = parent.Header.Id, Owner = owner ?? parent.Header.Id, NetworkEnabled = networkEnabled, ApprovalGate = approval,
        InvokedModel = invokedModel, ReasoningSelection = reasoning,
    };

    private static async Task<JsonObject> Finished(SeekClawRuntime runtime, string parent, string id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        JsonObject record;
        do { record = await runtime.SubAgentTasks.WaitAsync(parent, id, 1000, timeout.Token); }
        while (record["status"]?.GetValue<string>() == "running");
        return record;
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class BlockingApprovalGate(TaskCompletionSource entered, TaskCompletionSource release) : IToolApprovalGate
    {
        public async ValueTask<ToolApprovalDecision> RequestAsync(ToolApprovalRequest request, CancellationToken ct)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return ToolApprovalDecision.Allow;
        }
    }

    private sealed class ScriptedFactory(Func<int, LlmRequest, CancellationToken, Task<LlmCompletion>> complete) : ILlmClientFactory
    {
        private int _invocations;
        public ConcurrentQueue<LlmRequest> Requests { get; } = new();
        public ILlmClient GetClient(string kind) => new Client(this);
        private Task<LlmCompletion> CompleteAsync(int index, LlmRequest request, CancellationToken ct) => complete(index, request, ct);
        private sealed class Client(ScriptedFactory factory) : ILlmClient
        {
            public string Kind => "openai";
            public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
            {
                factory.Requests.Enqueue(request);
                var result = await factory.CompleteAsync(Interlocked.Increment(ref factory._invocations), request, ct);
                yield return new LlmCompleted(result);
            }
        }
    }
}
