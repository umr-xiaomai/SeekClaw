using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class AgentLateSteeringTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("seekclaw-late-steering-");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { _root.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ToolContinuation_SteerDuringPreparation_RebuildsWithoutReplayingTool()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var gate = new PromptPreparationGate(pauseAt: 2);
        var steering = new AgentSteeringQueue();
        var factory = new ScriptedClientFactory((_, number) =>
            number == 1
                ? new LlmCompletion
                {
                    FinishReason = "tool_calls",
                    ToolCalls = [new ToolCallRequest("probe-1", ProbeTool.ToolName, "{}")],
                }
                : new LlmCompletion { Text = "Finished", FinishReason = "stop" });
        await using var runtime = CreateRuntime(factory);
        using var contribution = runtime.PromptRegistry.Register(gate.Contribution("late-steering-tool-gate"));
        var probe = new ProbeTool();
        using var toolRegistration = runtime.Tools.Register(probe);
        var session = runtime.Sessions.Create(runtime.Workspace);
        var pending = runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Inspect once.", ct,
            steering: steering, captureCrossSessionMemory: false);

        await gate.Started.Task.WaitAsync(ct);
        Assert.True(steering.TryEnqueue(ChatMessage.User("Stop after reporting.")));
        gate.Release.TrySetResult();
        var result = await pending.WaitAsync(ct);

        Assert.Null(result.Error);
        Assert.True(gate.Calls >= 3);
        Assert.Equal(1, probe.Executions);
        Assert.Equal(2, factory.Requests.Count);
        var continuation = factory.Requests[1];
        Assert.Contains(continuation.Messages, message => message.Text == "Stop after reporting.");
        Assert.Equal(1, continuation.Messages.Count(message => message.ToolCallId == "probe-1"));
        Assert.Equal(1, session.Messages.Count(message => message.Text == "Stop after reporting."));
    }

    [Fact]
    public async Task OutputContinuation_SteerDuringPreparation_ReplacesOldContinuationState()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var gate = new PromptPreparationGate(pauseAt: 2);
        var steering = new AgentSteeringQueue();
        var factory = new ScriptedClientFactory((_, number) => number == 1
            ? new LlmCompletion { Text = "Draft response", FinishReason = "length" }
            : new LlmCompletion { Text = "Replacement response", FinishReason = "stop" });
        await using var runtime = CreateRuntime(factory);
        using var contribution = runtime.PromptRegistry.Register(gate.Contribution("late-steering-output-gate"));
        var session = runtime.Sessions.Create(runtime.Workspace);
        var pending = runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Draft an answer.", ct,
            steering: steering, captureCrossSessionMemory: false);

        await gate.Started.Task.WaitAsync(ct);
        Assert.True(steering.TryEnqueue(ChatMessage.User("Discard the draft.")));
        gate.Release.TrySetResult();
        var result = await pending.WaitAsync(ct);

        Assert.Null(result.Error);
        Assert.True(gate.Calls >= 3);
        Assert.Equal(2, factory.Requests.Count);
        Assert.Contains(factory.Requests[1].Messages, message => message.Text == "Discard the draft.");
        Assert.Equal(1, session.Messages.Count(message => message.Text == "Discard the draft."));
        Assert.Equal("Replacement response", result.Text);
        Assert.Equal("Replacement response", session.Messages[^1].Text);
    }

    [Fact]
    public async Task GoalContinuation_SteerDuringPreparation_RebuildsTheNextRequest()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var gate = new PromptPreparationGate(pauseAt: 2);
        var steering = new AgentSteeringQueue();
        var factory = new ScriptedClientFactory((_, number) => number == 1
            ? new LlmCompletion { Text = "Working on the goal.", FinishReason = "stop" }
            : new LlmCompletion { Text = "Goal redirected.", FinishReason = "stop" });
        await using var runtime = CreateRuntime(factory);
        using var contribution = runtime.PromptRegistry.Register(gate.Contribution("late-steering-goal-gate"));
        var session = runtime.Sessions.Create(runtime.Workspace);
        runtime.Goals.Create(runtime.Workspace, session.Header.Id, "Finish the audit.", "Record verified evidence.");
        var pending = runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Start the audit.", ct,
            steering: steering, captureCrossSessionMemory: false);

        await gate.Started.Task.WaitAsync(ct);
        Assert.True(steering.TryEnqueue(ChatMessage.User("Change the audit scope.")));
        gate.Release.TrySetResult();
        var result = await pending.WaitAsync(ct);

        Assert.Null(result.Error);
        Assert.True(gate.Calls >= 3);
        Assert.Equal(2, factory.Requests.Count);
        var continuation = factory.Requests[1];
        Assert.Equal(1, continuation.Messages.Count(message => message.Text == "Change the audit scope."));
        Assert.Contains(continuation.Messages, message =>
            message.Text.StartsWith(">>> [System Directive: The goal still needs work.", StringComparison.Ordinal));
        Assert.Equal(1, session.Messages.Count(message => message.Text == "Change the audit scope."));
        Assert.Equal("Goal redirected.", result.Text);
    }

    [Fact]
    public async Task ToolContinuation_NoSteer_SendsOneNormalNextRequest()
    {
        var gate = new PromptPreparationGate(pauseAt: int.MaxValue);
        var steering = new AgentSteeringQueue();
        var factory = new ScriptedClientFactory((_, number) => number == 1
            ? new LlmCompletion
            {
                FinishReason = "tool_calls",
                ToolCalls = [new ToolCallRequest("probe-1", ProbeTool.ToolName, "{}")],
            }
            : new LlmCompletion { Text = "Finished", FinishReason = "stop" });
        await using var runtime = CreateRuntime(factory);
        using var contribution = runtime.PromptRegistry.Register(gate.Contribution("normal-tool-continuation"));
        var probe = new ProbeTool();
        using var toolRegistration = runtime.Tools.Register(probe);
        var session = runtime.Sessions.Create(runtime.Workspace);

        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Inspect once.",
            CancellationToken.None, steering: steering, captureCrossSessionMemory: false);

        Assert.Null(result.Error);
        Assert.Equal("Finished", result.Text);
        Assert.Equal(2, gate.Calls);
        Assert.Equal(1, probe.Executions);
        Assert.Equal(2, factory.Requests.Count);
        var continuation = factory.Requests[1];
        Assert.Equal(1, continuation.Messages.Count(message => message.ToolCallId == "probe-1"));
        Assert.Equal(4, session.Messages.Count);
    }

    private SeekClawRuntime CreateRuntime(ScriptedClientFactory factory)
    {
        var config = new ConfigStore(Path.Combine(_root.FullName, "config.json"),
            Path.Combine(_root.FullName, "state.json"));
        config.Config.Providers =
        [
            new ProviderConfig
            {
                Id = "test", Kind = "openai", BaseUrl = "https://test.invalid/v1",
                Models = [new ModelConfig { Id = "small", ContextWindow = 128_000, MaxOutput = 1_024 }],
            },
        ];
        config.Config.Provider = "test";
        config.Config.Model = "small";
        config.Config.Agent.EnableContextCompaction = false;
        config.Config.Agent.EnableCrossSessionMemory = false;
        config.Config.Agent.AutoVerify = false;
        return SeekClawRuntime.CreateIsolated(new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] },
            configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(config);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(_root.FullName, "state.db")));
                services.AddSingleton<ILlmClientFactory>(factory);
            });
    }

    private sealed class ProbeTool : ITool
    {
        public const string ToolName = "late_steering_probe";
        public int Executions { get; private set; }
        public string Name => ToolName;
        public string Description => "Test probe.";
        public JsonObject ParameterSchema => new() { ["type"] = "object" };
        public bool Mutating => false;
        public string StatusLabel => "Probing";
        public Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct)
        {
            Executions++;
            return Task.FromResult(ToolResult.Ok("probe result"));
        }
    }

    private sealed class PromptPreparationGate(int pauseAt)
    {
        private int _calls;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls => Volatile.Read(ref _calls);

        public PromptContribution Contribution(string id) => new(id, PromptSlot.System, async (_, token) =>
        {
            if (Interlocked.Increment(ref _calls) != pauseAt) return null;
            Started.TrySetResult();
            await Release.Task.WaitAsync(token).ConfigureAwait(false);
            return null;
        });
    }

    private sealed class ScriptedClientFactory(Func<LlmRequest, int, LlmCompletion> respond) : ILlmClientFactory
    {
        private readonly Func<LlmRequest, int, LlmCompletion> _respond = respond;
        public List<LlmRequest> Requests { get; } = [];
        public ILlmClient GetClient(string kind) => new Client(this);

        private sealed class Client(ScriptedClientFactory owner) : ILlmClient
        {
            public string Kind => "openai";

            public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
                LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
            {
                owner.Requests.Add(request);
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                yield return new LlmCompleted(owner._respond(request, owner.Requests.Count));
            }
        }
    }
}
