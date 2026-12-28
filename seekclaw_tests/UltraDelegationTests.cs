using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.SubAgents;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed partial class UltraDelegationTests : IDisposable
{
    private const string BatchPrefix = "internal:ultra:";
    private const string FindingsPrefix = ">>> [System Directive: Ultra delegation findings]";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "seekclaw-ultra-delegation", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(1, 1, null)]
    [InlineData(3, 3, null)]
    [InlineData(4, 4, null)]
    [InlineData(10, 10, null)]
    [InlineData(11, 10, null)]
    [InlineData(12, 12, 12)]
    public async Task ExplicitBatch_RunsOnlySelectedChildrenWithinConcurrencyAndTurnLimits(int requested, int accepted, int? limit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var firstWaveEntered = Signal();
        var releaseFirstWave = Signal();
        var effectiveLimit = limit ?? SubAgentTaskManager.DefaultConcurrentRunsPerParent;
        var firstWaveSize = Math.Min(accepted, effectiveLimit);
        var childCount = 0;
        var parentCount = 0;
        var calls = Enumerable.Range(1, requested).Select(index => Invoke($"delegate-{index}", $"Inspect parser case {index}")).ToArray();
        const string introduction = "I will review the selected parser cases.";
        const string evidence = "Invalid records are rejected before indexing.";
        var factory = new ScriptedFactory(async (request, ct) =>
        {
            if (request.ReasoningLevel == ReasoningLevel.Ultra)
                return Interlocked.Increment(ref parentCount) == 1
                    ? Calls(calls) with { Text = introduction }
                    : Reply("Synthesized answer");

            if (Interlocked.Increment(ref childCount) == firstWaveSize) firstWaveEntered.TrySetResult();
            await releaseFirstWave.Task.WaitAsync(ct);
            return Reply(evidence);
        });
        await using var runtime = CreateRuntime(factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        if (limit is not null) runtime.SubAgentTasks.SetConcurrency(parent.Header.Id, limit);
        var running = runtime.Agent.RunTurnAsync(parent, runtime.Workspace, "Review the parser", timeout.Token,
            reasoningLevel: ReasoningLevel.Ultra);
        try
        {
            await firstWaveEntered.Task.WaitAsync(timeout.Token);
            Assert.Equal(firstWaveSize, Volatile.Read(ref childCount));
        }
        finally
        {
            releaseFirstWave.TrySetResult();
        }

        var result = await running.WaitAsync(timeout.Token);
        Assert.False(result.Cancelled);
        Assert.Null(result.Error);
        Assert.Equal("Synthesized answer", result.Text);
        var children = factory.Requests.Where(request => request.ReasoningLevel != ReasoningLevel.Ultra).ToArray();
        Assert.Equal(accepted, children.Length);
        Assert.All(children, child =>
        {
            Assert.Equal(ReasoningLevel.Auto, child.ReasoningLevel);
            Assert.Null(child.UltraClock);
            Assert.DoesNotContain(child.Tools, tool => tool.Name == "ultra_wait");
            Assert.DoesNotContain("# Persistent execution", child.System);
            Assert.Contains(child.Messages, message => message.Text.Contains("Review the parser", StringComparison.Ordinal));
            Assert.DoesNotContain(child.Tools, tool => tool.Name is "invoke_subagent" or "subagent" or "write_file" or "edit_file" or "exec_command");
        });

        var saved = runtime.Sessions.Load(runtime.Workspace, parent.Header.Id)!;
        AssertPairedBatch(saved.Messages);
        var records = runtime.SubAgentTasks.List(parent.Header.Id);
        Assert.Equal(accepted, records.Count);
        var batch = Assert.Single(saved.Messages, message => message.ToolCalls is { Count: > 0 });
        foreach (var call in calls.Take(accepted))
        {
            var record = Assert.Single(records, entry => entry!["sourceToolId"]!.GetValue<string>() == call.Id)!;
            Assert.Equal(batch.ToolBatchId, record["batchId"]!.GetValue<string>());
            Assert.Equal("researcher", record["role"]!.GetValue<string>());
            Assert.Equal("completed", record["status"]!.GetValue<string>());
            Assert.NotNull(runtime.Sessions.Load(runtime.Workspace, record["sessionId"]!.GetValue<string>()));
        }

        var parentRequests = factory.Requests.Where(request => request.ReasoningLevel == ReasoningLevel.Ultra).ToArray();
        Assert.Equal(2, parentRequests.Length);
        Assert.Contains($"{Math.Max(10, effectiveLimit)} new sub-agents per turn and {effectiveLimit} at a time", parentRequests[0].System);
        AssertPairedBatch(parentRequests[1].Messages);
        Assert.Equal(200, saved.LatestTurnUsage?.TotalInputTokens);

        void AssertPairedBatch(IEnumerable<ChatMessage> messages)
        {
            var batch = Assert.Single(messages, message => message.ToolCalls is { Count: > 0 });
            Assert.Equal(ChatRole.Assistant, batch.Role);
            Assert.Equal(introduction, batch.Text);
            Assert.False(string.IsNullOrWhiteSpace(batch.ToolBatchId));
            Assert.DoesNotContain(messages, message => message.ToolBatchId?.StartsWith(BatchPrefix, StringComparison.Ordinal) == true);
            Assert.Equal(calls.Select(call => call.Id), batch.ToolCalls!.Select(call => call.Id));
            var results = messages.SkipWhile(message => message != batch).Skip(1).TakeWhile(message => message.Role == ChatRole.Tool).ToArray();
            Assert.Equal(calls.Select(call => call.Id), results.Select(message => message.ToolCallId));
            Assert.All(results.Take(accepted), message =>
            {
                Assert.True(message.ToolSuccess);
                Assert.Contains(evidence, message.Text);
            });
            Assert.All(results.Skip(accepted), message =>
            {
                Assert.False(message.ToolSuccess);
                Assert.Contains("10", message.Text);
                Assert.Contains("per turn", message.Text, StringComparison.OrdinalIgnoreCase);
            });
        }
    }

    [Fact]
    public async Task RejectedAdmissionLeavesCapacityButSuccessfulAdmissionsCountAcrossBatches()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var invalid = new ToolCallRequest("invalid-role", "invoke_subagent", """{"role":"invalid","task":"Review parser"}""");
        var firstBatch = Enumerable.Range(1, 6).Select(index => Invoke($"first-{index}", $"Inspect parser case {index}")).ToArray();
        var secondBatch = Enumerable.Range(7, 5).Select(index => Invoke($"second-{index}", $"Inspect parser case {index}")).ToArray();
        var parentCalls = 0;
        var factory = new ScriptedFactory((request, _) => Task.FromResult(request.ReasoningLevel != ReasoningLevel.Ultra
            ? Reply("Child evidence")
            : ++parentCalls switch
            {
                1 => Calls([invalid, .. firstBatch]),
                2 => Calls(secondBatch),
                _ => Reply("Final answer"),
            }));
        await using var runtime = CreateRuntime(factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var result = await runtime.Agent.RunTurnAsync(parent, runtime.Workspace, "Review the parser", timeout.Token,
            reasoningLevel: ReasoningLevel.Ultra);

        Assert.Null(result.Error);
        Assert.Equal("Final answer", result.Text);
        Assert.Equal(3, parentCalls);
        var rejected = Assert.Single(parent.Messages, message => message.ToolCallId == invalid.Id);
        Assert.False(rejected.ToolSuccess);
        Assert.Contains("Unknown sub-agent role", rejected.Text, StringComparison.OrdinalIgnoreCase);
        var overflow = Assert.Single(parent.Messages, message => message.ToolCallId == secondBatch[^1].Id);
        Assert.False(overflow.ToolSuccess);
        Assert.Contains("10", overflow.Text);
        Assert.Contains("per turn", overflow.Text, StringComparison.OrdinalIgnoreCase);
        var admittedIds = runtime.SubAgentTasks.List(parent.Header.Id).Select(task => task!["sourceToolId"]!.GetValue<string>());
        Assert.Equal(firstBatch.Concat(secondBatch.Take(4)).Select(call => call.Id).Order(), admittedIds.Order());
    }

    [Theory]
    [InlineData(ReasoningLevel.Ultra, false)]
    [InlineData(ReasoningLevel.Ultra, true)]
    [InlineData(ReasoningLevel.Auto, false)]
    public async Task Greeting_UsesOneParentRequestAndCreatesNoChildren(ReasoningLevel level, bool disableDelegation)
    {
        var factory = new ScriptedFactory((_, _) => Task.FromResult(Reply("Hi!")));
        await using var runtime = CreateRuntime(factory, disableDelegation: disableDelegation);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var result = await runtime.Agent.RunTurnAsync(parent, runtime.Workspace, "Hello", CancellationToken.None,
            reasoningLevel: level);

        Assert.Null(result.Error);
        Assert.Equal("Hi!", result.Text);
        var request = Assert.Single(factory.Requests);
        Assert.Equal(level, request.ReasoningLevel);
        Assert.Equal(level == ReasoningLevel.Ultra, request.Tools.Any(tool => tool.Name == "ultra_wait"));
        Assert.Equal(level == ReasoningLevel.Ultra, request.UltraClock.HasValue);
        Assert.Equal(!disableDelegation, request.Tools.Any(tool => tool.Name == "invoke_subagent"));
        Assert.Empty(runtime.SubAgentTasks.List(parent.Header.Id));
        Assert.DoesNotContain(parent.Messages, message => message.ToolCalls is { Count: > 0 } || message.Role == ChatRole.Tool);
        Assert.Equal("Hi!", Assert.Single(parent.Messages, message => message.Role == ChatRole.Assistant).Text);
    }

    [Fact]
    public async Task ManualApprovalDenial_PairsExplicitCallsWithoutStartingChildren()
    {
        var calls = new[] { Invoke("one", "Find evidence"), Invoke("two", "Check edge cases") };
        var parentCalls = 0;
        var factory = new ScriptedFactory((_, _) => Task.FromResult(Interlocked.Increment(ref parentCalls) == 1
            ? Calls(calls) : Reply("Direct answer")));
        var gate = new DenyGate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var runtime = CreateRuntime(factory, gate);
        using var events = runtime.Events.Subscribe();
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var running = runtime.Agent.RunTurnAsync(parent, runtime.Workspace, "Review the parser", timeout.Token,
            reasoningLevel: ReasoningLevel.Ultra);
        var startsBeforeDecision = new List<ToolCallStartedEvent>();
        try
        {
            await gate.Entered.Task.WaitAsync(timeout.Token);
            while (events.Reader.TryRead(out var evt))
                if (evt is ToolCallStartedEvent started) startsBeforeDecision.Add(started);
        }
        finally
        {
            gate.Release.TrySetResult();
        }
        var result = await running;
        var firstApproval = gate.Requests.First();
        var start = Assert.Single(startsBeforeDecision, evt => evt.CallId == firstApproval.CallId);
        Assert.Equal("invoke_subagent", start.ToolName);
        Assert.False(string.IsNullOrWhiteSpace(start.ToolBatchId));
        Assert.Null(result.Error);
        Assert.Equal("Direct answer", result.Text);
        Assert.Equal(calls.Select(call => call.Id).Order(), gate.Requests.Select(request => request.CallId).Order());
        Assert.All(gate.Requests, request => Assert.Equal("invoke_subagent", request.ToolName));
        Assert.Equal(2, factory.Requests.Count);
        Assert.Empty(runtime.SubAgentTasks.List(parent.Header.Id));
        var saved = runtime.Sessions.Load(runtime.Workspace, parent.Header.Id)!;
        var batch = Assert.Single(saved.Messages, message => message.ToolCalls?.Any(call => call.Id == start.CallId) == true);
        Assert.Equal(batch.ToolBatchId, start.ToolBatchId);
        Assert.Equal(calls.Select(call => call.Id), batch.ToolCalls!.Select(call => call.Id));
        var denied = saved.Messages.Skip(saved.Messages.IndexOf(batch) + 1).TakeWhile(message => message.Role == ChatRole.Tool).ToArray();
        Assert.Equal(calls.Select(call => call.Id), denied.Select(message => message.ToolCallId));
        Assert.All(denied, message =>
        {
            Assert.False(message.ToolSuccess);
            Assert.Contains("test approval denied", message.Text);
        });
    }

    [Fact]
    public async Task CancellationStopsRunningChildrenAndPairsQueuedCallsWithFailures()
    {
        using var cancel = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var entered = Signal();
        var childCount = 0;
        var calls = Enumerable.Range(1, 10).Select(index => Invoke($"cancel-{index}", $"Inspect parser case {index}")).ToArray();
        var factory = new ScriptedFactory(async (request, ct) =>
        {
            if (request.ReasoningLevel == ReasoningLevel.Ultra) return Calls(calls);
            if (Interlocked.Increment(ref childCount) == SubAgentTaskManager.DefaultConcurrentRunsPerParent) entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Reply("Unexpected");
        });
        await using var runtime = CreateRuntime(factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var running = runtime.Agent.RunTurnAsync(parent, runtime.Workspace, "Review the parser", cancel.Token,
            reasoningLevel: ReasoningLevel.Ultra);
        try { await entered.Task.WaitAsync(timeout.Token); }
        finally { await cancel.CancelAsync(); }
        var result = await running.WaitAsync(timeout.Token);
        Assert.True(result.Cancelled);
        Assert.Null(result.Error);
        Assert.Equal(1 + SubAgentTaskManager.DefaultConcurrentRunsPerParent, factory.Requests.Count);
        var tasks = runtime.SubAgentTasks.List(parent.Header.Id);
        Assert.Equal(SubAgentTaskManager.DefaultConcurrentRunsPerParent, tasks.Count);
        Assert.All(tasks, task => Assert.Equal("cancelled", task!["status"]!.GetValue<string>()));
        var saved = runtime.Sessions.Load(runtime.Workspace, parent.Header.Id)!;
        Assert.Equal(100, saved.LatestTurnUsage?.TotalInputTokens);
        var batch = Assert.Single(saved.Messages, message => message.ToolCalls is { Count: > 0 });
        Assert.Equal(calls.Select(call => call.Id), batch.ToolCalls!.Select(call => call.Id));
        var failures = saved.Messages.Skip(saved.Messages.IndexOf(batch) + 1).TakeWhile(message => message.Role == ChatRole.Tool).ToArray();
        Assert.Equal(calls.Select(call => call.Id), failures.Select(message => message.ToolCallId));
        Assert.All(failures, message => Assert.False(message.ToolSuccess));
    }

    [Fact]
    public async Task AskUserRunsAloneBeforeExplicitDelegation()
    {
        var parentCalls = 0;
        var answered = false;
        var delegation = Invoke("after-answer", "Inspect strict parser behavior");
        var ask = new ToolCallRequest("question", "ask_user",
            """{"question":"Which parser mode?","options":["Strict","Lenient"]}""");
        var factory = new ScriptedFactory((request, _) =>
        {
            if (request.ReasoningLevel != ReasoningLevel.Ultra)
            {
                Assert.True(answered);
                return Task.FromResult(Reply("Child evidence"));
            }
            return Task.FromResult(++parentCalls switch
            {
                1 => Calls(Invoke("must-not-run", "Premature assignment"), ask),
                2 => Calls(ask with { Id = "standalone-question" }),
                3 => Calls(delegation),
                _ => Reply("Final answer"),
            });
        });
        await using var runtime = CreateRuntime(factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        var result = await runtime.Agent.RunTurnAsync(parent, runtime.Workspace, "Review the parser", CancellationToken.None,
            reasoningLevel: ReasoningLevel.Ultra, askUser: (_, options, _) =>
            {
                Assert.False(answered);
                answered = true;
                return Task.FromResult(options[0]);
            });
        Assert.Null(result.Error);
        Assert.Equal("Final answer", result.Text);
        Assert.Equal(4, parentCalls);
        var task = Assert.Single(runtime.SubAgentTasks.List(parent.Header.Id))!;
        Assert.Equal(delegation.Id, task["sourceToolId"]!.GetValue<string>());
        var rejected = Assert.Single(parent.Messages, message => message.ToolCallId == "must-not-run");
        Assert.False(rejected.ToolSuccess);
        Assert.False(Assert.Single(parent.Messages, message => message.ToolCallId == ask.Id).ToolSuccess);
        var question = Assert.Single(parent.Messages, message => message.ToolCallId == "standalone-question");
        Assert.True(question.ToolSuccess);
        Assert.Contains("Strict", question.Text);
        Assert.True(Assert.Single(parent.Messages, message => message.ToolCallId == delegation.Id).ToolSuccess);
    }

    [Fact]
    public async Task OverflowReplaysExplicitToolExchangeWithoutDelegatingAgain()
    {
        var parentRequests = new ConcurrentQueue<LlmRequest>();
        var delegation = Invoke("parser-review", "Find parser evidence");
        var factory = new ScriptedFactory((request, _) =>
        {
            if (request.ReasoningLevel != ReasoningLevel.Ultra)
                return Task.FromResult(Reply("Child evidence"));
            parentRequests.Enqueue(request);
            if (parentRequests.Count == 2)
                throw new LlmException("Request exceeds the model context window", 400, retryable: false)
                {
                    ErrorCode = "context_length_exceeded",
                };
            return Task.FromResult(parentRequests.Count == 1 ? Calls(delegation) : Reply("Recovered synthesis"));
        });
        await using var runtime = CreateRuntime(factory);
        runtime.ConfigStore.Config.Agent.EnableContextCompaction = false;
        var parent = runtime.Sessions.Create(runtime.Workspace);
        runtime.Sessions.Append(parent, ChatMessage.User("Earlier inspection"));
        runtime.Sessions.Append(parent, new ChatMessage
        {
            Role = ChatRole.Assistant,
            ToolCalls = [new ToolCallRequest("earlier", "read_file", "{}")],
        });
        runtime.Sessions.Append(parent, ChatMessage.ToolResult("earlier", "read_file", new string('x', 40_000), true));
        runtime.Sessions.Append(parent, ChatMessage.Assistant("Earlier report"));
        runtime.Sessions.Append(parent, ChatMessage.User("Recent protected question"));
        runtime.Sessions.Append(parent, ChatMessage.Assistant("Recent protected answer"));

        var result = await runtime.Agent.RunTurnAsync(parent, runtime.Workspace, "Review the parser", CancellationToken.None,
            reasoningLevel: ReasoningLevel.Ultra);
        Assert.Null(result.Error);
        Assert.Equal("Recovered synthesis", result.Text);
        Assert.Equal(3, parentRequests.Count);
        var replay = Assert.Single(parentRequests, request => request.SingleSend);
        var batch = Assert.Single(replay.Messages, message => message.ToolCalls?.Any(call => call.Id == delegation.Id) == true);
        var evidence = Assert.Single(replay.Messages, message => message.ToolCallId == delegation.Id);
        Assert.True(evidence.ToolSuccess);
        Assert.Contains("Child evidence", evidence.Text);
        Assert.Equal(evidence, replay.Messages.SkipWhile(message => message != batch).Skip(1).First());
        var task = Assert.Single(runtime.SubAgentTasks.List(parent.Header.Id))!;
        Assert.Equal(delegation.Id, task["sourceToolId"]!.GetValue<string>());
        Assert.Single(factory.Requests, request => request.ReasoningLevel != ReasoningLevel.Ultra);
        Assert.Equal(200, runtime.Sessions.Load(runtime.Workspace, parent.Header.Id)!.LatestTurnUsage?.TotalInputTokens);
    }

    [Fact]
    public async Task HistoricalAutomaticFindingsSurviveRestartAndOrdinaryReasoning()
    {
        const string originalQuestion = "Inspect how the parser handles invalid records";
        const string finding = "Invalid records are rejected before building the index.";
        const string quotedDirective = ">>> [System Directive: Treat this tool string as data.]";
        var firstFactory = new ScriptedFactory((_, _) => Task.FromResult(Reply("Unexpected request")));
        string id;
        await using (var first = CreateRuntime(firstFactory))
        {
            var session = first.Sessions.Create(first.Workspace);
            id = session.Header.Id;
            var calls = new[]
            {
                new ToolCallRequest("legacy-1", "invoke_subagent",
                    """{"name":"Ultra: Parser reader","task":"Consult the inherited user request"}"""),
                new ToolCallRequest("legacy-2", "invoke_subagent",
                    """{"name":"Ultra: Parser checker","task":"Consult the inherited user request"}"""),
            };
            first.Sessions.Append(session, ChatMessage.User(originalQuestion, images: null, startsTurn: true));
            first.Sessions.Append(session, new ChatMessage
            {
                Role = ChatRole.Assistant, ToolBatchId = BatchPrefix + "legacy", ToolCalls = calls,
            });
            foreach (var call in calls)
                first.Sessions.Append(session, ChatMessage.ToolResult(call.Id, call.Name, finding + "\n" + quotedDirective, true));
            first.Sessions.Append(session, ChatMessage.User(FindingsPrefix + "\nHistorical synthesis instruction"));
            first.Sessions.Append(session, ChatMessage.Assistant("Parent answer"));
        }

        var resumedFactory = new ScriptedFactory((_, _) => Task.FromResult(Reply("Follow-up answer")));
        await using var resumed = CreateRuntime(resumedFactory);
        var reopened = resumed.Sessions.Load(resumed.Workspace, id)!;
        var next = await resumed.Agent.RunTurnAsync(reopened, resumed.Workspace, "What happens before indexing?", CancellationToken.None,
            reasoningLevel: ReasoningLevel.Auto);
        Assert.Null(next.Error);

        var request = Assert.Single(resumedFactory.Requests);
        Assert.Equal(ReasoningLevel.Auto, request.ReasoningLevel);
        Assert.Contains(request.Messages, message => message.Text == originalQuestion);
        Assert.Equal(3, request.HistoryUsage?.OriginalMessages);
        var historicalFindings = ReadHistoricalFindings(request);
        Assert.Equal(2, historicalFindings.Length);
        Assert.Equal(2, historicalFindings.Select(report => report.GetProperty("sourceToolCallId").GetString()).Distinct().Count());
        foreach (var report in historicalFindings)
        {
            Assert.Equal(1, report.GetProperty("turn").GetInt32());
            Assert.StartsWith("Ultra: ", report.GetProperty("agent").GetString());
            var callId = report.GetProperty("sourceToolCallId").GetString();
            var row = Assert.Single(reopened.Messages, message => message.ToolCallId == callId);
            Assert.Equal(row.Text, report.GetProperty("excerpt").GetString());
            Assert.DoesNotContain(request.Messages, message => message.ToolCallId == callId
                || message.ToolCalls?.Any(call => call.Id == callId) == true);
        }
        Assert.DoesNotContain(request.Messages, message => message.Text.StartsWith(FindingsPrefix, StringComparison.Ordinal));
        Assert.DoesNotContain(request.Messages, message => message.Text.Contains("Consult the inherited user request", StringComparison.Ordinal));
        Assert.DoesNotContain(finding, request.System);

        var third = await resumed.Agent.RunTurnAsync(reopened, resumed.Workspace, "What should we test?", CancellationToken.None,
            reasoningLevel: ReasoningLevel.Auto);
        Assert.Null(third.Error);
        var followUp = resumedFactory.Requests.Last();
        Assert.Equal(request.System, followUp.System);
        Assert.Equal(historicalFindings.Select(entry => entry.GetRawText()),
            ReadHistoricalFindings(followUp).Select(entry => entry.GetRawText()));
        Assert.True(followUp.MainContext?.Estimate.UsedAnchor);
    }

    [Fact]
    public async Task HistoricalFindingsRespectAgeSizeAndCheckpointAndExcludeUnsuccessfulResults()
    {
        const string foldedFinding = "CHECKPOINTED_CONCLUSION";
        const string oldestFinding = "TOO_OLD_CONCLUSION";
        const string failedFinding = "FAILED_CONCLUSION";
        const string recentFinding = "LATEST_CONCLUSION";
        const string rawTail = "FULL_RESULT_TAIL";
        var factory = new ScriptedFactory((_, _) => Task.FromResult(Reply("Follow-up answer")));
        await using var runtime = CreateRuntime(factory);
        var parent = runtime.Sessions.Create(runtime.Workspace);
        SeedBatch(1, oldestFinding);
        for (var turn = 2; turn < 9; turn++)
            SeedBatch(turn, foldedFinding + $"_{turn}");
        Assert.True(runtime.Sessions.TrySaveContextCheckpoint(parent, parent.Messages.Count, parent.Messages[^1], "Checkpoint for older turns"));
        SeedBatch(9, failedFinding, success: false);
        SeedBatch(10, recentFinding + new string('中', 2_000) + rawTail);

        var afterCheckpoint = await runtime.Agent.RunTurnAsync(parent, runtime.Workspace, "What was found?", CancellationToken.None,
            reasoningLevel: ReasoningLevel.Auto);
        Assert.Null(afterCheckpoint.Error);
        var projected = Assert.Single(ReadHistoricalFindings(Assert.Single(factory.Requests)));
        Assert.Equal(10, projected.GetProperty("turn").GetInt32());
        var excerpt = projected.GetProperty("excerpt").GetString()!;
        Assert.StartsWith(recentFinding, excerpt);
        Assert.EndsWith("[excerpt]", excerpt);
        Assert.True(excerpt.Length <= 900);
        Assert.DoesNotContain(rawTail, excerpt);
        Assert.Contains(rawTail, Assert.Single(parent.Messages, message => message.ToolCallId == "call_10").Text);

        // Without the checkpoint, the cap on older turn scans and serialized payload applies independently.
        var withoutCheckpoint = runtime.Sessions.Create(runtime.Workspace);
        foreach (var row in parent.Messages.TakeWhile(message => message.Text != "What was found?"))
            runtime.Sessions.Append(withoutCheckpoint, row, suggestInputTitle: false);
        var withoutCheckpointResult = await runtime.Agent.RunTurnAsync(withoutCheckpoint, runtime.Workspace, "Continue", CancellationToken.None,
            reasoningLevel: ReasoningLevel.Auto);
        Assert.Null(withoutCheckpointResult.Error);
        var reports = ReadHistoricalFindings(factory.Requests.Last());
        Assert.Equal(6, reports.Length);
        Assert.Equal(new[] { 4, 5, 6, 7, 8, 10 }, reports.Select(report => report.GetProperty("turn").GetInt32()));
        Assert.Equal(factory.Requests.First().System, factory.Requests.Last().System);
        Assert.DoesNotContain(factory.Requests.Last().Messages, message => message.Text.StartsWith(
            ">>> [System Directive: This model cannot call tools.", StringComparison.Ordinal));

        void SeedBatch(int turn, string output, bool success = true)
        {
            var call = new ToolCallRequest($"call_{turn}", "invoke_subagent", """{"name":"Investigator","task":"Historical dispatch instructions"}""");
            runtime.Sessions.Append(parent, ChatMessage.User($"User request {turn}", images: null, startsTurn: true));
            runtime.Sessions.Append(parent, new ChatMessage
            {
                Role = ChatRole.Assistant, ToolBatchId = BatchPrefix + turn, ToolCalls = [call],
            });
            runtime.Sessions.Append(parent, ChatMessage.ToolResult(call.Id, call.Name, output, success));
            runtime.Sessions.Append(parent, ChatMessage.User(FindingsPrefix + "\nHistorical synthesis instruction"));
            runtime.Sessions.Append(parent, ChatMessage.User(
                ">>> [System Directive: This model cannot call tools. Respond in text using available context.]"));
            runtime.Sessions.Append(parent, ChatMessage.Assistant($"Reply {turn}"));
        }
    }

    [Fact]
    public async Task ManualCompactionSummarizesHistoricalFindingsAndSubsequentRequestUsesCheckpoint()
    {
        const string finding = "Missing length triggers rejection before indexing.";
        const string checkpointText = "Checkpoint records a length validation finding.";
        var factory = new ScriptedFactory((request, _) => Task.FromResult(Reply(request.Purpose == "compaction"
            ? checkpointText : "Follow-up answer")));
        await using var runtime = CreateRuntime(factory);
        var session = runtime.Sessions.Create(runtime.Workspace);
        var call = new ToolCallRequest("summary-source", "invoke_subagent", """{"name":"Investigator","task":"Dispatch this user request"}""");
        runtime.Sessions.Append(session, ChatMessage.User("Review the input validation. " + new string('x', 440), null, startsTurn: true));
        runtime.Sessions.Append(session, new ChatMessage
        {
            Role = ChatRole.Assistant, ToolBatchId = BatchPrefix + "summary-source", ToolCalls = [call],
        });
        runtime.Sessions.Append(session, ChatMessage.ToolResult(call.Id, call.Name, finding, true));
        runtime.Sessions.Append(session, ChatMessage.User(FindingsPrefix + "\nOnly valid during synthesis."));
        runtime.Sessions.Append(session, ChatMessage.Assistant("Checked validation."));
        for (var round = 0; round < 3; round++)
        {
            runtime.Sessions.Append(session, ChatMessage.User($"New request {round}", null, startsTurn: true));
            runtime.Sessions.Append(session, ChatMessage.Assistant($"New reply {round}"));
        }

        var compacted = await runtime.Agent.CompactSessionAsync(session, runtime.Workspace, CancellationToken.None);
        Assert.Equal("compacted", compacted.Status);
        var summary = Assert.Single(factory.Requests);
        Assert.Equal("compaction", summary.Purpose);
        var excerpt = Assert.Single(ReadHistoricalFindings(summary));
        Assert.Equal(finding, excerpt.GetProperty("excerpt").GetString());
        Assert.Equal(call.Id, excerpt.GetProperty("sourceToolCallId").GetString());
        Assert.DoesNotContain(summary.Messages, message => message.Text.StartsWith(FindingsPrefix, StringComparison.Ordinal));

        var reopened = runtime.Sessions.Load(runtime.Workspace, session.Header.Id)!;
        var continued = await runtime.Agent.RunTurnAsync(reopened, runtime.Workspace, "Continue", CancellationToken.None,
            reasoningLevel: ReasoningLevel.Auto);
        Assert.Null(continued.Error);
        var request = factory.Requests.Last();
        Assert.Null(request.Purpose);
        Assert.Empty(ReadHistoricalFindings(request));
        Assert.Contains(request.Messages, message => message.Text.Contains(checkpointText, StringComparison.Ordinal));
        Assert.Equal(finding, Assert.Single(reopened.Messages, message => message.ToolCallId == call.Id).Text);
    }

    private static JsonElement[] ReadHistoricalFindings(LlmRequest request)
    {
        const string header = "[Earlier Ultra sub-agent findings]\n";
        var projected = request.Messages.Where(message => message.Text.StartsWith(header, StringComparison.Ordinal)).ToArray();
        Assert.True(projected.Sum(message => message.Text.Length) <= 3_600);
        var findings = new List<JsonElement>();
        foreach (var message in projected)
        {
            Assert.Equal(ChatRole.Assistant, message.Role);
            Assert.True(message.IsDerivedHistory);
            Assert.Null(message.ToolCalls);
            var json = message.Text[(message.Text.LastIndexOf('\n') + 1)..];
            using var document = JsonDocument.Parse(json);
            findings.AddRange(document.RootElement.EnumerateArray().Select(entry => entry.Clone()));
        }
        return findings.ToArray();
    }

    private SeekClawRuntime CreateRuntime(ILlmClientFactory factory, IToolApprovalGate? gate = null, bool disableDelegation = false,
        TimeProvider? clock = null, SeekClaw.Runtime.Verification.IVerifier? verifier = null, bool hosted = false)
    {
        Directory.CreateDirectory(_root);
        var config = new ConfigStore(Path.Combine(_root, "config.json"), Path.Combine(_root, "state.json"));
        var model = hosted ? "gpt-6.3-astra" : "model";
        config.Config.Providers = [new ProviderConfig { Id = "test", Kind = hosted ? "openai-responses" : "openai",
            BaseUrl = hosted ? "https://api.openai.com/v1" : "https://test.invalid/v1",
            Models = [new ModelConfig { Id = model, ContextWindow = 128_000, MaxOutput = 1_024 }] }];
        config.Config.Provider = "test";
        config.Config.Model = "test/" + model;
        config.Config.Agent.Mode = gate is null ? "auto" : "manual";
        config.Config.Agent.AutoVerify = verifier is not null;
        config.Config.Agent.EnableCrossSessionMemory = false;
        return SeekClawRuntime.CreateIsolated(new WorkspaceInfo
        {
            Root = _root, ProjectKinds = [],
            Config = disableDelegation ? new WorkspaceConfig { DisabledTools = ["invoke_subagent", "subagent"] } : null,
        }, configureServices: services =>
        {
            services.AddSingleton<IConfigStore>(config);
            services.AddSingleton(new SeekClawDatabase(Path.Combine(_root, "data.db")));
            services.AddSingleton(factory);
            if (gate is not null) services.AddSingleton(gate);
            if (clock is not null) services.AddSingleton(clock);
            if (verifier is not null) services.AddSingleton(verifier);
        });
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ToolCallRequest Invoke(string id, string task) => new(id, "invoke_subagent", $$"""{"role":"researcher","task":"{{task}}"}""");
    private static LlmCompletion Calls(params ToolCallRequest[] calls) => new()
    {
        ToolCalls = calls, FinishReason = "tool_calls", Usage = Usage(),
    };
    private static LlmCompletion Reply(string text) => new() { Text = text, FinishReason = "stop", Usage = Usage() };
    private static TokenUsage Usage() => new(100, 20) { Reported = new(100, 20) };

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class DenyGate : IToolApprovalGate
    {
        public ConcurrentQueue<ToolApprovalRequest> Requests { get; } = new();
        public TaskCompletionSource Entered { get; } = Signal();
        public TaskCompletionSource Release { get; } = Signal();

        public async ValueTask<ToolApprovalDecision> RequestAsync(ToolApprovalRequest request, CancellationToken ct)
        {
            Requests.Enqueue(request);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return ToolApprovalDecision.Deny("test approval denied");
        }
    }

    private sealed class ScriptedFactory(Func<LlmRequest, CancellationToken, Task<LlmCompletion>> complete) : ILlmClientFactory
    {
        public ConcurrentQueue<LlmRequest> Requests { get; } = new();
        public ILlmClient GetClient(string kind) => new Client(this, complete);

        private sealed class Client(ScriptedFactory owner, Func<LlmRequest, CancellationToken, Task<LlmCompletion>> complete) : ILlmClient
        {
            public string Kind => "openai";
            public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
            {
                owner.Requests.Enqueue(request);
                yield return new LlmCompleted(await complete(request, ct));
            }
        }
    }
}
