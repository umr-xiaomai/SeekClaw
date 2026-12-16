using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Cli.Commands;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Goals;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Cli.Tests;

public sealed class ExecCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "seekclaw-exec-tests", Guid.NewGuid().ToString("N"));
    public ExecCommandTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    [Fact]
    public void JsonEvents_DescribeStreamReplacementAndRetryForConsumers()
    {
        var reset = ExecCommand.ProjectEvent(new AssistantStreamResetEvent("test/model", 7, 12))!;
        Assert.Equal("message.reset", reset["type"]!.GetValue<string>());
        Assert.Equal(7, reset["textLength"]!.GetValue<int>());
        Assert.Equal(12, reset["thinkingLength"]!.GetValue<int>());
        var retry = ExecCommand.ProjectEvent(new ProviderRetryEvent("test/model", 1, "ResponseEnded", TimeSpan.FromSeconds(2)))!;
        Assert.Equal("provider.retry", retry["type"]!.GetValue<string>());
        Assert.Equal(2000, retry["delayMs"]!.GetValue<double>());
    }

    [Fact]
    public void JsonEvents_DescribeGoalAndSubAgentLifecycle()
    {
        var goal = new SessionGoal("goal-id", "Review", "Verified", SessionGoal.Paused, "Reviewed", "Needs input", "now");
        var changed = ExecCommand.ProjectEvent(new SessionGoalChangedEvent(goal))!;
        Assert.Equal("goal.changed", changed["type"]!.GetValue<string>());
        Assert.Equal("Needs input", changed["goal"]!["pauseReason"]!.GetValue<string>());

        var started = ExecCommand.ProjectEvent(new SubAgentStartedEvent("agent", "reviewer", "Inspect changes", "test/model", "child")
            { BatchId = "batch", RunId = "run", SourceToolId = "tool" })!;
        Assert.Equal("subagent.started", started["type"]!.GetValue<string>());
        Assert.Equal("child", started["childSessionId"]!.GetValue<string>());
        Assert.Equal("run", started["runId"]!.GetValue<string>());
        var progress = ExecCommand.ProjectEvent(new SubAgentProgressEvent("agent", "reviewer", "Reading", Kind: "tool")
            { Tool = new("call", "read_file", null, null, null, "running") })!;
        Assert.Equal("subagent.progress", progress["type"]!.GetValue<string>());
        Assert.Equal("call", progress["tool"]!["id"]!.GetValue<string>());
        var completed = ExecCommand.ProjectEvent(new SubAgentCompletedEvent("agent", "reviewer", true, "Verified", TimeSpan.FromSeconds(2)))!;
        Assert.Equal("subagent.completed", completed["type"]!.GetValue<string>());
        Assert.Equal(2_000, completed["elapsedMs"]!.GetValue<double>());
        var task = ExecCommand.ProjectEvent(new SubAgentTaskChangedEvent("parent", "agent", "completed"))!;
        Assert.Equal("subagent.task.changed", task["type"]!.GetValue<string>());
        Assert.Equal("parent", task["sessionId"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false, 0, "turn.completed")]
    [InlineData(true, 4, "turn.paused")]
    public async Task StepLimit_ReportsPauseWithoutBreakingLegacyExitCode(bool strict, int expectedCode, string expectedType)
    {
        var factory = new ClientFactory("Partial progress.", toolFirst: true, toolName: "list_dir", toolArguments: "{}");
        await using var runtime = Runtime(factory);
        var config = runtime.ConfigStore.Config.Agent;
        config.MaxSteps = 1;
        config.MaxRepairAttempts = 0;
        config.AutoExtendSteps = false;
        var path = Path.Combine(_root, "progress.txt");
        File.WriteAllText(path, "previous output");
        var output = new StringWriter();

        var code = await ExecCommand.RunAsync(runtime, new ExecOptions("Inspect the workspace", Json: true,
            OutputFile: path, StrictExitCode: strict), null, output, new StringWriter(), CancellationToken.None);

        Assert.Equal(expectedCode, code);
        Assert.Equal(2, factory.Requests.Count);
        Assert.Empty(factory.Requests[1].Tools);
        var events = output.ToString().Trim().Split('\n').Select(line => JsonNode.Parse(line)!).ToArray();
        Assert.True(Assert.Single(events, item => item["type"]!.GetValue<string>() == "tool.completed")["success"]!.GetValue<bool>());
        var terminal = events[^1];
        Assert.Equal(1, terminal["version"]!.GetValue<int>());
        Assert.Equal(expectedType, terminal["type"]!.GetValue<string>());
        Assert.Equal(expectedCode, terminal["exitCode"]!.GetValue<int>());
        Assert.True(terminal["paused"]!.GetValue<bool>());
        Assert.Equal("step_limit", terminal["stopReason"]!.GetValue<string>());
        Assert.Equal("Partial progress.", terminal["output"]!.GetValue<string>());
        Assert.Null(terminal["error"]);
        Assert.Equal(strict ? "previous output" : "Partial progress.", File.ReadAllText(path).Trim());
    }

    [Fact]
    public async Task OutputContinuationLimit_ReportsPauseAsDistinctFromCompletion()
    {
        await using var runtime = Runtime(new ClientFactory("Incomplete output.", finishReason: "length"));
        runtime.ConfigStore.Config.Agent.MaxOutputContinuations = 0;
        var output = new StringWriter();
        var code = await ExecCommand.RunAsync(runtime, new ExecOptions("Answer", Json: true, StrictExitCode: true),
            null, output, new StringWriter(), CancellationToken.None);

        Assert.Equal(4, code);
        var terminal = JsonNode.Parse(output.ToString().Trim().Split('\n')[^1])!;
        Assert.Equal("turn.paused", terminal["type"]!.GetValue<string>());
        Assert.Equal("output_limit", terminal["stopReason"]!.GetValue<string>());
    }

    [Fact]
    public async Task JsonMode_ProducesOnlyVersionedJsonLines_AndWritesValidatedOutput()
    {
        var factory = new ClientFactory("{\"answer\":42}");
        await using var runtime = Runtime(factory);
        var schema = Path.Combine(_root, "schema.json");
        File.WriteAllText(schema, """{"type":"object","required":["answer"],"properties":{"answer":{"type":"integer"}},"additionalProperties":false}""");
        var path = Path.Combine(_root, "answer.json");
        var stdout = new StringWriter(); var stderr = new StringWriter();
        var code = await ExecCommand.RunAsync(runtime, new ExecOptions("answer", Json: true, OutputFile: path, SchemaFile: schema),
            new StringReader("piped input"), stdout, stderr, CancellationToken.None);
        Assert.Equal(0, code);
        var events = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => JsonNode.Parse(x)!.AsObject()).ToList();
        Assert.All(events, item => Assert.Equal(1, item["version"]!.GetValue<int>()));
        Assert.Equal("thread.started", events[0]["type"]!.GetValue<string>());
        Assert.Equal("turn.completed", events[^1]["type"]!.GetValue<string>());
        Assert.False(events[^1]["paused"]!.GetValue<bool>());
        Assert.Null(events[^1]["stopReason"]);
        Assert.Equal(42, JsonNode.Parse(File.ReadAllText(path))!["answer"]!.GetValue<int>());
        Assert.Contains(factory.Requests.SelectMany(x => x.Messages), message => message.Text.Contains("piped input", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlainChat_CompletesAllPipedLinesInOneTurnAndPrintsTheAnswerOnce()
    {
        var factory = new ClientFactory("\x1b[36mFINAL\x1b[0m\x1b[2J", streamText: true);
        await using var runtime = Runtime(factory);
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await new ChatLoop(runtime).RunPlainAsync("", false, null,
            new StringReader("first line\nsecond line"), stdout, stderr, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Equal("FINAL" + stdout.NewLine, stdout.ToString());
        Assert.DoesNotContain('\x1b', stderr.ToString());
        Assert.Contains(Assert.Single(factory.Requests).Messages,
            message => message.Text == "first line\nsecond line");
    }

    [Fact]
    public async Task PlainChat_UsesPositionalPromptWithRedirectedInput()
    {
        var factory = new ClientFactory("answer");
        await using var runtime = Runtime(factory);
        var input = new StringReader("piped data");

        var code = await new ChatLoop(runtime).RunPlainAsync("prompt text", false, null,
            input, new StringWriter(), new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains(Assert.Single(factory.Requests).Messages, message => message.Text == "prompt text");
        Assert.Equal("piped data", input.ReadToEnd());
    }

    [Fact]
    public async Task InvalidStructuredOutput_ReturnsThree_AndPreservesExistingOutputFile()
    {
        await using var runtime = Runtime(new ClientFactory("not JSON"));
        var schema = Path.Combine(_root, "schema.json"); File.WriteAllText(schema, """{"type":"object"}""");
        var path = Path.Combine(_root, "answer.json"); File.WriteAllText(path, "preserve");
        var stdout = new StringWriter();
        var code = await ExecCommand.RunAsync(runtime, new ExecOptions("answer", Json: true, SchemaFile: schema, OutputFile: path),
            null, stdout, new StringWriter(), CancellationToken.None);
        Assert.Equal(3, code);
        Assert.Equal("preserve", File.ReadAllText(path));
        var final = JsonNode.Parse(stdout.ToString().Trim().Split('\n')[^1])!;
        Assert.Equal("turn.failed", final["type"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(final["error"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Resume_AppendsToTheSameConversation_AndKeepsPriorContext()
    {
        var factory = new ClientFactory("complete");
        await using var runtime = Runtime(factory);
        var errors = new StringWriter();
        var first = await ExecCommand.RunAsync(runtime, new ExecOptions("original context"), null, new StringWriter(), errors, CancellationToken.None);
        var session = Assert.Single(runtime.Sessions.List(runtime.Workspace));
        var second = await ExecCommand.RunAsync(runtime, new ExecOptions("follow up", Resume: session.Id), null, new StringWriter(), errors, CancellationToken.None);
        Assert.True(first == 0 && second == 0, errors.ToString());
        Assert.Single(runtime.Sessions.List(runtime.Workspace));
        Assert.Contains(factory.Requests[^1].Messages, x => x.Text == "original context");
        Assert.Contains(factory.Requests[^1].Messages, x => x.Text == "follow up");
    }

    [Theory]
    [InlineData("", false, 1800)]
    [InlineData("prompt", true, 1800)]
    [InlineData("prompt", false, 0)]
    public async Task InvalidArguments_ReturnTwoWithoutInvokingTheModel(string prompt, bool conflicting, int timeout)
    {
        var factory = new ClientFactory("unused");
        await using var runtime = Runtime(factory);
        var code = await ExecCommand.RunAsync(runtime, new ExecOptions(prompt, Resume: conflicting ? "id" : null, Continue: conflicting, TimeoutSeconds: timeout),
            null, new StringWriter(), new StringWriter(), CancellationToken.None);
        Assert.Equal(2, code); Assert.Empty(factory.Requests);
    }

    [Theory]
    [InlineData("manual", 1, false)]
    [InlineData("guardrail", 0, true)]
    public async Task NonInteractiveFileWrites_RespectTheSelectedApprovalMode(string mode, int exitCode, bool exists)
    {
        var factory = new ClientFactory("done", toolFirst: true);
        await using var runtime = Runtime(factory);
        var code = await ExecCommand.RunAsync(runtime, new ExecOptions("create file", Mode: mode), null,
            new StringWriter(), new StringWriter(), CancellationToken.None);
        Assert.Equal(exitCode, code);
        Assert.Equal(exists, File.Exists(Path.Combine(_root, "should-not-exist.txt")));
    }

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(true, null, true)]
    [InlineData(false, "readonly", false)]
    [InlineData(true, "readonly", false)]
    public async Task ResumeUsesSavedModeUnlessExplicitlyOverriddenForThisTurn(bool latest, string? mode, bool writes)
    {
        var factory = new ClientFactory("done", toolFirst: true);
        await using var runtime = Runtime(factory, new WorkspaceConfig { Mode = "manual" });
        runtime.ConfigStore.Config.Agent.Mode = "plan";
        var workspace = runtime.Workspace;
        var session = runtime.Sessions.Create(workspace, approvalMode: "full");
        var error = new StringWriter();

        var code = await ExecCommand.RunAsync(runtime, new("write", Resume: latest ? null : session.Header.Id,
            Continue: latest, Mode: mode), null, new StringWriter(), error, CancellationToken.None);

        Assert.True(code == 0, error.ToString());
        Assert.Equal(writes, File.Exists(Path.Combine(_root, "should-not-exist.txt")));
        Assert.Equal("full", runtime.Sessions.GetHeader(workspace, session.Header.Id)!.ApprovalMode);
        Assert.Equal("plan", runtime.ConfigStore.Config.Agent.Mode);
        Assert.Equal("manual", workspace.Config!.Mode);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"type\":\"invalid-type\"}")]
    public async Task InvalidSchema_IsAnArgumentErrorBeforeModelExecution(string content)
    {
        var factory = new ClientFactory("unused");
        await using var runtime = Runtime(factory);
        var path = Path.Combine(_root, "schema.json"); File.WriteAllText(path, content);
        var output = new StringWriter();
        var code = await ExecCommand.RunAsync(runtime, new ExecOptions("run", Json: true, SchemaFile: path), null, output, new StringWriter(), CancellationToken.None);
        Assert.Equal(2, code);
        Assert.Empty(factory.Requests);
        Assert.Equal(2, JsonNode.Parse(output.ToString().Trim())!["exitCode"]!.GetValue<int>());
    }

    [Fact]
    public async Task Cancellation_AlwaysEmitsATerminalJsonEvent()
    {
        await using var runtime = Runtime(new ClientFactory("unused"));
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        var output = new StringWriter();
        var code = await ExecCommand.RunAsync(runtime, new ExecOptions("run", Json: true), null, output, new StringWriter(), cancel.Token);
        Assert.Equal(130, code);
        var last = JsonNode.Parse(output.ToString().Trim().Split('\n')[^1])!;
        Assert.Equal("turn.failed", last["type"]!.GetValue<string>());
        Assert.Equal(130, last["exitCode"]!.GetValue<int>());
        Assert.False(last["paused"]!.GetValue<bool>());
        Assert.Null(last["stopReason"]);
    }

    private SeekClawRuntime Runtime(ClientFactory factory, WorkspaceConfig? workspaceConfig = null)
    {
        var config = new ConfigStore(Path.Combine(_root, "config.json"), Path.Combine(_root, "state.json"));
        config.Config.Providers = [new ProviderConfig { Id = "test", Kind = "openai", BaseUrl = "https://example.invalid/v1", Models = [new ModelConfig { Id = "model", ContextWindow = 16000, MaxOutput = 256 }] }];
        config.Config.Provider = "test"; config.Config.Model = "model";
        config.Config.Routing.Fallback = ["test/model"];
        config.Config.Agent.AutoVerify = false;
        config.Config.Agent.EnableCrossSessionMemory = false;
        return SeekClawRuntime.CreateIsolated(new WorkspaceInfo { Root = _root, ProjectKinds = [], Config = workspaceConfig }, configureServices: services =>
        {
            services.AddSingleton<IConfigStore>(config);
            services.AddSingleton(new SeekClawDatabase(Path.Combine(_root, "data.db")));
            services.AddSingleton<ILlmClientFactory>(factory);
            services.AddSingleton<IUsageTracker>(provider => new UsageTracker(provider.GetRequiredService<SeekClaw.Runtime.Events.IEventBus>(), Path.Combine(_root, "usage.jsonl")));
        });
    }

    private sealed class ClientFactory(string text, bool toolFirst = false, bool streamText = false,
        string toolName = "write_file", string finishReason = "stop",
        string toolArguments = """{"path":"should-not-exist.txt","content":"blocked"}""") : ILlmClientFactory, ILlmClient
    {
        public string Kind => "openai";
        public List<LlmRequest> Requests { get; } = [];
        public ILlmClient GetClient(string kind) => this;
        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(request);
            await Task.Yield();
            if (streamText) yield return new LlmTextDelta(text);
            yield return new LlmCompleted(toolFirst && Requests.Count == 1
                ? new LlmCompletion { ToolCalls = [new ToolCallRequest("call", toolName, toolArguments)] }
                : new LlmCompletion { Text = text, FinishReason = finishReason });
        }
    }
}
