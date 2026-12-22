using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Verification;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed partial class UltraDelegationTests
{
    private static ToolCallRequest Plan(string id, string status) => new(id, "update_plan",
        $$"""{"steps":[{"title":"Inspect","status":"completed"},{"title":"Verify","status":"{{status}}"}]}""");

    private static ToolCallRequest WaitCall(string id) => new(id, "ultra_wait",
        """{"duration_ms":43200000,"reason":"Check the build result"}""");

    private static ToolCallRequest Write(string id) => new(id, "write_file",
        $$"""{"path":"check.txt","content":"{{id}}"}""");

    [Theory]
    [InlineData(ReasoningLevel.Ultra, false)]
    [InlineData(ReasoningLevel.Ultra, true)]
    [InlineData(ReasoningLevel.High, false)]
    public async Task OnlyUltraForegroundCommandsNeedACollectedExitStatus(ReasoningLevel level, bool background)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var step = 0;
        var command = OperatingSystem.IsWindows() ? "Start-Sleep -Seconds 1" : "sleep 1";
        var factory = new ScriptedFactory((request, _) =>
        {
            var started = request.Messages.FirstOrDefault(message => message.ToolCallId == "run");
            var id = started is null ? "" : JsonNode.Parse(started.Text)!["sessionId"]!.GetValue<string>();
            var args = new JsonObject { ["cmd"] = command, ["yield_time_ms"] = 0 };
            if (background) args["leave_running"] = true;
            return Task.FromResult(++step switch
            {
                1 => Calls(new ToolCallRequest("run", "exec_command", args.ToJsonString())),
                2 => Reply("Started."),
                3 => Calls(new ToolCallRequest("wait", "ultra_wait", $$"""{"duration_ms":43200000,"session_id":"{{id}}","reason":"Wait for exit"}""")),
                4 => Calls(new ToolCallRequest("read", "write_stdin", $$"""{"session_id":"{{id}}"}""")),
                5 => Reply("Checked exit status."),
                _ => throw new InvalidOperationException("Command was already collected."),
            });
        });
        await using var runtime = CreateRuntime(factory);
        var session = runtime.Sessions.Create(runtime.Workspace);
        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Run one check", timeout.Token, level,
            steering: new AgentSteeringQueue());
        Assert.Null(result.Error);
        Assert.False(result.Cancelled);
        Assert.False(result.Paused);
        var foreground = level == ReasoningLevel.Ultra && !background;
        Assert.Equal(foreground ? 5 : 2, step);
        var exec = Assert.Single(factory.Requests.First().Tools, tool => tool.Name == "exec_command");
        Assert.Equal(level == ReasoningLevel.Ultra, exec.Parameters["properties"]!["leave_running"] is not null);
        Assert.Equal(level == ReasoningLevel.Ultra, factory.Requests.First().Tools.Any(tool => tool.Name == "ultra_wait"));
        Assert.True(Assert.Single(session.Messages, message => message.ToolCallId == "run").ToolSuccess);
        if (!foreground) return;
        Assert.Contains("Command finished", Assert.Single(session.Messages, message => message.ToolCallId == "wait").Text);
        var read = Assert.Single(session.Messages, message => message.ToolCallId == "read");
        Assert.True(read.ToolSuccess);
        Assert.Equal(0, JsonNode.Parse(read.Text)!["exitCode"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredHostedDeadlineRenewsOnceWithoutRepeatingTools(bool expiresAgain)
    {
        var step = 0;
        var expired = new LlmCompletion { FinishReason = "reasoning_deadline_exceeded" };
        var factory = new ScriptedFactory((_, _) => Task.FromResult(++step switch
        {
            1 => Calls(Write("once")),
            2 => expired,
            3 => expiresAgain ? expired : Calls(Plan("plan", "completed")),
            4 => Reply("Finished."),
            _ => throw new InvalidOperationException("Unexpected renewal."),
        }));
        await using var runtime = CreateRuntime(factory, hosted: true);
        runtime.ConfigStore.Config.Agent.MaxOutputContinuations = 0;
        var session = runtime.Sessions.Create(runtime.Workspace);
        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Continue working", default, ReasoningLevel.Ultra);
        Assert.Null(result.Error);
        Assert.Equal(expiresAgain, result.Paused);
        Assert.Equal(expiresAgain ? "ultra_pending" : null, result.StopReason);
        Assert.Equal(expiresAgain ? 3 : 4, step);
        Assert.Single(session.Messages, message => message.ToolCallId == "once" && message.ToolSuccess);
        var body = OpenAiResponsesClient.BuildBody(factory.Requests.ElementAt(2));
        Assert.Equal("configuration_update", body["input"]!.AsArray()[^1]!["type"]!.GetValue<string>());
        if (!expiresAgain) Assert.False(factory.Requests.Last().UltraClock!.Value.Renew);
    }

    [Theory]
    [InlineData("reasoning.experimental.persistent", true)]
    [InlineData("tools[0].type clock", true)]
    [InlineData("max_output_tokens", false)]
    public async Task HostedRejectionFallsBackOnlyForTheUnsupportedOptionAndOnlyThisTurn(string parameter, bool fallback)
    {
        var step = 0;
        var factory = new ScriptedFactory((_, _) => Task.FromResult(++step switch
        {
            1 => throw new LlmException($"Unsupported parameter: {parameter}", 400, retryable: false)
                { ErrorCode = "unsupported_parameter", ErrorParameter = parameter },
            2 => Calls(Write("once")),
            _ => Reply("Done."),
        }));
        await using var runtime = CreateRuntime(factory, hosted: true);
        var session = runtime.Sessions.Create(runtime.Workspace);
        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Do the work", default, ReasoningLevel.Ultra);
        Assert.Equal(fallback, result.Error is null);
        Assert.Equal(fallback ? 3 : 1, step);
        Assert.True(OpenAiResponsesClient.UsesPersistentReasoning(factory.Requests.First()));
        if (!fallback) return;
        Assert.All(factory.Requests.Skip(1), request =>
        {
            Assert.Equal(ReasoningLevel.Ultra, request.ReasoningLevel);
            Assert.Contains(request.Tools, tool => tool.Name == "ultra_wait");
            var body = OpenAiResponsesClient.BuildBody(request);
            Assert.Equal("max", body["reasoning"]!["effort"]!.GetValue<string>());
            Assert.Null(body["reasoning"]!["experimental"]);
        });
        Assert.Single(session.Messages, message => message.ToolCallId == "once");
        var next = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Next", default, ReasoningLevel.Ultra);
        Assert.Null(next.Error);
        Assert.True(OpenAiResponsesClient.UsesPersistentReasoning(factory.Requests.Last()));
    }

    private sealed class ScriptedVerifier(bool repairable) : IVerifier
    {
        public int Attempts { get; private set; }
        public string ResolveCommand(WorkspaceInfo workspace) => "check";
        public Task<VerifyResult> VerifyAsync(WorkspaceInfo workspace, CancellationToken ct)
        {
            Attempts++;
            var success = repairable && File.ReadAllText(Path.Combine(workspace.Root, "check.txt")) == "fixed";
            return Task.FromResult(new VerifyResult(success, "check", success ? "OK" : "check.txt failed validation"));
        }
    }

    [Theory]
    [InlineData(true, true, 2)]
    [InlineData(false, true, 2)]
    [InlineData(false, false, 1)]
    public async Task UltraRequiresSuccessfulVerificationAfterARepair(bool repairable, bool editAgain, int attempts)
    {
        var verifier = new ScriptedVerifier(repairable);
        var step = 0;
        var factory = new ScriptedFactory((_, _) => Task.FromResult(++step switch
        {
            1 => Calls(Write("original")),
            2 => Reply("Changed."),
            3 when editAgain => Calls(Write("fixed")),
            3 or 4 => Reply("Finished."),
            _ => throw new InvalidOperationException("Repeated identical failures must stop auto-repair."),
        }));
        await using var runtime = CreateRuntime(factory, verifier: verifier);
        var session = runtime.Sessions.Create(runtime.Workspace);
        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Make a verified edit", default, ReasoningLevel.Ultra);
        Assert.Null(result.Error);
        Assert.Equal(attempts, verifier.Attempts);
        Assert.Equal(!repairable, result.Paused);
        Assert.Equal(repairable ? null : "verification_failed", result.StopReason);
        Assert.Contains(factory.Requests.ElementAt(2).Messages, message => message.Text.Contains("check.txt failed validation"));
        Assert.Equal(editAgain ? "fixed" : "original", File.ReadAllText(Path.Combine(_root, "check.txt")));
    }

    [Theory]
    [InlineData(503, 1, true)]
    [InlineData(503, 3, false)]
    [InlineData(429, 1, false)]
    public async Task UltraRetriesOnlyTheInterruptedRequestWithABoundedBudget(int status, int failures, bool recovers)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new FakeTimeProvider();
        var step = 0;
        var factory = new ScriptedFactory((_, _) =>
        {
            if (++step == 1) return Task.FromResult(Calls(Write("once")));
            if (step <= failures + 1) throw new LlmException("Model unavailable", status, retryable: true);
            return Task.FromResult(Reply("Recovered."));
        });
        await using var runtime = CreateRuntime(factory, clock: clock);
        runtime.ConfigStore.Config.Routing.Retry.MaxAttempts = 1;
        var session = runtime.Sessions.Create(runtime.Workspace);
        using var events = runtime.Events.Subscribe();
        var turn = runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Write once", timeout.Token, ReasoningLevel.Ultra);
        var retries = 0;
        await foreach (var evt in events.Reader.ReadAllAsync(timeout.Token))
        {
            if (evt is TurnCompletedEvent) break;
            if (evt is not StatusEvent { Status: "Recovering Ultra" }) continue;
            Assert.True(++retries <= 2);
            clock.Advance(TimeSpan.FromSeconds(2 * retries));
        }
        var result = await turn.WaitAsync(timeout.Token);
        Assert.Equal(recovers, result.Error is null);
        Assert.Equal(status == 429 ? 0 : Math.Min(2, failures), retries);
        Assert.Equal(2 + retries, step);
        Assert.Single(session.Messages, message => message.ToolCallId == "once" && message.ToolSuccess);
        Assert.All(factory.Requests.Skip(1), request =>
            Assert.Single(request.Messages, message => message.ToolCallId == "once" && message.ToolSuccess));
        if (recovers) Assert.Equal("Recovered.", result.Text);
    }

    [Theory]
    [InlineData(ReasoningLevel.Ultra, true, 4)]
    [InlineData(ReasoningLevel.Ultra, false, 3)]
    [InlineData(ReasoningLevel.High, false, 2)]
    public async Task UnfinishedPlanContinuesOnlyForUltraAndStopsWhenStalled(ReasoningLevel level, bool progress, int count)
    {
        var step = 0;
        var factory = new ScriptedFactory((_, _) => Task.FromResult(++step switch
        {
            1 => Calls(Plan("plan", "in_progress")),
            2 => Reply("Inspection complete."),
            3 when progress => Calls(Plan("updated", "completed")),
            3 => Reply("Waiting for access."),
            4 => Reply("Verified."),
            _ => throw new InvalidOperationException("Unexpected continuation."),
        }));
        await using var runtime = CreateRuntime(factory);
        var session = runtime.Sessions.Create(runtime.Workspace);
        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Inspect and verify", default, level);
        Assert.Null(result.Error);
        Assert.Equal(count, step);
        Assert.Equal(level == ReasoningLevel.Ultra && !progress, result.Paused);
        Assert.Equal(result.Paused ? "ultra_pending" : null, result.StopReason);
        if (progress) Assert.Equal("Verified.", result.Text);
        Assert.Null(runtime.Goals.Get(runtime.Workspace, session.Header.Id));
        Assert.Single(session.Messages, m => m.StartsTurn);
        if (level == ReasoningLevel.Ultra)
        {
            var requests = factory.Requests.ToArray();
            Assert.Contains(requests[2].Messages, Agent.IsUltraTurnInstruction);
            Assert.All(requests, r => Assert.Equal(requests[0].UltraClock!.Value.TurnId, r.UltraClock!.Value.TurnId));
        }
    }

    [Fact]
    public async Task MidTurnProgressQuestionKeepsTheUnfinishedPlanInScope()
    {
        var queue = new AgentSteeringQueue();
        var step = 0;
        var factory = new ScriptedFactory((_, _) =>
        {
            if (++step == 2) Assert.True(queue.TryEnqueue(ChatMessage.User("How far along are you?")));
            return Task.FromResult(step switch
            {
                1 => Calls(Plan("plan", "in_progress")),
                2 => Reply("Inspection finished."),
                3 => Reply("Only verification remains."),
                4 => Calls(Plan("updated", "completed")),
                5 => Reply("Verified."),
                _ => throw new InvalidOperationException("Unexpected continuation."),
            });
        });
        await using var runtime = CreateRuntime(factory);
        var session = runtime.Sessions.Create(runtime.Workspace);
        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Inspect and verify", default,
            ReasoningLevel.Ultra, steering: queue);
        Assert.Null(result.Error);
        Assert.False(result.Paused);
        Assert.Equal("Verified.", result.Text);
        Assert.Single(session.Messages, message => message.StartsTurn);
        Assert.Single(session.Messages, Agent.IsUltraTurnInstruction);
        Assert.Contains("How far along are you?", factory.Requests.ElementAt(2).Messages.Last().Text);
    }

    private sealed class WaitClock : FakeTimeProvider
    {
        public TaskCompletionSource TimerReady { get; } = Signal();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromHours(12)) TimerReady.TrySetResult();
            return timer;
        }
    }

    [Fact]
    public async Task SleepingConsumesNoModelRequestsAndRenewsTheWindowOnWake()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new WaitClock();
        var step = 0;
        var factory = new ScriptedFactory((_, _) => Task.FromResult(++step == 1 ? Calls(WaitCall("sleep")) : Reply("Done")));
        await using var runtime = CreateRuntime(factory, clock: clock);
        var session = runtime.Sessions.Create(runtime.Workspace);
        var turn = runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Wait for the build", timeout.Token,
            ReasoningLevel.Ultra, steering: new AgentSteeringQueue());
        await clock.TimerReady.Task.WaitAsync(timeout.Token);
        Assert.False(turn.IsCompleted);
        Assert.Single(factory.Requests);
        clock.Advance(TimeSpan.FromHours(12));
        var result = await turn.WaitAsync(timeout.Token);
        Assert.Null(result.Error);
        Assert.Equal("Done", result.Text);
        var requests = factory.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        var first = requests[0].UltraClock!.Value;
        Assert.Equal(first.Now.AddHours(24), first.Deadline);
        Assert.Equal(first.Deadline.AddHours(12), requests[1].UltraClock!.Value.Deadline);
        Assert.Equal(requests[0].System, requests[1].System);
        Assert.True(Assert.Single(session.Messages, m => m.ToolCallId == "sleep").ToolSuccess);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SleepingIsInterruptedBySteeringOrCancellationAndKeepsToolPairs(bool cancel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var queue = new AgentSteeringQueue();
        var step = 0;
        var factory = new ScriptedFactory((_, _) => Task.FromResult(++step == 1 ? Calls(WaitCall("sleep")) : Reply("Changed")));
        await using var runtime = CreateRuntime(factory);
        var session = runtime.Sessions.Create(runtime.Workspace);
        using var events = runtime.Events.Subscribe();
        var turn = runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Wait for the build", stop.Token,
            ReasoningLevel.Ultra, steering: queue);
        await foreach (var evt in events.Reader.ReadAllAsync(timeout.Token))
            if (evt is ToolCallStartedEvent { CallId: "sleep" }) break;
        if (cancel) stop.Cancel();
        else Assert.True(queue.TryEnqueue(ChatMessage.User("Use the new target.")));
        var result = await turn.WaitAsync(timeout.Token);
        Assert.Null(result.Error);
        Assert.Equal(cancel, result.Cancelled);
        Assert.Equal(cancel ? 1 : 2, step);
        var output = Assert.Single(session.Messages, m => m.ToolCallId == "sleep");
        Assert.Equal(!cancel, output.ToolSuccess);
        if (!cancel)
        {
            Assert.Equal("Use the new target.", session.Messages[session.Messages.IndexOf(output) + 1].Text);
            Assert.Equal("Changed", result.Text);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParentWaitsForCurrentChildBeforeCollectingItsReport(bool sleeping)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var release = Signal();
        var step = 0;
        var factory = new ScriptedFactory(async (request, ct) =>
        {
            if (request.ReasoningLevel != ReasoningLevel.Ultra)
            {
                await release.Task.WaitAsync(ct);
                return Reply("Child report");
            }
            var spawn = request.Messages.FirstOrDefault(m => m.ToolCallId == "start");
            var id = spawn is null ? "" : JsonNode.Parse(spawn.Text)!["id"]!.GetValue<string>();
            return ++step switch
            {
                1 => Calls(new ToolCallRequest("start", "subagent", """{"action":"spawn","role":"researcher","task":"Check the parser"}""")),
                2 => sleeping ? Calls(WaitCall("sleep")) : Reply("Dispatched."),
                3 => Calls(new ToolCallRequest("collect", "subagent", $$"""{"action":"status","id":"{{id}}"}""")),
                _ => Reply("Integrated"),
            };
        });
        await using var runtime = CreateRuntime(factory);
        var session = runtime.Sessions.Create(runtime.Workspace);
        using var events = runtime.Events.Subscribe();
        var turn = runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Check the parser", timeout.Token, ReasoningLevel.Ultra);
        try
        {
            await foreach (var evt in events.Reader.ReadAllAsync(timeout.Token))
                if (sleeping ? evt is ToolCallStartedEvent { CallId: "sleep" } : evt is StatusEvent { Status: "Waiting for sub-agents" }) break;
            Assert.False(turn.IsCompleted);
            Assert.Equal(2, step);
        }
        finally { release.TrySetResult(); }
        var result = await turn.WaitAsync(timeout.Token);
        Assert.Null(result.Error);
        Assert.False(result.Paused);
        Assert.Equal("Integrated", result.Text);
        if (sleeping)
            Assert.Contains("Sub-agent work returned", Assert.Single(session.Messages, m => m.ToolCallId == "sleep").Text);
        Assert.Contains("Child report", Assert.Single(session.Messages, m => m.ToolCallId == "collect").Text);
        Assert.Equal(4, step);
    }

    [Fact]
    public async Task ChildCompletionWakesTheSchedulerOnlyOncePerRun()
    {
        var clock = new FakeTimeProvider();
        using var ultra = new UltraTurn(clock, new AgentSteeringQueue(), default);
        ultra.TrackChild("worker", Task.CompletedTask, null);
        var interval = TimeSpan.FromMinutes(15);
        Assert.Contains("worker", await ultra.WaitAsync(interval, null, default));
        var next = ultra.WaitAsync(interval, null, default);
        Assert.False(next.IsCompleted);
        clock.Advance(interval);
        Assert.Contains("Wait elapsed", await next.WaitAsync(TimeSpan.FromSeconds(5)));
        ultra.CollectChild("worker");
        Assert.False(ultra.HasPendingWork);
    }

    [Fact]
    public async Task PendingPlanDoesNotOverrideTheConfiguredStepLimit()
    {
        var factory = new ScriptedFactory((request, _) => Task.FromResult(request.Tools.Count == 0
            ? Reply("Inspection incomplete.") : Calls(Plan("plan", "pending"))));
        await using var runtime = CreateRuntime(factory);
        var config = runtime.ConfigStore.Config.Agent;
        config.MaxSteps = config.MaxTotalSteps = 1;
        config.MaxRepairAttempts = 0;
        var session = runtime.Sessions.Create(runtime.Workspace);
        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Inspect and verify", default, ReasoningLevel.Ultra);
        Assert.Null(result.Error);
        Assert.True(result.Paused);
        Assert.Equal("step_limit", result.StopReason);
        Assert.Equal("Inspection incomplete.", result.Text);
        Assert.Equal(2, factory.Requests.Count);
        Assert.Null(factory.Requests.Last().UltraClock);
        Assert.Empty(factory.Requests.Last().Tools);
    }

    [Theory]
    [InlineData("owned")]
    [InlineData("background")]
    [InlineData("detached")]
    public async Task CancellingUltraOnlyStopsChildrenItStillOwns(string mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var release = Signal();
        var entered = Signal();
        var factory = new ScriptedFactory(async (request, ct) =>
        {
            if (request.ReasoningLevel != ReasoningLevel.Ultra)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return Reply("Child report");
            }
            var spawn = request.Messages.FirstOrDefault(m => m.ToolCallId == "start");
            if (spawn is null)
                return Calls(new ToolCallRequest("start", "subagent", mode == "background"
                    ? """{"action":"spawn","role":"researcher","task":"Check the parser","leave_running":true}"""
                    : """{"action":"spawn","role":"researcher","task":"Check the parser"}"""));
            if (mode == "detached" && !request.Messages.Any(m => m.ToolCallId == "detach"))
            {
                var id = JsonNode.Parse(spawn.Text)!["id"]!.GetValue<string>();
                return Calls(new ToolCallRequest("detach", "subagent", $$"""{"action":"send","id":"{{id}}","task":"Also check examples","leave_running":true}"""));
            }
            return Calls(WaitCall("sleep"));
        });
        await using var runtime = CreateRuntime(factory);
        var session = runtime.Sessions.Create(runtime.Workspace);
        using var events = runtime.Events.Subscribe();
        var turn = runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Check the parser", stop.Token, ReasoningLevel.Ultra);
        await foreach (var evt in events.Reader.ReadAllAsync(timeout.Token))
            if (evt is ToolCallStartedEvent { CallId: "sleep" }) break;
        await entered.Task.WaitAsync(timeout.Token);
        var parent = session.Header.Id;
        var id = Assert.Single(runtime.SubAgentTasks.List(parent))!["id"]!.GetValue<string>();
        stop.Cancel();
        Assert.True((await turn.WaitAsync(timeout.Token)).Cancelled);
        if (mode != "owned") release.TrySetResult();
        await runtime.SubAgentTasks.WaitForCurrentRunAsync(parent, id, timeout.Token);
        Assert.Equal(mode == "owned" ? "cancelled" : "completed", runtime.SubAgentTasks.Get(parent, id)["status"]!.GetValue<string>());
    }
}
