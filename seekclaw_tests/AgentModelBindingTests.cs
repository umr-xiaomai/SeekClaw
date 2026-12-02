using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class AgentModelBindingTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("seekclaw-agent-binding-");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { _root.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData(ReasoningLevel.High, ReasoningLevel.Low)]
    [InlineData(ReasoningLevel.Ultra, ReasoningLevel.Ultra)]
    public async Task FirstAnswerPinsActualFallbackAndItsResolvedSelection(ReasoningLevel preferred, ReasoningLevel expected)
    {
        var config = Config();
        config.Config.ReasoningPreferences["first/preferred"] = preferred;
        var factory = new Client(request =>
        {
            if (request.Provider.Id == "first") throw new LlmException("Preferred route unavailable", 503);
        });
        await using var runtime = CreateRuntime(config, factory);
        var session = runtime.Sessions.Create(runtime.Workspace);

        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "First question", CancellationToken.None,
            pinSessionModel: true);

        Assert.Null(result.Error);
        Assert.Equal(preferred, factory.Requests[0].ReasoningLevel);
        Assert.Equal("fallback/actual", session.Header.ModelRef);
        Assert.Equal(expected, session.Header.ReasoningLevel);
        var durable = runtime.Sessions.Load(runtime.Workspace, session.Header.Id)!;
        Assert.Equal("fallback/actual", durable.Header.ModelRef);
        Assert.Equal(expected, durable.Header.ReasoningLevel);
        Assert.True(durable.Header.HasStarted);
    }

    [Theory]
    [InlineData(null, ReasoningLevel.Low)]
    [InlineData(ReasoningLevel.Ultra, ReasoningLevel.Ultra)]
    public async Task BoundTurnUsesLatestStoredSelectionUnlessExplicit(ReasoningLevel? requested, ReasoningLevel expected)
    {
        var factory = new Client(_ => { });
        await using var runtime = CreateRuntime(Config(), factory);
        var session = runtime.Sessions.Create(runtime.Workspace, ReasoningLevel.High, modelRef: "first/preferred");
        var key = $"{session.FilePath}|{session.Scope}|{session.Header.Id}";
        Task<SeekClaw.Runtime.Agents.AgentTurnResult> pending;
        using (await runtime.Turns.AcquireAsync(key, CancellationToken.None))
        {
            pending = runtime.Agent.RunTurnAsync(session, runtime.Workspace, "Next question", CancellationToken.None,
                reasoningLevel: requested, pinSessionModel: true);
            Assert.False(pending.IsCompleted);
            runtime.Sessions.UpdateMetadata(runtime.Workspace, session.Header.Id, reasoningLevel: ReasoningLevel.Low, markStarted: true);
        }

        Assert.Null((await pending).Error);
        var parentRequests = expected == ReasoningLevel.Ultra
            ? factory.Requests.Where(request => request.MainContext is not null).ToArray()
            : [Assert.Single(factory.Requests)];
        Assert.Equal(expected == ReasoningLevel.Ultra ? 2 : 1, parentRequests.Length);
        Assert.All(parentRequests, request =>
        {
            Assert.Equal(expected, request.ReasoningLevel);
            Assert.Equal("first", request.Provider.Id);
            Assert.Equal("preferred", request.Model.Id);
        });
        Assert.Equal("first/preferred", session.Header.ModelRef);
        Assert.Equal(ReasoningLevel.Low, session.Header.ReasoningLevel);
        var durable = runtime.Sessions.Load(runtime.Workspace, session.Header.Id)!;
        Assert.Equal("first/preferred", durable.Header.ModelRef);
        Assert.Equal(ReasoningLevel.Low, durable.Header.ReasoningLevel);
    }

    [Theory]
    [InlineData("first/preferred")]
    [InlineData("fallback/actual")]
    public async Task FirstAnswerPreservesConcurrentExplicitBindingAndSelection(string explicitModel)
    {
        Action<LlmRequest> bind = null!;
        var factory = new Client(request => bind(request));
        await using var runtime = CreateRuntime(Config(), factory);
        var session = runtime.Sessions.Create(runtime.Workspace);
        bind = _ => runtime.Sessions.UpdateMetadata(runtime.Workspace, session.Header.Id,
            modelRef: explicitModel, reasoningLevel: ReasoningLevel.Ultra);

        var result = await runtime.Agent.RunTurnAsync(session, runtime.Workspace, "First question", CancellationToken.None,
            pinSessionModel: true);

        Assert.Null(result.Error);
        Assert.Equal(ReasoningLevel.High, Assert.Single(factory.Requests).ReasoningLevel);
        Assert.Equal(explicitModel, session.Header.ModelRef);
        Assert.Equal(ReasoningLevel.Ultra, session.Header.ReasoningLevel);
        var durable = runtime.Sessions.Load(runtime.Workspace, session.Header.Id)!;
        Assert.Equal(explicitModel, durable.Header.ModelRef);
        Assert.Equal(ReasoningLevel.Ultra, durable.Header.ReasoningLevel);
    }

    private ConfigStore Config()
    {
        var config = new ConfigStore(Path.Combine(_root.FullName, "config.json"), Path.Combine(_root.FullName, "state.json"));
        config.Config.Providers =
        [
            Model("first", "preferred", [ReasoningLevel.Low, ReasoningLevel.High], ReasoningLevel.High),
            Model("fallback", "actual", [ReasoningLevel.Low], ReasoningLevel.Low),
        ];
        config.Config.Provider = "first";
        config.Config.Model = "preferred";
        config.Config.Routing.Fallback = ["fallback/actual"];
        config.Config.Routing.Retry.BaseDelaySeconds = 0;
        config.Config.Agent.EnableCrossSessionMemory = false;
        return config;
    }

    private static ProviderConfig Model(string provider, string id, List<ReasoningLevel> levels, ReasoningLevel defaultLevel) => new()
    {
        Id = provider, Kind = "openai", BaseUrl = $"https://{provider}.invalid/v1",
        Models =
        [
            new ModelConfig
            {
                Id = id, ContextWindow = 128_000, MaxOutput = 1_024,
                Capabilities = new ModelCapabilities { SupportedReasoningLevels = levels, DefaultReasoningLevel = defaultLevel },
            },
        ],
    };

    private SeekClawRuntime CreateRuntime(IConfigStore config, ILlmClientFactory factory) =>
        SeekClawRuntime.CreateIsolated(new WorkspaceInfo { Root = _root.FullName, ProjectKinds = [] },
            configureServices: services =>
            {
                services.AddSingleton(config);
                services.AddSingleton(new SeekClawDatabase(Path.Combine(_root.FullName, "model-binding.db")));
                services.AddSingleton(factory);
            });

    private sealed class Client(Action<LlmRequest> onSend) : ILlmClientFactory, ILlmClient
    {
        private readonly ConcurrentQueue<LlmRequest> _requests = new();
        public IReadOnlyList<LlmRequest> Requests => _requests.ToArray();
        public string Kind => "openai";
        public ILlmClient GetClient(string kind) => this;
        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            _requests.Enqueue(request);
            onSend(request);
            yield return new LlmCompleted(new LlmCompletion { Text = "Answer", FinishReason = "stop" });
        }
    }
}
