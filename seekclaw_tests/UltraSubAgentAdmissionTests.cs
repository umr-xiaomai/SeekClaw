using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.SubAgents;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class UltraSubAgentAdmissionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("seekclaw-ultra-admission-").FullName;

    [Fact]
    public async Task UltraSpawnsAndSavedContinuationReachSixConcurrentRequestsOnSameProvider()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var config = new ConfigStore(Path.Combine(_root, "config.json"), Path.Combine(_root, "state.json"));
        config.Config.Providers.Clear();
        config.Config.Providers.AddRange([Provider("primary"), Provider("other")]);
        config.Config.Provider = "primary";
        config.Config.Model = "model";
        config.Config.Routing.FailoverEnabled = false;
        config.Config.Agent.EnableCrossSessionMemory = false;
        config.Config.Agent.AutoVerify = false;
        var factory = new HeldClientFactory();
        var database = new SeekClawDatabase(Path.Combine(_root, "data.db"));
        await using var runtime = SeekClawRuntime.CreateIsolated(new WorkspaceInfo { Root = _root, ProjectKinds = [] },
            configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(config);
                services.AddSingleton(database);
                services.AddSingleton<ILlmClientFactory>(factory);
            });

        var manager = runtime.SubAgentTasks;
        var runner = runtime.SubAgentRunner;
        var parent = runtime.Sessions.Create(runtime.Workspace).Header.Id;
        var otherParent = runtime.Sessions.Create(runtime.Workspace).Header.Id;
        ToolContext Context(string session, ReasoningLevel reasoning) => new()
        {
            Workspace = runtime.Workspace, SessionWorkspace = runtime.Workspace, Events = runtime.Events,
            Agent = config.Config.Agent, SessionId = session, Owner = session,
            InvokedModel = runtime.Models.Resolve("primary/model"), ReasoningSelection = reasoning,
        };
        var ultra = Context(parent, ReasoningLevel.Ultra);
        var ordinary = Context(parent, ReasoningLevel.Auto);
        var request = new SubAgentTaskRequest("researcher", "Run a mock task", "other/model");

        try
        {
            var saved = await runner.StartAsync(request, ultra, ct);
            var savedId = (string)saved["id"]!;
            await manager.WaitForCurrentRunAsync(parent, savedId, ct);
            Assert.Equal("completed", (string?)manager.Get(parent, savedId)["status"]);

            var active = new List<JsonObject>();
            for (var i = 0; i < 5; i++)
                active.Add(await runner.StartAsync(request, ultra, ct));
            active.Add(await runner.SendAsync(savedId, "Continue the mock task", ordinary, ct));

            // The mock cannot return until released, so every entry signal counts a live request.
            await factory.SixEntered.Task.WaitAsync(ct);
            Assert.Equal(6, factory.HeldRequests);
            Assert.All(active, task =>
            {
                Assert.Equal("primary/model", (string?)task["model"]);
                Assert.Equal("running", (string?)manager.Get(parent, (string)task["id"]!)["status"]);
            });

            var parentBusy = await Assert.ThrowsAsync<SubAgentBusyException>(() => runner.StartAsync(request, ultra, ct));
            Assert.Contains("parent session is busy (6", parentBusy.Message);
            var providerBusy = await Assert.ThrowsAsync<SubAgentBusyException>(() =>
                runner.StartAsync(request, Context(otherParent, ReasoningLevel.Ultra), ct));
            Assert.Contains("provider 'primary' is busy (6", providerBusy.Message);

            var cancelled = await manager.CancelAsync(parent, (string)active[0]["id"]!, ct);
            Assert.Equal("cancelled", (string?)cancelled["status"]);
            var replacement = await runner.StartAsync(request, ultra, ct);
            Assert.Equal("running", (string?)replacement["status"]);
        }
        finally
        {
            factory.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task MixedRunsShareAllCountsAndReleaseFailedOrCancelledAdmission()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var records = new ExecutionRecordStore(new SeekClawDatabase(Path.Combine(_root, "data.db")));
        await using var manager = new SubAgentTaskManager(records);
        var release = Signal();
        SubAgentTaskManager.StartPlan Plan(string id) => new(new JsonObject { ["id"] = id }, async (_, token) =>
        {
            await release.Task.WaitAsync(token);
            return new AgentTurnResult("done", false, null);
        });
        Task<JsonObject> Start(string parent, string provider, string id, bool ultra) =>
            manager.StartAsync(parent, provider, ultra, _ => Task.FromResult(Plan(id)), ct);

        try
        {
            for (var i = 0; i < 3; i++)
                await Start("shared-parent", "shared", $"ordinary-{i}", ultra: false);
            var ordinaryParentBusy = await Assert.ThrowsAsync<SubAgentBusyException>(() =>
                Start("shared-parent", "shared", "fourth-ordinary", ultra: false));
            Assert.Contains("parent session is busy (3", ordinaryParentBusy.Message);

            for (var i = 0; i < 2; i++)
                await Start("shared-parent", "SHARED", $"ultra-{i}", ultra: true);
            var ordinaryProviderBusy = await Assert.ThrowsAsync<SubAgentBusyException>(() =>
                Start("spare-parent", "shared", "ordinary-shared", ultra: false));
            Assert.Contains("provider 'shared' is busy (4", ordinaryProviderBusy.Message);

            // Reserve the last shared slot, then fail while validating the persisted record.
            records.Put("subagent", "foreign", "foreign-parent", new JsonObject { ["id"] = "foreign", ["parent"] = "foreign-parent" });
            var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Start("shared-parent", "shared", "foreign", ultra: true));
            Assert.Contains("another conversation", rejected.Message);

            using var cancelStartup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var enteredPreparation = Signal();
            var cancelledStartup = manager.StartAsync("shared-parent", "SHARED", ultra: true, async token =>
            {
                enteredPreparation.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Plan("cancelled-startup");
            }, cancelStartup.Token);
            await enteredPreparation.Task.WaitAsync(ct);
            cancelStartup.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledStartup);
            Assert.Null(records.Get("subagent", "cancelled-startup"));

            await Start("shared-parent", "shared", "sixth", ultra: true);
            var ultraParentBusy = await Assert.ThrowsAsync<SubAgentBusyException>(() =>
                Start("shared-parent", "different", "seventh", ultra: true));
            Assert.Contains("parent session is busy (6", ultraParentBusy.Message);
            var ultraProviderBusy = await Assert.ThrowsAsync<SubAgentBusyException>(() =>
                Start("spare-parent", "shared", "seventh", ultra: true));
            Assert.Contains("provider 'shared' is busy (6", ultraProviderBusy.Message);

            await Start("spare-parent", "different", "seventh", ultra: false);
            var eighth = Plan("eighth");
            await manager.StartAsync("unrouted", eighth.Record, eighth.Run, ct);
            var daemonBusy = await Assert.ThrowsAsync<SubAgentBusyException>(() =>
                Start("spare-parent", "different", "ninth", ultra: true));
            Assert.Contains("daemon is busy (8", daemonBusy.Message);

            await manager.CancelAsync("unrouted", "eighth", ct);
            await Start("spare-parent", "different", "ninth", ultra: true);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    private static ProviderConfig Provider(string id) => new()
    {
        Id = id, Kind = "openai", BaseUrl = $"https://{id}.invalid/v1",
        Models = [new ModelConfig { Id = "model", ContextWindow = 128_000, MaxOutput = 512, SubAgentEnabled = true }],
    };

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class HeldClientFactory : ILlmClientFactory, ILlmClient
    {
        private int _invocations;
        public int HeldRequests => Volatile.Read(ref _invocations) - 1;
        public TaskCompletionSource SixEntered { get; } = Signal();
        public TaskCompletionSource Release { get; } = Signal();
        public string Kind => "openai";
        public ILlmClient GetClient(string kind) => this;

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            var invocation = Interlocked.Increment(ref _invocations);
            if (invocation == 7) SixEntered.TrySetResult();
            if (invocation > 1) await Release.Task.WaitAsync(ct);
            yield return new LlmCompleted(new LlmCompletion { Text = "Done", FinishReason = "stop" });
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
