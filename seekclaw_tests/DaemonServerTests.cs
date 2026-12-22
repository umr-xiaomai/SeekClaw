using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Daemon;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Goals;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Presentation;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests : IAsyncDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(), "seekclaw-daemon-tests", Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _serverCts = new();
    private readonly List<IAsyncDisposable> _asyncDisposables = [];
    private SeekClawRuntime? _runtime;
    private DaemonServer? _server;

    public DaemonServerTests() => Directory.CreateDirectory(_tempDir);

    [Fact]
    public async Task DetachedSubAgent_ProgressRoutesToParentAfterChatCompletes()
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));
        await connection.SendAsync(1, "chat", new JsonObject { ["message"] = "test" });
        var done = await connection.ReadUntilAsync(item => (string?)item["event"] == "done");
        var parent = (string?)done["sessionId"];
        Assert.False(string.IsNullOrWhiteSpace(parent));
        _runtime!.SubAgentTasks.PublishDetached(parent!, new SubAgentProgressEvent("child", "coder", "Used edit_file",
            Kind: "tool_done", ChildSessionId: "child-session")
        {
            BatchId = "batch",
            SourceToolId = "dispatch",
            RunId = "dispatch",
            Tool = new("tool", "edit_file", "file.txt", "{}", "Updated", "done", "file.txt", "+new"),
        });
        var progress = await connection.ReadUntilAsync(item => (string?)item["event"] == "subagent_progress");
        Assert.Equal(0L, (long?)progress["id"]);
        Assert.Equal(parent, (string?)progress["sessionId"]);
        var details = progress["details"]!;
        Assert.Equal(parent, (string?)details["parentSessionId"]);
        Assert.Equal("dispatch", (string?)details["runId"]);
        Assert.Equal("child-session", (string?)details["childSessionId"]);
        Assert.Equal("+new", (string?)details["tool"]?["diff"]);
    }

    [Fact]
    public async Task StreamRecovery_EventsRemainNonterminal_AndSessionGetRestoresFailure()
    {
        var connection = await StartServerAsync((session, _, _, _) =>
        {
            _runtime!.Events.Publish(new ProviderRetryEvent("test/model", 1, "ResponseEnded", TimeSpan.FromSeconds(1)));
            _runtime.Events.Publish(new AssistantStreamResetEvent("test/model", 7, 12, ContextCompactionRetry: true));
            _runtime.Sessions.Append(session, new ChatMessage
            {
                Role = ChatRole.Assistant, Text = "partial", Thinking = "thought", ModelRef = "test/model",
                FinishReason = "error", ErrorMessage = "ResponseEnded",
            });
            return Task.FromResult(new AgentTurnResult("partial", false, "ResponseEnded"));
        });
        await connection.SendAsync(1, "chat", new JsonObject { ["message"] = "test" });
        var retry = await connection.ReadUntilAsync(item => item["event"]!.GetValue<string>() == "provider_retry");
        Assert.Equal(1, retry["details"]!["attempt"]!.GetValue<int>());
        var reset = await connection.ReadUntilAsync(item => item["event"]!.GetValue<string>() == "stream_reset");
        Assert.Equal(7, reset["details"]!["textLength"]!.GetValue<int>());
        Assert.Equal(12, reset["details"]!["thinkingLength"]!.GetValue<int>());
        Assert.True(reset["details"]!["contextCompactionRetry"]!.GetValue<bool>());
        var failure = await connection.ReadUntilAsync(item => item["event"]!.GetValue<string>() == "error");
        Assert.Equal("ResponseEnded", failure["data"]!.GetValue<string>());
        await connection.SendAsync(2, "session.get", new JsonObject { ["id"] = failure["sessionId"]!.GetValue<string>() });
        var saved = ParseData(await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 2));
        var message = Assert.Single(saved["messages"]!.AsArray())!;
        Assert.Equal("partial", message["text"]!.GetValue<string>());
        Assert.Equal("error", message["finishReason"]!.GetValue<string>());
        Assert.Equal("ResponseEnded", message["errorMessage"]!.GetValue<string>());
        Assert.Equal("test/model", message["modelRef"]!.GetValue<string>());
    }

    [Fact]
    public async Task PausingGoalThroughDaemonCancelsTurnAndKeepsSavedProgress()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = await StartServerAsync(async (_, _, _, ct) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled.SetResult();
                throw;
            }
            throw new InvalidOperationException("The turn should remain active until cancelled.");
        });
        var runtime = _runtime!;
        var workspace = runtime.Workspace;
        var session = runtime.Sessions.Create(workspace);
        var goal = runtime.Goals.Create(workspace, session.Header.Id, "Verify work", "Tests pass")!;
        runtime.Goals.RecordProgress(workspace, session.Header.Id, goal.Id, "Reviewed sources");
        await connection.SendAsync(1, "chat", new JsonObject
        {
            ["sessionId"] = session.Header.Id,
            ["message"] = "Continue work",
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await connection.SendAsync(2, "goal.pause", new JsonObject
        {
            ["sessionId"] = session.Header.Id,
            ["goalId"] = goal.Id,
        });
        var paused = ParseData(await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 2));
        Assert.Equal(SessionGoal.Paused, paused["status"]!.GetValue<string>());
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await connection.SendAsync(3, "goal.get", new JsonObject { ["sessionId"] = session.Header.Id });
        var saved = ParseData(await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 3));
        Assert.Equal(goal.Id, saved["id"]!.GetValue<string>());
        Assert.Equal(SessionGoal.Paused, saved["status"]!.GetValue<string>());
        Assert.Equal("Reviewed sources", saved["progress"]!.GetValue<string>());
    }

    [Fact]
    public async Task SessionModelRef_RoundTripsThroughDaemonMetadataAndFork()
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));
        _runtime!.ConfigStore.Config.Providers.Add(new ProviderConfig
        {
            Id = "session-test",
            Models = [new ModelConfig { Id = "first" }, new ModelConfig { Id = "second" }],
        });
        await connection.SendAsync(1, "session.new", new JsonObject { ["modelRef"] = "session-test/first" });
        var created = await connection.ReadAsync();
        Assert.Equal("result", created["event"]!.GetValue<string>());
        var id = created["data"]!.GetValue<string>();

        await connection.SendAsync(2, "session.get", new JsonObject { ["id"] = id });
        Assert.Equal("session-test/first", ParseData(await connection.ReadAsync())["modelRef"]!.GetValue<string>());

        await connection.SendAsync(20, "model.switch", new JsonObject { ["model"] = "session-test/second" });
        Assert.Equal("result", (await connection.ReadAsync())["event"]!.GetValue<string>());
        await connection.SendAsync(21, "model.catalog");
        var catalog = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        var configuredDefault = Assert.Single(catalog, item => item!["configuredDefault"]!.GetValue<bool>());
        Assert.Equal("session-test/second", configuredDefault!["ref"]!.GetValue<string>());
        await connection.SendAsync(22, "session.get", new JsonObject { ["id"] = id });
        Assert.Equal("session-test/first", ParseData(await connection.ReadAsync())["modelRef"]!.GetValue<string>());

        await connection.SendAsync(3, "session.update", new JsonObject { ["id"] = id, ["modelRef"] = "session-test/second" });
        Assert.Equal("session-test/second", ParseData(await connection.ReadAsync())["modelRef"]!.GetValue<string>());

        await connection.SendAsync(4, "session.list");
        var listed = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        Assert.Equal("session-test/second", Assert.Single(listed)!["modelRef"]!.GetValue<string>());

        await connection.SendAsync(5, "session.fork", new JsonObject { ["id"] = id });
        Assert.Equal("session-test/second", ParseData(await connection.ReadAsync())["modelRef"]!.GetValue<string>());

        await connection.SendAsync(6, "session.update", new JsonObject { ["id"] = id, ["modelRef"] = null });
        var cleared = ParseData(await connection.ReadAsync()).AsObject();
        Assert.True(cleared.ContainsKey("modelRef"));
        Assert.Null(cleared["modelRef"]);
    }

    [Fact]
    public async Task ModelCapacity_ExposesIndependentSources_AndKeepsAutomaticValuesOutOfManualConfig()
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("", false, null)));
        await connection.SendAsync(1, "provider.upsert", new JsonObject
        {
            ["id"] = "capacity", ["baseUrl"] = "https://example.test/v1",
            ["modelDetails"] = new JsonArray(new JsonObject
            {
                ["id"] = "unknown-capacity", ["detectedContextWindow"] = 240_000,
                ["maxOutputAuto"] = true, ["maxOutput"] = 8_192,
            }),
        });
        var provider = ParseData(await connection.ReadAsync());
        var model = Assert.Single(provider["modelDetails"]!.AsArray())!;
        Assert.Equal(240_000, model["effectiveContextWindow"]!.GetValue<int>());
        Assert.Equal("detected", model["contextWindowSource"]!.GetValue<string>());
        Assert.Equal(60_000, model["effectiveMaxOutput"]!.GetValue<int>());
        Assert.Equal("estimate", model["maxOutputSource"]!.GetValue<string>());

        await connection.SendAsync(2, "model.update", new JsonObject
        {
            ["provider"] = "capacity", ["id"] = "unknown-capacity", ["maxOutputAuto"] = false,
        });
        Assert.Equal("error", (await connection.ReadAsync())["event"]!.GetValue<string>());
        await connection.SendAsync(3, "model.update", new JsonObject
        {
            ["provider"] = "capacity", ["id"] = "unknown-capacity", ["maxOutputAuto"] = false, ["maxOutput"] = 128_000,
            ["contextWindowAuto"] = true, ["contextWindow"] = 999,
        });
        model = ParseData(await connection.ReadAsync());
        Assert.Equal(240_000, model["effectiveContextWindow"]!.GetValue<int>());
        Assert.Equal(128_000, model["effectiveMaxOutput"]!.GetValue<int>());
        Assert.Equal("manual", model["maxOutputSource"]!.GetValue<string>());
        var saved = new ConfigStore(Path.Combine(_tempDir, "config.json"), Path.Combine(_tempDir, "state.json"));
        Assert.NotEqual(999, Assert.Single(saved.Config.FindProvider("capacity")!.Models).ContextWindow);
        Assert.False(Assert.Single(saved.Config.FindProvider("capacity")!.Models).MaxOutputAuto);
    }

    [Fact]
    public async Task CompactSession_IsScoped_AndReturnsNoopBusyAndArchivedResults()
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("", false, null)));
        var workspace = _runtime!.Workspace;
        var session = _runtime.Sessions.Create(workspace);
        JsonObject Request() => new() { ["id"] = session.Header.Id, ["workspace"] = workspace.Root };
        await connection.SendAsync(1, "session.compact", Request());
        Assert.Equal("noop", ParseData(await connection.ReadAsync())["status"]!.GetValue<string>());
        var key = $"{session.FilePath}|{session.Scope}|{session.Header.Id}";
        using (await _runtime.Turns.AcquireAsync(key, CancellationToken.None))
        {
            await connection.SendAsync(2, "session.compact", Request());
            Assert.Equal("busy", ParseData(await connection.ReadAsync())["status"]!.GetValue<string>());
        }
        await connection.SendAsync(3, "session.compact", new JsonObject { ["id"] = session.Header.Id, ["global"] = true });
        Assert.Equal("error", (await connection.ReadAsync())["event"]!.GetValue<string>());
        _runtime.Sessions.UpdateMetadata(workspace, session.Header.Id, archived: true);
        await connection.SendAsync(4, "session.compact", Request());
        Assert.Equal("failed", ParseData(await connection.ReadAsync())["status"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompactSession_LeavesOriginalTranscriptAndAdminGateAvailable(bool cancel)
    {
        var providers = new StubTitleProviders(new LlmCompletion { Text = "Earlier decisions summarized." });
        providers.ResolveActive().Model.ContextWindow = 24_000;
        providers.ResolveActive().Model.MaxOutput = 1024;
        var connection = await StartServerAsync(null, providers: providers);
        var workspace = _runtime!.Workspace;
        var session = _runtime.Sessions.Create(workspace);
        for (var i = 0; i < 12; i++)
        {
            _runtime.Sessions.Append(session, ChatMessage.User($"Turn {i}: " + new string('a', 2500)));
            _runtime.Sessions.Append(session, ChatMessage.Assistant(new string('b', 2500)));
        }
        JsonObject Request() => new() { ["id"] = session.Header.Id, ["workspace"] = workspace.Root };
        await connection.SendAsync(1, "session.compact", Request());
        var summary = await providers.TurnRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("compaction", summary.Purpose);
        var rename = Request();
        rename["title"] = "Still responsive";
        await connection.SendAsync(2, "session.update", rename);
        Assert.Equal("Still responsive", ParseData(await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 2))["title"]!.GetValue<string>());
        JsonNode? result = null;
        if (cancel)
        {
            var stop = Request();
            stop["cancel"] = true;
            await connection.SendAsync(3, "session.compact", stop);
            var ack = await connection.ReadUntilAsync(item =>
            {
                if (item["id"]!.GetValue<int>() == 1) result = ParseData(item);
                return item["id"]!.GetValue<int>() == 3;
            });
            Assert.Equal("cancelling", ParseData(ack)["status"]!.GetValue<string>());
        }
        else providers.ReleaseTurn.TrySetResult();
        result ??= ParseData(await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 1));
        Assert.Equal(cancel ? "cancelled" : "compacted", result["status"]!.GetValue<string>());
        var saved = _runtime.Sessions.Load(workspace, session.Header.Id)!;
        Assert.Equal(session.Messages.Select(message => message.Text), saved.Messages.Select(message => message.Text));
        Assert.Equal(cancel, saved.ContextCheckpoint is null);
    }

    [Fact]
    public async Task ModelReasoningSettings_RoundTripAndSetNewSessionDefault()
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));
        await connection.SendAsync(1, "provider.upsert", new JsonObject
        {
            ["id"] = "reasoning-test",
            ["baseUrl"] = "https://example.test/v1",
            ["modelDetails"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "sparse", ["alias"] = "Sparse Model", ["maxOutput"] = 4096,
                    ["capabilities"] = new JsonObject
                    {
                        ["supportedReasoningLevels"] = new JsonArray("low", "high"),
                        ["defaultReasoningLevel"] = "low",
                        ["tools"] = false,
                    },
                },
                new JsonObject { ["id"] = "gpt-5" }),
        });
        var models = ParseData(await connection.ReadAsync())["modelDetails"]!.AsArray();
        var caps = models[0]!["capabilities"]!.AsObject();
        Assert.Equal(new[] { "low", "high" }, caps["supportedReasoningLevels"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal("low", caps["defaultReasoningLevel"]!.GetValue<string>());
        var legacy = models[1]!["capabilities"]!.AsObject();
        Assert.True(legacy.ContainsKey("supportedReasoningLevels"));
        Assert.Null(legacy["supportedReasoningLevels"]);
        Assert.True(legacy.ContainsKey("defaultReasoningLevel"));
        Assert.Null(legacy["defaultReasoningLevel"]);
        Assert.False(legacy["reasoning"]!.GetValue<bool>());
        var builtIn = models[1]!["reasoning"]!;
        Assert.Equal("builtin", builtIn["source"]!.GetValue<string>());
        Assert.Contains("medium", builtIn["ordinaryLevels"]!.AsArray().Select(item => item!.GetValue<string>()));

        var reloaded = new ConfigStore(Path.Combine(_tempDir, "config.json"), Path.Combine(_tempDir, "state.json"));
        var persistedCaps = reloaded.Config.FindProvider("reasoning-test")!.Models[0].Capabilities;
        Assert.Equal(new[] { ReasoningLevel.Low, ReasoningLevel.High }, persistedCaps.SupportedReasoningLevels);
        Assert.Equal(ReasoningLevel.Low, persistedCaps.DefaultReasoningLevel);

        await connection.SendAsync(2, "provider.use", new JsonObject { ["id"] = "reasoning-test" });
        Assert.Equal("result", (await connection.ReadAsync())["event"]!.GetValue<string>());
        await AssertNewSessionReasoning(3, new JsonObject(), "low");
        await AssertNewSessionReasoning(5, new JsonObject { ["modelRef"] = "reasoning-test/sparse", ["reasoningLevel"] = "none" }, "medium");
        var migratedId = await AssertNewSessionReasoning(51, new JsonObject { ["modelRef"] = "reasoning-test/sparse", ["reasoningLevel"] = "unknown-level" }, "medium");
        await connection.SendAsync(53, "session.update", new JsonObject { ["id"] = migratedId, ["reasoningLevel"] = "none" });
        Assert.Equal("medium", ParseData(await connection.ReadAsync())["reasoningLevel"]!.GetValue<string>());
        await AssertNewSessionReasoning(7, new JsonObject { ["modelRef"] = "reasoning-test/sparse", ["reasoningLevel"] = "ultra" }, "ultra");
        await AssertNewSessionReasoning(9, new JsonObject { ["modelRef"] = "reasoning-test/gpt-5" }, "medium");

        await connection.SendAsync(11, "model.update", new JsonObject
        {
            ["provider"] = "reasoning-test", ["id"] = "sparse",
            ["capabilities"] = new JsonObject { ["supportedReasoningLevels"] = new JsonArray(), ["defaultReasoningLevel"] = null },
        });
        caps = ParseData(await connection.ReadAsync())["capabilities"]!.AsObject();
        Assert.Empty(caps["supportedReasoningLevels"]!.AsArray());
        Assert.Null(caps["defaultReasoningLevel"]);
        Assert.False(caps["tools"]!.GetValue<bool>());

        await connection.SendAsync(12, "model.catalog");
        var catalog = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        var model = Assert.Single(catalog, item => item!["ref"]!.GetValue<string>() == "reasoning-test/sparse")!;
        Assert.Empty(model["capabilities"]!["supportedReasoningLevels"]!.AsArray());
        Assert.Null(model["capabilities"]!["defaultReasoningLevel"]);
        Assert.Equal(4096, model["maxOutput"]!.GetValue<int>());

        reloaded.Reload();
        var persisted = reloaded.Config.FindProvider("reasoning-test")!.Models[0];
        Assert.Equal("Sparse Model", persisted.Alias);
        Assert.Empty(persisted.Capabilities.SupportedReasoningLevels!);
        Assert.Null(persisted.Capabilities.DefaultReasoningLevel);
        Assert.False(persisted.Capabilities.ToolCalling);

        await connection.SendAsync(13, "model.update", new JsonObject
        {
            ["provider"] = "reasoning-test", ["id"] = "sparse",
            ["capabilities"] = new JsonObject { ["supportedReasoningLevels"] = null },
        });
        Assert.Null(ParseData(await connection.ReadAsync())["capabilities"]!["supportedReasoningLevels"]);

        async Task<string> AssertNewSessionReasoning(int requestId, JsonObject parameters, string expected)
        {
            await connection.SendAsync(requestId, "session.new", parameters);
            var created = await connection.ReadAsync();
            Assert.Equal("result", created["event"]!.GetValue<string>());
            var id = created["data"]!.GetValue<string>();
            await connection.SendAsync(requestId + 1, "session.get", new JsonObject { ["id"] = id });
            Assert.Equal(expected, ParseData(await connection.ReadAsync())["reasoningLevel"]!.GetValue<string>());
            return id;
        }
    }

    [Fact]
    public async Task ReasoningDefaults_ArePerModel_AndDraftScopeSurvivesFailedAttachmentSubmitAndRewind()
    {
        var connection = await StartServerAsync((session, _, _, _) =>
        {
            Assert.True(session.Header.HasStarted);
            return Task.FromResult(new AgentTurnResult("", false, "model failed"));
        });
        await Request(1, "provider.upsert", new JsonObject
        {
            ["id"] = "preferences", ["baseUrl"] = "https://example.test/v1",
            ["modelDetails"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "target", ["subAgentEnabled"] = null,
                    ["catalogCapabilities"] = new JsonObject
                    {
                        ["protocol"] = "openai", ["supportedReasoningLevels"] = new JsonArray("max", "high", "xhigh"),
                        ["defaultReasoningLevel"] = "high",
                    },
                },
                new JsonObject { ["id"] = "unknown", ["subAgentEnabled"] = null },
                new JsonObject { ["id"] = "manually-added" }),
        });
        await Request(2, "model.switch", new JsonObject { ["model"] = "preferences/target", ["reasoningLevel"] = "max" });
        var catalog = JsonNode.Parse(await Request(3, "model.defaults.import", new JsonObject
        {
            ["preferences"] = new JsonObject { ["preferences/target"] = "high", ["preferences/unknown"] = "ultra" },
        }))!.AsArray();
        var target = Assert.Single(catalog, m => m!["ref"]!.GetValue<string>() == "preferences/target")!;
        Assert.Equal("max", target["requestDefaultReasoningLevel"]!.GetValue<string>());
        Assert.Equal(new[] { "high", "xhigh", "max", "ultra" }, target["reasoning"]!["selectionLevels"]!.AsArray().Select(item => item!.GetValue<string>()));
        var unknown = Assert.Single(catalog, m => m!["ref"]!.GetValue<string>() == "preferences/unknown")!;
        Assert.Equal(new[] { "auto", "ultra" }, unknown["reasoning"]!["selectionLevels"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal("ultra", unknown["requestDefaultReasoningLevel"]!.GetValue<string>());

        var id = await Request(4, "session.new", new JsonObject { ["modelRef"] = "preferences/target" });
        var draft = JsonNode.Parse(await Request(5, "session.update", new JsonObject
        {
            ["id"] = id, ["modelRef"] = "preferences/unknown",
        }))!;
        Assert.False(draft["hasStarted"]!.GetValue<bool>());
        Assert.Equal("ultra", draft["reasoningLevel"]!.GetValue<string>());
        Assert.Equal("unknown", _runtime!.ConfigStore.Config.Model);
        await Request(6, "session.update", new JsonObject { ["id"] = id, ["reasoningLevel"] = "auto" });
        Assert.Equal(ReasoningLevel.Auto, _runtime.ConfigStore.Config.ReasoningPreferences["preferences/unknown"]);

        await connection.SendAsync(7, "chat", new JsonObject
        {
            ["sessionId"] = id,
            ["images"] = new JsonArray(new JsonObject { ["data"] = "AA==", ["mediaType"] = "image/png", ["name"] = "attachment.png" }),
        });
        var failure = await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 7 && item["event"]!.GetValue<string>() == "error");
        Assert.Equal("model failed", failure["data"]!.GetValue<string>());
        await Request(8, "session.truncate", new JsonObject { ["id"] = id, ["keepCount"] = 0 });
        var saved = JsonNode.Parse(await Request(9, "session.get", new JsonObject { ["id"] = id }))!;
        Assert.True(saved["hasStarted"]!.GetValue<bool>());
        Assert.Empty(saved["messages"]!.AsArray());
        saved = JsonNode.Parse(await Request(10, "session.update", new JsonObject { ["id"] = id, ["modelRef"] = "preferences/target" }))!;
        Assert.Equal("max", saved["reasoningLevel"]!.GetValue<string>());
        await Request(11, "session.update", new JsonObject { ["id"] = id, ["reasoningLevel"] = "xhigh" });
        Assert.Equal("unknown", _runtime.ConfigStore.Config.Model);
        Assert.Equal(ReasoningLevel.Max, _runtime.ConfigStore.Config.ReasoningPreferences["preferences/target"]);
        Assert.True(_runtime.ConfigStore.Config.FindProvider("preferences")!.Models.Single(m => m.Id == "unknown").SubAgentEnabled);
        Assert.True(_runtime.ConfigStore.Config.FindProvider("preferences")!.Models.Single(m => m.Id == "manually-added").SubAgentEnabled);
        await Request(12, "model.update", new JsonObject { ["provider"] = "preferences", ["id"] = "unknown", ["subAgentEnabled"] = false });
        await Request(13, "provider.list");
        Assert.False(_runtime.ConfigStore.Config.FindProvider("preferences")!.Models.Single(m => m.Id == "unknown").SubAgentEnabled);

        async Task<string> Request(int requestId, string method, JsonObject? args = null)
        {
            await connection.SendAsync(requestId, method, args);
            var response = await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == requestId);
            Assert.Equal("result", response["event"]!.GetValue<string>());
            return response["data"]!.GetValue<string>();
        }
    }

    [Theory]
    [InlineData("""{"supportedReasoningLevels":"high"}""", "supportedReasoningLevels")]
    [InlineData("""{"supportedReasoningLevels":["banana"]}""", "supportedReasoningLevels")]
    [InlineData("""{"supportedReasoningLevels":["low", "LOW"]}""", "supportedReasoningLevels")]
    [InlineData("""{"defaultReasoningLevel":3}""", "defaultReasoningLevel")]
    [InlineData("""{"supportedReasoningLevels":["low"],"defaultReasoningLevel":"high"}""", "defaultReasoningLevel")]
    public async Task ModelReasoningSettings_InvalidEditsLeaveConfigurationIntact(string input, string field)
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));
        var model = new ModelConfig { Id = "model", Alias = "Original" };
        var provider = new ProviderConfig { Id = "reasoning-test", BaseUrl = "https://example.test/v1", Models = [model] };
        _runtime!.ConfigStore.Config.Providers.Add(provider);
        _runtime.ConfigStore.Save();

        var draft = new JsonObject { ["id"] = model.Id, ["alias"] = "Changed", ["capabilities"] = JsonNode.Parse(input) };
        await connection.SendAsync(1, "provider.upsert", new JsonObject
        {
            ["id"] = provider.Id,
            ["modelDetails"] = new JsonArray(draft.DeepClone()),
        });
        await AssertRejected();

        draft["provider"] = provider.Id;
        await connection.SendAsync(2, "model.update", draft);
        await AssertRejected();

        async Task AssertRejected()
        {
            var result = await connection.ReadAsync();
            Assert.Equal("error", result["event"]!.GetValue<string>());
            Assert.Contains(field, result["data"]!.GetValue<string>());
            var current = _runtime.ConfigStore.Config.FindProvider(provider.Id)!.Models[0];
            Assert.Equal("Original", current.Alias);
            Assert.Null(current.Capabilities.SupportedReasoningLevels);
            Assert.Null(current.Capabilities.DefaultReasoningLevel);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolCompletion_ForwardsFullOutputAndOptionalMcpContent(bool richContent)
    {
        const string output = "first line\nsecond line\n";
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = output });
        var structured = JsonValue.Create(false);
        var metadata = new JsonObject { ["vendor"] = "test" };
        var connection = await StartServerAsync((_, _, _, _) =>
        {
            _runtime!.Events.Publish(new ToolCallStartedEvent("call", "test_tool", "summary")
            {
                ToolBatchId = "internal:ultra:authored-batch",
            });
            _runtime.Events.Publish(new ToolCallCompletedEvent("call", "test_tool", true, "summary", TimeSpan.FromMilliseconds(12))
            {
                Output = output,
                Content = richContent ? content : null,
                StructuredContent = richContent ? structured : null,
                Metadata = richContent ? metadata : null,
                Widgets = [ArtifactWidget.FromFile(Path.Combine(_tempDir, "demo.html"))],
            });
            return Task.FromResult(new AgentTurnResult("done", false, null));
        });

        await connection.SendAsync(1, "chat", new JsonObject { ["message"] = "run a tool" });
        var start = await connection.ReadUntilAsync(item => item["event"]!.GetValue<string>() == "tool_start");
        Assert.Equal("call", start["details"]!["callId"]!.GetValue<string>());
        Assert.Equal("internal:ultra:authored-batch", start["details"]!["batchId"]!.GetValue<string>());
        var response = await connection.ReadUntilAsync(item => item["event"]!.GetValue<string>() == "tool_done");
        Assert.Equal("summary", response["data"]!.GetValue<string>());
        var details = response["details"]!.AsObject();
        Assert.Equal("call", details["callId"]!.GetValue<string>());
        Assert.Equal(output, details["output"]!.GetValue<string>());
        var widget = Assert.Single(details["widgets"]!.AsArray());
        Assert.Equal("artifact", widget!["kind"]!.GetValue<string>());
        Assert.Equal(1, widget["version"]!.GetValue<int>());
        if (richContent)
        {
            Assert.True(JsonNode.DeepEquals(content, details["content"]));
            Assert.False(details["structuredContent"]!.GetValue<bool>());
            Assert.True(JsonNode.DeepEquals(metadata, details["metadata"]));
            Assert.Null(content.Parent);
            Assert.Null(structured.Parent);
            Assert.Null(metadata.Parent);
        }
        else
        {
            Assert.Null(details["content"]);
            Assert.Null(details["structuredContent"]);
            Assert.Null(details["metadata"]);
        }
        await connection.ReadUntilAsync(item => item["event"]!.GetValue<string>() == "done");
    }

    [Fact]
    public async Task ArtifactRead_RequiresConversationOwnership_AndReturnsFreshBoundedHtml()
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));
        var workspace = _runtime!.Workspace;
        var session = _runtime.Sessions.Create(workspace);
        var other = _runtime.Sessions.Create(workspace);
        var path = Path.Combine(workspace.Root, "demo.html");
        await File.WriteAllTextAsync(path, "<h1>Original</h1>");
        var artifact = ArtifactWidget.FromFile(path);
        _runtime.Sessions.Append(session, ChatMessage.ToolResult("call", "present_artifact", "Presented", true, widgets: [artifact]));

        await connection.SendAsync(1, "session.get", new JsonObject { ["id"] = session.Header.Id });
        var saved = ParseData(await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 1));
        Assert.Equal(artifact.Id, saved["messages"]![0]!["toolWidgets"]![0]!["id"]!.GetValue<string>());

        await connection.SendAsync(2, "artifact.read", new JsonObject { ["sessionId"] = other.Header.Id, ["widgetId"] = artifact.Id });
        Assert.Equal("error", (await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 2))["event"]!.GetValue<string>());
        await File.WriteAllTextAsync(path, "<h1>Updated</h1>");
        await connection.SendAsync(3, "artifact.read", new JsonObject { ["sessionId"] = session.Header.Id, ["widgetId"] = artifact.Id, ["path"] = "ignored.html" });
        var preview = ParseData(await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 3));
        Assert.Equal("<h1>Updated</h1>", preview["html"]!.GetValue<string>());

        await File.WriteAllTextAsync(path, new string('x', 2 * 1024 * 1024 + 1));
        await connection.SendAsync(4, "artifact.read", new JsonObject { ["sessionId"] = session.Header.Id, ["widgetId"] = artifact.Id });
        Assert.Equal("error", (await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 4))["event"]!.GetValue<string>());

        // Even a persisted root override must not bypass a project's boundary.
        var outside = ArtifactWidget.FromFile(Path.Combine(_tempDir, "outside.html"), executionRoot: _tempDir);
        await File.WriteAllTextAsync(outside.Path, "<h1>Outside project</h1>");
        _runtime.Sessions.Append(session, ChatMessage.ToolResult("outside", "test", "", true, widgets: [outside]));
        await connection.SendAsync(5, "artifact.read", new JsonObject { ["sessionId"] = session.Header.Id, ["widgetId"] = outside.Id });
        var rejected = await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 5);
        Assert.Equal("error", rejected["event"]!.GetValue<string>());
        Assert.Contains("outside the workspace root", rejected["data"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArtifactRead_GlobalConversation_UsesRecordedOrLegacyExecutionDirectory(bool recordedRoot)
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));
        var global = new WorkspaceManager().CreateGlobal(Path.Combine(_tempDir, "global-state"));
        var session = _runtime!.Sessions.Create(global);
        var other = _runtime.Sessions.Create(global);
        // The recorded root survives a change in daemon launch directory. Legacy
        // cards use the same working directory as the original global file tools.
        var directory = recordedRoot ? Path.Combine(_tempDir, "execution")
            : Path.Combine(global.WorkingDirectory, ".cache", "artifact-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "demo.html");
            await File.WriteAllTextAsync(path, "<h1>Global preview</h1>");
            var widget = ArtifactWidget.FromFile(path, executionRoot: recordedRoot ? directory : null);
            _runtime.Sessions.Append(session, ChatMessage.ToolResult("call", "present_artifact", "Presented", true, widgets: [widget]));
            await connection.SendAsync(1, "artifact.read", new JsonObject
            {
                ["global"] = true, ["sessionId"] = session.Header.Id, ["widgetId"] = widget.Id,
                ["path"] = Path.Combine(_tempDir, "ignored.html"), ["executionRoot"] = "ignored",
            });
            var response = await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 1);
            Assert.Equal("result", response["event"]!.GetValue<string>());
            Assert.Equal("<h1>Global preview</h1>", ParseData(response)["html"]!.GetValue<string>());
            await connection.SendAsync(2, "artifact.read", new JsonObject
            {
                ["global"] = true, ["sessionId"] = other.Header.Id, ["widgetId"] = widget.Id,
            });
            Assert.Equal("error", (await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 2))["event"]!.GetValue<string>());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task ActiveChat_DoesNotBlockCancellation_AndEndsWithCancelledEvent()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<AgentTurnResult> SlowTurn(
            AgentSession session, WorkspaceInfo workspace, string message, CancellationToken ct)
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new AgentTurnResult("unreachable", false, null);
        }

        var connection = await StartServerAsync(SlowTurn);
        await connection.SendAsync(1, "chat", new JsonObject { ["message"] = "keep working" });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await connection.SendAsync(3, "workspace.open", new JsonObject { ["path"] = _tempDir });
        var openedWorkspace = await connection.ReadAsync();
        Assert.Equal(3, openedWorkspace["id"]!.GetValue<long>());
        Assert.Equal("result", openedWorkspace["event"]!.GetValue<string>());

        await connection.SendAsync(2, "agent.cancel", new JsonObject { ["requestId"] = 1 });

        var responses = new List<JsonObject>();
        while (responses.Count < 2)
            responses.Add(await connection.ReadAsync());

        Assert.Contains(responses, response =>
            response["id"]!.GetValue<long>() == 2
            && response["event"]!.GetValue<string>() == "result");
        Assert.Contains(responses, response =>
            response["id"]!.GetValue<long>() == 1
            && response["event"]!.GetValue<string>() == "cancelled");
    }

    [Fact]
    public async Task Routing_GetAndSet_FailoverEnabled()
    {
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("", false, null)));

        await connection.SendAsync(1, "routing.get");
        var initial = await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 1
                        && response["event"]!.GetValue<string>() == "result");
        var initialData = JsonNode.Parse(initial["data"]!.GetValue<string>())!;
        var initialEnabled = initialData["failoverEnabled"]!.GetValue<bool>();
        Assert.True(initialEnabled); // default on
        Assert.False(initialData["deepSeekOptimizationEnabled"]!.GetValue<bool>()); // default off

        await connection.SendAsync(2, "routing.set", new JsonObject
        {
            ["failoverEnabled"] = false,
            ["deepSeekOptimizationEnabled"] = true,
        });
        var set = await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 2
                        && response["event"]!.GetValue<string>() == "result");
        var setData = JsonNode.Parse(set["data"]!.GetValue<string>())!;
        Assert.False(setData["failoverEnabled"]!.GetValue<bool>());
        Assert.True(setData["deepSeekOptimizationEnabled"]!.GetValue<bool>());

        await connection.SendAsync(3, "routing.get");
        var after = await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 3
                        && response["event"]!.GetValue<string>() == "result");
        var afterData = JsonNode.Parse(after["data"]!.GetValue<string>())!;
        Assert.False(afterData["failoverEnabled"]!.GetValue<bool>());
        Assert.True(afterData["deepSeekOptimizationEnabled"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Advanced_GetAndSet_NetworkEnabled()
    {
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("", false, null)));

        await connection.SendAsync(1, "advanced.get");
        var initial = await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 1
                        && response["event"]!.GetValue<string>() == "result");
        var initialData = JsonNode.Parse(initial["data"]!.GetValue<string>())!;
        Assert.True(initialData["networkEnabled"]!.GetValue<bool>()); // default on
        Assert.True(initialData["worktreesEnabled"]!.GetValue<bool>()); // default on
        Assert.True(initialData["failoverEnabled"]!.GetValue<bool>());

        await connection.SendAsync(2, "advanced.set", new JsonObject
        {
            ["networkEnabled"] = false,
            ["worktreesEnabled"] = false,
        });
        var set = await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 2
                        && response["event"]!.GetValue<string>() == "result");
        var setData = JsonNode.Parse(set["data"]!.GetValue<string>())!;
        Assert.False(setData["networkEnabled"]!.GetValue<bool>());
        Assert.False(setData["worktreesEnabled"]!.GetValue<bool>());

        await connection.SendAsync(3, "advanced.get");
        var after = await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 3
                        && response["event"]!.GetValue<string>() == "result");
        var afterData = JsonNode.Parse(after["data"]!.GetValue<string>())!;
        Assert.False(afterData["networkEnabled"]!.GetValue<bool>());
        Assert.False(afterData["worktreesEnabled"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Advanced_GetAndSet_CrossSessionMemoryEnabled()
    {
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("", false, null)));

        await connection.SendAsync(1, "advanced.get");
        var initial = ParseData(await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 1
                        && response["event"]!.GetValue<string>() == "result"));
        Assert.False(initial["crossSessionMemoryEnabled"]!.GetValue<bool>()); // default off

        await connection.SendAsync(2, "advanced.set", new JsonObject { ["crossSessionMemoryEnabled"] = true });
        var set = ParseData(await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 2
                        && response["event"]!.GetValue<string>() == "result"));
        Assert.True(set["crossSessionMemoryEnabled"]!.GetValue<bool>());

        await connection.SendAsync(3, "advanced.get");
        var after = ParseData(await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 3
                        && response["event"]!.GetValue<string>() == "result"));
        Assert.True(after["crossSessionMemoryEnabled"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Memory_AdminMethods_ListDeleteAndClear()
    {
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("", false, null)));

        var globalWorkspace = new WorkspaceManager().CreateGlobal(Path.Combine(_tempDir, "global-memory"));
        _runtime!.Memories.Save("用户偏好中文回复", globalWorkspace, "session-1");
        _runtime.Memories.Save("依赖管理使用 pnpm", globalWorkspace, "session-2");

        await connection.SendAsync(1, "memory.list");
        var listed = JsonNode.Parse((await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 1
                        && response["event"]!.GetValue<string>() == "result"))["data"]!.GetValue<string>())!
            .AsArray();
        Assert.Equal(2, listed.Count);
        var first = listed.First(item => item!["content"]!.GetValue<string>() == "用户偏好中文回复")!.AsObject();

        await connection.SendAsync(2, "memory.delete", new JsonObject { ["id"] = first["id"]!.GetValue<string>() });
        await connection.ReadUntilAsync(response => response["id"]!.GetValue<long>() == 2
                                                   && response["event"]!.GetValue<string>() == "result");

        await connection.SendAsync(3, "memory.list");
        var remaining = JsonNode.Parse((await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 3
                        && response["event"]!.GetValue<string>() == "result"))["data"]!.GetValue<string>())!
            .AsArray();
        Assert.Single(remaining);
        Assert.Equal("依赖管理使用 pnpm", remaining[0]!["content"]!.GetValue<string>());

        await connection.SendAsync(4, "memory.clear");
        var cleared = ParseData(await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 4
                        && response["event"]!.GetValue<string>() == "result"));
        Assert.Equal(1, cleared["deleted"]!.GetValue<int>());

        await connection.SendAsync(5, "memory.delete", new JsonObject { ["id"] = "missing-id" });
        var failure = await connection.ReadUntilAsync(response => response["id"]!.GetValue<long>() == 5
                                                                && response["event"]!.GetValue<string>() == "error");
        Assert.Contains("Memory not found", failure["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task Schedule_AdminMethods_CrudToggleRunAndList()
    {
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));

        await connection.SendAsync(1, "schedule.create", new JsonObject
        {
            ["name"] = "每日检查",
            ["prompt"] = "检查项目状态",
            ["cron"] = "0 9 * * *",
            ["workspace"] = _tempDir,
        });
        var created = ParseData(await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 1));
        var id = created["id"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(id));

        await connection.SendAsync(2, "schedule.toggle", new JsonObject { ["id"] = id, ["enabled"] = false });
        var toggled = ParseData(await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 2));
        Assert.False(toggled["enabled"]!.GetValue<bool>());

        await connection.SendAsync(3, "schedule.run", new JsonObject { ["id"] = id });
        var run = await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 3);
        Assert.Equal("result", run["event"]!.GetValue<string>());

        // schedule.run acknowledges immediately and executes in the background;
        // poll the list until the (instant) stub turn records its outcome.
        JsonObject? listed = null;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            await connection.SendAsync(4, "schedule.list");
            var listResponse = await connection.ReadUntilAsync(item =>
                item["id"]!.GetValue<long>() == 4 && item["event"]!.GetValue<string>() == "result");
            var listNow = JsonNode.Parse(listResponse["data"]!.GetValue<string>())!.AsArray();
            listed = listNow.FirstOrDefault(item => item!["id"]!.GetValue<string>() == id)?.AsObject();
            if (listed?["lastStatus"]?.GetValue<string>() is not null) break;
            await Task.Delay(50);
        }
        Assert.NotNull(listed);
        Assert.Equal("success", listed!["lastStatus"]!.GetValue<string>());

        await connection.SendAsync(5, "schedule.create", new JsonObject
        {
            ["name"] = "坏任务",
            ["prompt"] = "x",
            ["cron"] = "not a cron",
        });
        var invalid = await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 5);
        Assert.Equal("error", invalid["event"]!.GetValue<string>());
        Assert.Contains("cron", invalid["data"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

        await connection.SendAsync(6, "schedule.delete", new JsonObject { ["id"] = id });
        var deleted = await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 6);
        Assert.Equal("result", deleted["event"]!.GetValue<string>());
        await connection.SendAsync(7, "schedule.get", new JsonObject { ["id"] = id });
        var missing = await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 7);
        Assert.Equal("null", missing["data"]!.GetValue<string>());
        await connection.SendAsync(8, "schedule.update", new JsonObject
        {
            ["id"] = id, ["name"] = "Stale card", ["prompt"] = "Do not resurrect", ["cron"] = "0 9 * * *",
        });
        var stale = await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 8);
        Assert.Equal("error", stale["event"]!.GetValue<string>());
        Assert.Null(_runtime!.Schedules.Get(id));
    }

    [Fact]
    public async Task McpUpsert_ReturnsBeforeTheServerConnects_ThenBroadcastsTheResult()
    {
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));

        await connection.SendAsync(1, "mcp.upsert", new JsonObject
        {
            ["name"] = "background",
            ["scope"] = "global",
            ["server"] = new JsonObject
            {
                ["transport"] = "sse",
                ["url"] = "http://127.0.0.1:9/mcp",
                ["enabled"] = true,
            },
        });

        // Enabling a server must not block on the connection, and the follow-up
        // broadcast can arrive before or after the response, so collect both.
        JsonObject? response = null;
        JsonObject? broadcast = null;
        while (response is null || broadcast is null)
        {
            var message = await connection.ReadAsync();
            var eventName = message["event"]?.GetValue<string>();
            if (eventName == "result" && message["id"]?.GetValue<long>() == 1) response = message;
            else if (eventName == "mcp.updated") broadcast = message;
        }

        var servers = JsonNode.Parse(response!["data"]!.GetValue<string>())!.AsArray();
        Assert.Contains(servers, server => server!["name"]!.GetValue<string>() == "background");
        Assert.Equal(0, broadcast!["id"]!.GetValue<long>());

        // The background connect finished and recorded why the server is offline.
        await connection.SendAsync(2, "mcp.list");
        var listed = JsonNode.Parse((await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 2))
            ["data"]!.GetValue<string>())!.AsArray();
        var entry = listed.OfType<JsonObject>().Single(server => server["name"]!.GetValue<string>() == "background");
        Assert.False(entry["connected"]!.GetValue<bool>());
        Assert.False(entry["connecting"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(entry["error"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Schedule_Upcoming_BroadcastsNotice()
    {
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));
        _runtime!.Events.Publish(new ScheduledTaskUpcomingEvent(
            "upcoming-id", "即将执行", DateTimeOffset.UtcNow.AddMinutes(1)));

        var notice = await connection.ReadUntilAsync(item =>
            item["event"]!.GetValue<string>() == "schedule.upcoming");
        Assert.Equal(0, notice["id"]!.GetValue<long>());
        var details = notice["details"]!.AsObject();
        Assert.Equal("upcoming-id", details["taskId"]!.GetValue<string>());
        Assert.Equal("即将执行", details["name"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(details["runAt"]!.GetValue<string>()));
    }

    [Fact]
    public async Task StructuredBroadcasts_ReachEveryClient_AndContinueAfterward()
    {
        var first = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));
        var second = await ConnectServerAsync(_server!);
        var connections = new[] { first, second };
        foreach (var connection in connections)
        {
            // A reply confirms that the connection is registered before publishing.
            await connection.SendAsync(1, "ping");
            Assert.Equal("pong", (await connection.ReadAsync())["event"]!.GetValue<string>());
        }

        var runAt = DateTimeOffset.UtcNow.AddMinutes(1);
        _runtime!.Events.Publish(new ScheduledTaskUpcomingEvent("shared-task", "通知两个窗口", runAt));
        foreach (var connection in connections)
        {
            var notice = await connection.ReadUntilAsync(item =>
                item["event"]!.GetValue<string>() == "schedule.upcoming");
            Assert.Equal(0, notice["id"]!.GetValue<long>());
            var details = notice["details"]!.AsObject();
            Assert.Equal("shared-task", details["taskId"]!.GetValue<string>());
            Assert.Equal("通知两个窗口", details["name"]!.GetValue<string>());
            Assert.Equal(runAt.ToString("O"), details["runAt"]!.GetValue<string>());
        }

        // A failed broadcast must not silently kill the event-forwarding loop.
        _runtime.Events.Publish(new ScheduledTaskCompletedEvent("shared-task", "通知两个窗口", "session-id", "success"));
        foreach (var connection in connections)
        {
            var notice = await connection.ReadUntilAsync(item =>
                item["event"]!.GetValue<string>() == "schedule.updated");
            var details = notice["details"]!.AsObject();
            Assert.Equal("shared-task", details["taskId"]!.GetValue<string>());
            Assert.Equal("session-id", details["sessionId"]!.GetValue<string>());
            Assert.Equal("success", details["status"]!.GetValue<string>());
        }
    }

    private const string DesktopFileEnvelope = """
        [用户已附加以下本地文件。请直接根据任务需求调用相应的工具（如 read_file、bash 等）读取和处理这些文件，无需让用户手动提供文件路径]：
        - 文件名: "report.pdf" | 绝对路径: "C:\reports\report.pdf"
        - 文件名: "notes.txt" | 绝对路径: "C:\reports\notes.txt"
        """;
    private const string DesktopFilePlaceholder = "请直接查看、分析并处理以上附加的文件。";
    private const string AttachmentReply = "附件记录了季度营收增长及主要影响因素。";
    private const string GeneratedTitle = "季度营收分析";

    [Theory]
    [InlineData("  ", true, false, false)]
    [InlineData(DesktopFileEnvelope + "\n\n" + DesktopFilePlaceholder, false, false, false)]
    [InlineData(DesktopFileEnvelope + "\n\n" + DesktopFilePlaceholder, true, false, false)]
    [InlineData(DesktopFileEnvelope + "\n\n" + DesktopFilePlaceholder, false, true, false)]
    [InlineData(DesktopFileEnvelope + "\n\n" + DesktopFilePlaceholder, false, false, true)]
    public async Task SessionTitle_AttachmentOnlyUsesFinalReplyAfterChatDone(
        string message, bool withImage, bool manualRename, bool titleProviderFails)
    {
        var providers = new StubTitleProviders(new LlmCompletion { Text = AttachmentReply }, titleProviderFails);
        var connection = await StartServerAsync(null, providers: providers);
        var session = _runtime!.Sessions.Create(_runtime.Workspace);
        await SendTitleChatAsync(connection, session, message, withImage);
        await providers.TurnRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // The first user message has already persisted. Neither filenames nor the placeholder should title it.
        var pending = _runtime.Sessions.Load(_runtime.Workspace, session.Header.Id)!;
        Assert.Null(pending.Header.Title);
        Assert.Equal("pending", pending.Header.TitleSource);
        Assert.Equal(message, Assert.Single(pending.Messages).Text);
        Assert.False(providers.TitleRequest.Task.IsCompleted);

        providers.ReleaseTurn.TrySetResult();
        var done = await ReadTitleChatAsync(connection);
        Assert.Equal("done", done["event"]!.GetValue<string>());
        Assert.Equal(AttachmentReply, done["data"]!.GetValue<string>());
        AssertTitleNotice(await ReadTitleChatAsync(connection), session, true);
        var titleRequest = await providers.TitleRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AttachmentReply, Assert.Single(titleRequest.Messages).Text);
        Assert.Contains("assistant's reply", titleRequest.System);
        Assert.Empty(titleRequest.Tools);

        if (manualRename)
        {
            await connection.SendAsync(2, "session.update", new JsonObject { ["id"] = session.Header.Id, ["title"] = "手动标题", ["workspace"] = _runtime.Workspace.Root });
            var rename = await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 2);
            Assert.Equal("result", rename["event"]!.GetValue<string>());
        }
        providers.ReleaseTitle.TrySetResult();
        AssertTitleNotice(await ReadTitleChatAsync(connection), session, false, manualRename || titleProviderFails ? null : GeneratedTitle);
        var saved = _runtime.Sessions.Load(_runtime.Workspace, session.Header.Id)!;
        Assert.Equal(manualRename ? "manual" : titleProviderFails ? "pending" : "generated", saved.Header.TitleSource);
        Assert.Equal(manualRename ? "手动标题" : titleProviderFails ? null : GeneratedTitle, saved.Header.Title);
        Assert.Collection(saved.Messages,
            item => { Assert.Equal(ChatRole.User, item.Role); Assert.Equal(message, item.Text); },
            item => { Assert.Equal(ChatRole.Assistant, item.Role); Assert.Equal(AttachmentReply, item.Text); });
    }

    [Theory]
    [InlineData("")]
    [InlineData(DesktopFileEnvelope + "\n\n用户指示：\n")]
    public async Task SessionTitle_TextWaitsForFirstOutputAndUsesOnlyUserBody(string envelope)
    {
        // Even the literal Desktop fallback counts as user text when it was actually typed.
        var providers = new StubTitleProviders(new LlmCompletion { Text = AttachmentReply });
        var connection = await StartServerAsync(null, providers: providers);
        var session = _runtime!.Sessions.Create(_runtime.Workspace);
        var message = envelope + DesktopFilePlaceholder;
        await SendTitleChatAsync(connection, session, message, withImage: envelope.Length == 0);

        var turnRequest = await providers.TurnRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(providers.TitleRequest.Task.IsCompleted);
        providers.StartOutput.TrySetResult();
        AssertTitleNotice(await ReadTitleChatAsync(connection), session, true);
        var titleRequest = await providers.TitleRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DesktopFilePlaceholder, Assert.Single(titleRequest.Messages).Text);
        Assert.Contains("user's task", titleRequest.System);
        Assert.Equal(message, Assert.Single(turnRequest.Messages).Text);
        var input = _runtime.Sessions.Load(_runtime.Workspace, session.Header.Id)!.Header;
        Assert.Equal("input", input.TitleSource);
        Assert.Equal(DesktopFilePlaceholder, input.Title);

        providers.ReleaseTitle.TrySetResult();
        AssertTitleNotice(await ReadTitleChatAsync(connection), session, false, GeneratedTitle);
        providers.ReleaseTurn.TrySetResult();
        Assert.Equal("done", (await ReadTitleChatAsync(connection))["event"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(" ", "stop", null, false, false, "done")]
    [InlineData("有部分回复", "stop", "模型错误", false, false, "error")]
    [InlineData("有部分回复", "incomplete", null, false, false, "done")]
    [InlineData(AttachmentReply, "stop", null, true, false, "cancelled")]
    [InlineData(AttachmentReply, "stop", null, false, true, "done")]
    public async Task SessionTitle_AttachmentOnlySkipsUnusableOrLaterReplies(
        string text, string finishReason, string? error, bool cancel, bool laterTurn, string terminal)
    {
        var providers = new StubTitleProviders(new LlmCompletion { Text = text, FinishReason = finishReason, ErrorMessage = error });
        var connection = await StartServerAsync(null, providers: providers);
        var session = _runtime!.Sessions.Create(_runtime.Workspace);
        if (laterTurn) _runtime.Sessions.Append(session, ChatMessage.User("", [new("old", "old.png", "image/png", "AQID", 3)]));
        await SendTitleChatAsync(connection, session, DesktopFileEnvelope + "\n\n" + DesktopFilePlaceholder);
        await providers.TurnRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (cancel) await connection.SendAsync(2, "agent.cancel", new JsonObject { ["requestId"] = 1 });
        else providers.ReleaseTurn.TrySetResult();
        Assert.Equal(terminal, (await ReadTitleChatAsync(connection))["event"]!.GetValue<string>());
        AssertTitleNotice(await ReadTitleChatAsync(connection), session, false);
        Assert.False(providers.TitleRequest.Task.IsCompleted);
        var saved = _runtime.Sessions.Load(_runtime.Workspace, session.Header.Id)!;
        Assert.Null(saved.Header.Title);
        Assert.Equal("pending", saved.Header.TitleSource);
    }

    private Task SendTitleChatAsync(TestConnection connection, AgentSession session, string message, bool withImage = false)
    {
        var parameters = new JsonObject { ["sessionId"] = session.Header.Id, ["workspace"] = _runtime!.Workspace.Root, ["message"] = message };
        if (withImage)
            parameters["images"] = new JsonArray(new JsonObject { ["name"] = "chart.png", ["mediaType"] = "image/png", ["data"] = "AQID" });
        return connection.SendAsync(1, "chat", parameters);
    }

    private static Task<JsonObject> ReadTitleChatAsync(TestConnection connection) => connection.ReadUntilAsync(item =>
        item["event"]!.GetValue<string>() is "session.title" or "done" or "error" or "cancelled");

    private static void AssertTitleNotice(JsonObject notice, AgentSession session, bool generating, string? title = null)
    {
        Assert.Equal("session.title", notice["event"]!.GetValue<string>());
        Assert.Equal(session.Header.Id, notice["details"]!["sessionId"]!.GetValue<string>());
        Assert.Equal(generating, notice["details"]!["generating"]!.GetValue<bool>());
        Assert.Equal(title, notice["details"]!["title"]?.GetValue<string>());
    }

    [Fact]
    public async Task Schedule_Completion_BroadcastsUpdatedEvent()
    {
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));

        await connection.SendAsync(1, "schedule.create", new JsonObject
        {
            ["name"] = "广播通知",
            ["prompt"] = "检查项目状态",
            ["cron"] = "0 9 * * *",
            ["workspace"] = _tempDir,
        });
        var created = ParseData(await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 1));
        var id = created["id"]!.GetValue<string>();

        await connection.SendAsync(2, "schedule.run", new JsonObject { ["id"] = id });
        var run = await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 2);
        Assert.Equal("result", run["event"]!.GetValue<string>());

        var updated = await connection.ReadUntilAsync(item =>
            item["event"]!.GetValue<string>() == "schedule.updated");
        Assert.Equal(0, updated["id"]!.GetValue<long>());
        var details = updated["details"]!.AsObject();
        Assert.Equal(id, details["taskId"]!.GetValue<string>());
        Assert.Equal("广播通知", details["name"]!.GetValue<string>());
        Assert.Equal("success", details["status"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(details["sessionId"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ScheduledRun_WhileTurnIsActive_SteersHiddenGuidanceIntoRunningTurn()
    {
        var providers = new SteerGateProviders();
        var connection = await StartServerAsync(null, providers: providers);
        var session = _runtime!.Sessions.Create(_runtime.Workspace);
        _runtime.Sessions.UpdateMetadata(_runtime.Workspace, session.Header.Id, title: "巡检会话");
        var sessionId = session.Header.Id;

        await connection.SendAsync(1, "chat", new JsonObject
        {
            ["message"] = "帮我处理当前请求",
            ["sessionId"] = sessionId,
            ["workspace"] = _runtime.Workspace.Root,
        });
        await providers.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await connection.SendAsync(2, "schedule.create", new JsonObject
        {
            ["name"] = "巡检构建",
            ["prompt"] = "检查构建状态",
            ["cron"] = "0 9 * * *",
            ["workspace"] = _runtime.Workspace.Root,
            ["sessionId"] = sessionId,
        });
        var taskId = ParseData(await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 2))["id"]!.GetValue<string>();

        await connection.SendAsync(3, "schedule.run", new JsonObject { ["id"] = taskId });
        await connection.ReadUntilAsync(item => item["event"]?.GetValue<string>() == "schedule.run"
            && item["details"]?["taskId"]?.GetValue<string>() == taskId
            && item["details"]?["phase"]?.GetValue<string>() == "started");
        // The scheduled prompt queues behind the in-flight model request as hidden guidance.
        await Task.Delay(150);
        providers.ReleaseFirst.TrySetResult();

        var done = await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 1
            && item["event"]?.GetValue<string>() == "done");
        Assert.Equal(sessionId, done["sessionId"]!.GetValue<string>());
        await providers.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = providers.Requests[1];
        Assert.Contains(second.Messages, message => message.Role == ChatRole.User
            && message.Text.StartsWith(SessionHistory.ScheduledRunPrefix, StringComparison.Ordinal)
            && message.Text.Contains("检查构建状态", StringComparison.Ordinal));
        Assert.Contains(second.Messages, message => message.Role == ChatRole.User && message.Text == "帮我处理当前请求");

        string? lastStatus = null;
        string? lastOutput = null;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var persisted = _runtime.Schedules.Get(taskId)!;
            lastStatus = persisted.LastStatus;
            lastOutput = persisted.LastOutput;
            if (lastStatus is not null) break;
            await Task.Delay(50);
        }
        Assert.Equal("success", lastStatus);
        Assert.Equal("巡检结果：构建已通过", lastOutput);

        var saved = _runtime.Sessions.Load(_runtime.Workspace, sessionId)!;
        Assert.Collection(saved.Messages,
            message => { Assert.Equal(ChatRole.User, message.Role); Assert.Equal("帮我处理当前请求", message.Text); },
            message => { Assert.Equal(ChatRole.Assistant, message.Role); Assert.Equal("先处理你的请求", message.Text); },
            message => { Assert.Equal(ChatRole.User, message.Role); Assert.True(SessionHistory.IsScheduledRun(message.Text)); Assert.Contains("检查构建状态", message.Text); },
            message => { Assert.Equal(ChatRole.Assistant, message.Role); Assert.Equal("巡检结果：构建已通过", message.Text); });
    }

    [Fact]
    public async Task ActiveChat_AcceptsSteeringWithoutCancellingTheTurn()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<AgentTurnResult> SlowTurn(
            AgentSession session, WorkspaceInfo workspace, string message, CancellationToken ct)
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new AgentTurnResult("unreachable", false, null);
        }

        var connection = await StartServerAsync(SlowTurn);
        await connection.SendAsync(10, "session.new");
        var sessionId = (await connection.ReadAsync())["data"]!.GetValue<string>();
        await connection.SendAsync(1, "chat", new JsonObject
        {
            ["message"] = "keep working",
            ["sessionId"] = sessionId,
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await connection.SendAsync(2, "agent.steer", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["message"] = "also consider the edge cases",
        });
        var steering = await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 2
                        && response["event"]!.GetValue<string>() == "result");
        Assert.Equal("guidance queued", steering["data"]!.GetValue<string>());

        await connection.SendAsync(3, "agent.cancel", new JsonObject { ["requestId"] = 1 });
        var cancelled = await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 1
                        && response["event"]!.GetValue<string>() == "cancelled");
        Assert.Equal(sessionId, cancelled["sessionId"]!.GetValue<string>());
    }

    [Fact]
    public async Task MultipleExplicitSessions_RunConcurrently_AndCancelIndependently()
    {
        var startedCount = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<AgentTurnResult> SlowTurn(
            AgentSession session, WorkspaceInfo workspace, string message, CancellationToken ct)
        {
            if (Interlocked.Increment(ref startedCount) == 2) bothStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new AgentTurnResult("unreachable", false, null);
        }

        var connection = await StartServerAsync(SlowTurn);
        await connection.SendAsync(10, "session.new");
        var firstSession = (await connection.ReadAsync())["data"]!.GetValue<string>();
        await connection.SendAsync(11, "session.new");
        var secondSession = (await connection.ReadAsync())["data"]!.GetValue<string>();

        await connection.SendAsync(1, "chat", new JsonObject
        {
            ["message"] = "first",
            ["sessionId"] = firstSession,
        });
        await connection.SendAsync(2, "chat", new JsonObject
        {
            ["message"] = "second",
            ["sessionId"] = secondSession,
        });
        await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await connection.SendAsync(3, "agent.cancel", new JsonObject { ["requestId"] = 1 });
        var firstCancelled = await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 1
                        && response["event"]!.GetValue<string>() == "cancelled");
        Assert.Equal(firstSession, firstCancelled["sessionId"]!.GetValue<string>());

        await connection.SendAsync(4, "agent.cancel", new JsonObject { ["requestId"] = 2 });
        var secondCancelled = await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 2
                        && response["event"]!.GetValue<string>() == "cancelled");
        Assert.Equal(secondSession, secondCancelled["sessionId"]!.GetValue<string>());
    }

    [Fact]
    public async Task AgentCancel_WithoutTarget_ReturnsError()
    {
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("", false, null)));

        await connection.SendAsync(1, "agent.cancel");
        var response = await connection.ReadAsync();

        Assert.Equal(1, response["id"]!.GetValue<long>());
        Assert.Equal("error", response["event"]!.GetValue<string>());
        Assert.Contains("requestId", response["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task AgentCancel_BySession_OnlyCancelsThatSession()
    {
        var startedCount = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<AgentTurnResult> SlowTurn(
            AgentSession session, WorkspaceInfo workspace, string message, CancellationToken ct)
        {
            if (Interlocked.Increment(ref startedCount) == 2) bothStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new AgentTurnResult("unreachable", false, null);
        }

        var connection = await StartServerAsync(SlowTurn);
        await connection.SendAsync(10, "session.new");
        var firstSession = (await connection.ReadAsync())["data"]!.GetValue<string>();
        await connection.SendAsync(11, "session.new");
        var secondSession = (await connection.ReadAsync())["data"]!.GetValue<string>();

        await connection.SendAsync(1, "chat", new JsonObject
        {
            ["message"] = "first",
            ["sessionId"] = firstSession,
        });
        await connection.SendAsync(2, "chat", new JsonObject
        {
            ["message"] = "second",
            ["sessionId"] = secondSession,
        });
        await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await connection.SendAsync(3, "agent.cancel", new JsonObject { ["sessionId"] = firstSession });
        var firstCancelled = await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 1
                        && response["event"]!.GetValue<string>() == "cancelled");
        Assert.Equal(firstSession, firstCancelled["sessionId"]!.GetValue<string>());

        await Task.Delay(100);
        await connection.SendAsync(4, "agent.cancel", new JsonObject { ["requestId"] = 2 });
        var secondCancelled = await connection.ReadUntilAsync(
            response => response["id"]!.GetValue<long>() == 2
                        && response["event"]!.GetValue<string>() == "cancelled");
        Assert.Equal(secondSession, secondCancelled["sessionId"]!.GetValue<string>());
    }

    [Fact]
    public async Task ConcurrentRequests_AreDispatchedConcurrently_WithoutHeadOfLineBlocking()
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("", false, null)));

        // Send 10 different concurrent requests simultaneously
        var requestIds = Enumerable.Range(100, 10).Select(i => (long)i).ToList();
        foreach (var id in requestIds)
        {
            var method = id % 2 == 0 ? "ping" : "protocol.info";
            await connection.SendAsync(id, method);
        }

        // Read all 10 responses, verifying no blocking or corruption
        var receivedIds = new HashSet<long>();
        for (var i = 0; i < requestIds.Count; i++)
        {
            var resp = await connection.ReadAsync();
            var respId = resp["id"]!.GetValue<long>();
            receivedIds.Add(respId);
        }

        Assert.Equal(requestIds.Count, receivedIds.Count);
        foreach (var id in requestIds)
        {
            Assert.Contains(id, receivedIds);
        }
    }

    [Fact]
    public async Task ChatError_ReturnsProviderDetailInsteadOfRuntimeSummary()
    {
        const string detail = "openai returned HTTP 401: Invalid API key supplied";
        var connection = await StartServerAsync((_, _, _, _) =>
        {
            _runtime!.Events.Publish(new ErrorEvent("LLM request failed", detail));
            return Task.FromResult(new AgentTurnResult("", false, detail));
        });

        await connection.SendAsync(4, "chat", new JsonObject { ["message"] = "hello" });
        var response = await connection.ReadAsync();

        Assert.Equal(4, response["id"]!.GetValue<long>());
        Assert.Equal("error", response["event"]!.GetValue<string>());
        Assert.Equal(detail, response["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task ChatTurn_SendsDoneBeforePostTurnMaintenanceCompletes()
    {
        var maintenance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = await StartServerAsync((_, _, _, _) =>
            Task.FromResult(new AgentTurnResult("ok", false, null, maintenance.Task)));

        await connection.SendAsync(21, "chat", new JsonObject { ["message"] = "hello" });
        var response = await connection.ReadAsync();

        // Cross-session memory extraction is an extra model round trip that runs after the
        // answer. The terminal response must not wait for it, otherwise the desktop keeps
        // the turn "running" for seconds after the last sentence was already rendered.
        Assert.Equal(21, response["id"]!.GetValue<long>());
        Assert.Equal("done", response["event"]!.GetValue<string>());
        Assert.False(maintenance.Task.IsCompleted);

        // The connection keeps serving new turns while maintenance is still draining.
        await connection.SendAsync(22, "chat", new JsonObject { ["message"] = "again" });
        var second = await connection.ReadAsync();
        Assert.Equal(22, second["id"]!.GetValue<long>());
        Assert.Equal("done", second["event"]!.GetValue<string>());

        maintenance.SetResult();
    }

    [Fact]
    public async Task ImageOnlyChat_SendsAndPersistsUserAttachmentsWithoutViewedMarkers()
    {
        const int requestId = 40;
        var providers = new StubTitleProviders(new LlmCompletion { Text = "ok", FinishReason = "stop" });
        providers.ReleaseTurn.SetResult();
        var connection = await StartServerAsync(null, providers: providers);
        var workspace = _runtime!.Workspace;
        var session = _runtime.Sessions.Create(workspace);
        _runtime.Sessions.UpdateMetadata(workspace, session.Header.Id, title: "Image test");
        ChatImageAttachment[] attachments =
        [
            new("one", "one.png", "image/png", "AQID", 3),
            new("two", "two.webp", "image/webp", "BAUG", 3),
        ];

        await connection.SendAsync(requestId, "chat", new JsonObject
        {
            ["sessionId"] = session.Header.Id,
            ["workspace"] = workspace.Root,
            ["images"] = new JsonArray(attachments.Select(image => (JsonNode)new JsonObject
            {
                ["id"] = image.Id,
                ["name"] = image.Name,
                ["mediaType"] = image.MediaType,
                ["data"] = image.Data,
            }).ToArray()),
        });

        // The daemon drains turn events before sending the terminal response.
        var eventNames = new List<string>();
        var terminal = await connection.ReadUntilAsync(response =>
        {
            if (response["id"]!.GetValue<long>() != requestId) return false;
            var name = response["event"]!.GetValue<string>();
            eventNames.Add(name);
            return name is "done" or "error" or "cancelled";
        });
        Assert.Equal("done", terminal["event"]!.GetValue<string>());
        Assert.Equal("ok", terminal["data"]!.GetValue<string>());

        var request = await providers.TurnRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var userInput = Assert.Single(request.Messages, message => message.Role == ChatRole.User);
        Assert.Equal("", userInput.Text);
        Assert.Equal(attachments, userInput.Images);

        var saved = _runtime.Sessions.Load(workspace, session.Header.Id)!;
        Assert.Collection(saved.Messages,
            user =>
            {
                Assert.Equal(ChatRole.User, user.Role);
                Assert.Equal("", user.Text);
                Assert.Equal(attachments, user.Images);
            },
            assistant =>
            {
                Assert.Equal(ChatRole.Assistant, assistant.Role);
                Assert.Equal("ok", assistant.Text);
                Assert.Null(assistant.Images);
            });
        Assert.Multiple(
            () => Assert.DoesNotContain("image_view", eventNames),
            () => Assert.All(saved.Messages, message => Assert.Null(message.ViewedImages)));
    }

    [Fact]
    public async Task ImageChat_RejectsUnsupportedMediaTypeBeforeStartingTurn()
    {
        var connection = await StartServerAsync((_, _, _, _) =>
            Task.FromResult(new AgentTurnResult("should not run", false, null)));

        await connection.SendAsync(41, "chat", new JsonObject
        {
            ["images"] = new JsonArray(new JsonObject
            {
                ["name"] = "vector.svg",
                ["mediaType"] = "image/svg+xml",
                ["data"] = "AQID",
            })
        });

        var response = await connection.ReadAsync();
        Assert.Equal("error", response["event"]!.GetValue<string>());
        Assert.Contains("Unsupported image type", response["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task SessionGet_ReturnsPersistedImagesAndViewedReferences()
    {
        var workspace = CreateWorkspace("image-session");
        var connection = await StartServerAsync((_, _, _, _) =>
            Task.FromResult(new AgentTurnResult("ok", false, null)), workspace);
        var session = _runtime!.Sessions.Create(_runtime.Workspace);
        _runtime.Sessions.Append(session, SeekClaw.Runtime.Providers.ChatMessage.User("inspect",
        [
            new SeekClaw.Runtime.Providers.ChatImageAttachment(
                "screen-1", "screen.png", "image/png", "AQID", 3),
        ]));
        _runtime.Sessions.Append(session, new SeekClaw.Runtime.Providers.ChatMessage
        {
            Role = SeekClaw.Runtime.Providers.ChatRole.Assistant,
            Text = "done",
            ViewedImages =
            [
                new SeekClaw.Runtime.Providers.ChatImageReference("screen-1", "screen.png"),
            ],
        });

        await connection.SendAsync(42, "session.get", new JsonObject
        {
            ["id"] = session.Header.Id,
            ["workspace"] = workspace,
        });

        var restored = ParseData(await connection.ReadAsync());
        var messages = restored["messages"]!.AsArray();
        Assert.Equal("screen.png", messages[0]!["images"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("AQID", messages[0]!["images"]![0]!["data"]!.GetValue<string>());
        Assert.Equal("screen-1", messages[1]!["viewedImages"]![0]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task WorkspaceModeAndProtocolMethods_ReturnRuntimeStateAndPersistChanges()
    {
        var workspaceA = CreateWorkspace("workspace-a");
        var workspaceB = CreateWorkspace("workspace-b", "{\"mode\":\"edit\"}");
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)),
            workspaceA);

        await connection.SendAsync(1, "protocol.info");
        var protocol = ParseData(await connection.ReadAsync());
        Assert.Equal(DaemonServer.ProtocolVersion, protocol["version"]!.GetValue<string>());
        Assert.Contains("agent.cancel", protocol["methods"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Contains("agent.steer", protocol["methods"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Contains("session.compact", protocol["methods"]!.AsArray().Select(node => node!.GetValue<string>()));

        await connection.SendAsync(2, "workspace.open", new JsonObject { ["path"] = workspaceB });
        var opened = ParseData(await connection.ReadAsync());
        Assert.Equal(Path.GetFullPath(workspaceB), opened["path"]!.GetValue<string>());

        await connection.SendAsync(3, "agent.mode.switch", new JsonObject { ["mode"] = "readonly" });
        var modeResponse = await connection.ReadAsync();
        Assert.Equal("readonly", modeResponse["data"]!.GetValue<string>());

        await connection.SendAsync(4, "agent.mode.get");
        var currentMode = await connection.ReadAsync();
        Assert.Equal("readonly", currentMode["data"]!.GetValue<string>());

        var persisted = JsonNode.Parse(await File.ReadAllTextAsync(
            TestWorkspaceManager().Detect(workspaceB).ConfigFile))!.AsObject();
        Assert.False(Directory.Exists(Path.Combine(workspaceB, ".seekclaw")));
        Assert.Equal("readonly", persisted["mode"]!.GetValue<string>());

        await connection.SendAsync(5, "workspace.open", new JsonObject
        {
            ["path"] = Path.Combine(_tempDir, "missing"),
        });
        var missing = await connection.ReadAsync();
        Assert.Equal("error", missing["event"]!.GetValue<string>());

        await connection.SendAsync(6, "workspace.open", new JsonObject { ["path"] = SeekClawPaths.Home });
        var forbidden = await connection.ReadAsync();
        Assert.Equal("error", forbidden["event"]!.GetValue<string>());
        Assert.Contains(SeekClawPaths.Home, forbidden["data"]!.GetValue<string>());

        await connection.SendAsync(7, "workspace.get");
        Assert.Equal(opened["path"]!.GetValue<string>(), ParseData(await connection.ReadAsync())["path"]!.GetValue<string>());
    }

    [Fact]
    public async Task AdministrativeMethods_ManageWorkspaceProvidersMcpSkillsAndDiagnostics()
    {
        var workspace = CreateWorkspace("admin-workspace", """
            {
              "mcp": {
                "servers": {
                  "inline-test": {
                    "transport": "stdio",
                    "command": "old-command",
                    "enabled": false
                  }
                }
              }
            }
            """);
        var skillDirectory = Path.Combine(TestWorkspaceManager().Detect(workspace).SkillsDir, "reviewer");
        Directory.CreateDirectory(skillDirectory);
        await File.WriteAllTextAsync(Path.Combine(skillDirectory, "prompt.txt"), "Review changes carefully.");
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)),
            workspace);

        await connection.SendAsync(11, "provider.upsert", new JsonObject
        {
            ["id"] = "local",
            ["kind"] = "openai",
            ["baseUrl"] = "http://localhost:11434/v1",
            ["apiKey"] = "secret-test-key",
            ["models"] = new JsonArray("test-model"),
        });
        var provider = ParseData(await connection.ReadAsync());
        Assert.True(provider["apiKeyConfigured"]!.GetValue<bool>());
        Assert.Equal("secret-test-key", provider["apiKey"]!.GetValue<string>());

        // The desktop receives the directly stored key for editing. Older clients that submit
        // an empty value still preserve it unless they explicitly request clearApiKey.
        await connection.SendAsync(111, "provider.upsert", new JsonObject
        {
            ["id"] = "local",
            ["kind"] = "openai",
            ["baseUrl"] = "http://localhost:11434/v1",
            ["apiKey"] = "",
            ["models"] = new JsonArray("test-model"),
        });
        provider = ParseData(await connection.ReadAsync());
        Assert.True(provider["apiKeyConfigured"]!.GetValue<bool>());
        Assert.Equal("secret-test-key", provider["apiKey"]!.GetValue<string>());
        var reloadedStore = new ConfigStore(
            Path.Combine(_tempDir, "config.json"),
            Path.Combine(_tempDir, "state.json"));
        Assert.Equal("secret-test-key", reloadedStore.Config.FindProvider("local")!.ApiKey);

        await connection.SendAsync(112, "provider.upsert", new JsonObject
        {
            ["id"] = "local",
            ["kind"] = "openai",
            ["baseUrl"] = "http://localhost:11434/v1",
            ["clearApiKey"] = true,
            ["models"] = new JsonArray("test-model"),
        });
        provider = ParseData(await connection.ReadAsync());
        Assert.False(provider["apiKeyConfigured"]!.GetValue<bool>());
        Assert.Null(provider["apiKey"]);

        await connection.SendAsync(13, "provider.use", new JsonObject { ["id"] = "local" });
        Assert.Equal("local", (await connection.ReadAsync())["data"]!.GetValue<string>());

        await connection.SendAsync(131, "model.update", new JsonObject
        {
            ["provider"] = "local",
            ["id"] = "test-model",
            ["contextWindow"] = 64_000,
            ["maxOutput"] = 4_096,
            ["vision"] = true,
        });
        var updatedModel = ParseData(await connection.ReadAsync());
        Assert.Equal(64_000, updatedModel["contextWindow"]!.GetValue<int>());
        Assert.True(updatedModel["vision"]!.GetValue<bool>());
        await connection.SendAsync(132, "model.catalog");
        var catalog = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        Assert.Contains(catalog, item => item!["ref"]!.GetValue<string>() == "local/test-model"
            && item["contextWindow"]!.GetValue<int>() == 64_000
            && item["capabilities"]!["vision"]!.GetValue<bool>());

        await connection.SendAsync(14, "mcp.upsert", new JsonObject
        {
            ["name"] = "inline-test",
            ["scope"] = "workspace",
            ["server"] = new JsonObject
            {
                ["transport"] = "stdio",
                ["command"] = "updated-command",
                ["enabled"] = false,
            },
        });
        var mcpServers = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        Assert.Contains(mcpServers, server => server!["name"]!.GetValue<string>() == "inline-test");
        Assert.Contains("updated-command", await File.ReadAllTextAsync(
            TestWorkspaceManager().Detect(workspace).ConfigFile));
        Assert.False(Directory.Exists(Path.Combine(workspace, ".seekclaw")));

        await connection.SendAsync(15, "skill.list");
        var skills = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        Assert.Contains(skills, skill => skill!["name"]!.GetValue<string>() == "reviewer");
        await connection.SendAsync(16, "skill.toggle", new JsonObject
        {
            ["name"] = "reviewer",
            ["enabled"] = false,
        });
        skills = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        Assert.Contains(skills, skill =>
            skill!["name"]!.GetValue<string>() == "reviewer"
            && !skill["enabled"]!.GetValue<bool>());

        await connection.SendAsync(17, "usage.get");
        var usage = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        Assert.All(usage, item =>
        {
            Assert.NotNull(item!["model"]);
            Assert.Null(item["cost"]);
        });

        await connection.SendAsync(171, "usage.timeline", new JsonObject { ["days"] = 7 });
        var timeline = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        Assert.Equal(7, timeline.Count);
        Assert.All(timeline, point =>
        {
            Assert.NotNull(point!["date"]);
            Assert.NotNull(point!["totalTokens"]);
            Assert.NotNull(point!["calls"]);
        });

        await connection.SendAsync(18, "doctor.run");
        var checks = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        Assert.NotEmpty(checks);

        await connection.SendAsync(181, "project.upsert", new JsonObject
        {
            ["id"] = "desktop-project",
            ["path"] = workspace,
            ["name"] = "Desktop project",
        });
        var project = ParseData(await connection.ReadAsync());
        Assert.Equal("desktop-project", project["id"]!.GetValue<string>());
        await connection.SendAsync(182, "project.list");
        var projects = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        Assert.Contains(projects, item => item!["id"]!.GetValue<string>() == "desktop-project");

        await connection.SendAsync(19, "session.new", new JsonObject { ["reasoningLevel"] = "xhigh" });
        var sessionId = (await connection.ReadAsync())["data"]!.GetValue<string>();
        await connection.SendAsync(20, "session.get", new JsonObject { ["id"] = sessionId });
        var session = ParseData(await connection.ReadAsync());
        Assert.Equal(sessionId, session["id"]!.GetValue<string>());
        Assert.Equal("xhigh", session["reasoningLevel"]!.GetValue<string>());

        await connection.SendAsync(21, "session.update", new JsonObject
        {
            ["id"] = sessionId,
            ["title"] = "Desktop task",
            ["workspace"] = workspace,
            ["reasoningLevel"] = "ultra",
        });
        session = ParseData(await connection.ReadAsync());
        Assert.Equal("Desktop task", session["title"]!.GetValue<string>());
        Assert.Equal("ultra", session["reasoningLevel"]!.GetValue<string>());

        await connection.SendAsync(22, "session.archive", new JsonObject
        {
            ["id"] = sessionId,
            ["workspace"] = workspace,
        });
        session = ParseData(await connection.ReadAsync());
        Assert.True(session["archived"]!.GetValue<bool>());

        await connection.SendAsync(23, "session.list", new JsonObject
        {
            ["workspace"] = workspace,
            ["includeArchived"] = true,
        });
        var sessions = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        Assert.Contains(sessions, item => item!["id"]!.GetValue<string>() == sessionId);

        await connection.SendAsync(24, "session.delete", new JsonObject
        {
            ["id"] = sessionId,
            ["workspace"] = workspace,
        });
        Assert.Equal(sessionId, (await connection.ReadAsync())["data"]!.GetValue<string>());

        await connection.SendAsync(24_1, "session.new", new JsonObject { ["workspace"] = workspace });
        var projectSessionId = (await connection.ReadAsync())["data"]!.GetValue<string>();

        await connection.SendAsync(25, "project.remove", new JsonObject { ["id"] = "desktop-project" });
        Assert.Equal("desktop-project", (await connection.ReadAsync())["data"]!.GetValue<string>());
        await connection.SendAsync(26, "session.get", new JsonObject
        {
            ["id"] = projectSessionId,
            ["workspace"] = workspace,
        });
        Assert.Equal("error", (await connection.ReadAsync())["event"]!.GetValue<string>());
    }

    [Fact]
    public async Task ArchivedSessions_DeleteGlobalAndMissingProjectWithoutRecreatingDirectory()
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));
        var project = CreateWorkspace("removed-archive-project");
        var scopes = new[] { new JsonObject { ["global"] = true }, new JsonObject { ["workspace"] = project } };
        var requestId = 0;
        foreach (var scope in scopes)
        {
            await connection.SendAsync(++requestId, "session.new", scope.DeepClone().AsObject());
            var id = (await connection.ReadAsync())["data"]!.GetValue<string>();
            var target = scope.DeepClone().AsObject();
            target["id"] = id;
            await connection.SendAsync(++requestId, "session.archive", target.DeepClone().AsObject());
            Assert.True(ParseData(await connection.ReadAsync())["archived"]!.GetValue<bool>());
            if (scope.ContainsKey("workspace")) Directory.Move(project, project + "-moved");

            var list = scope.DeepClone().AsObject();
            list["includeArchived"] = true;
            await connection.SendAsync(++requestId, "session.list", list.DeepClone().AsObject());
            Assert.Contains(JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray(),
                item => item!["id"]!.GetValue<string>() == id);
            target["requireArchived"] = true;
            await connection.SendAsync(++requestId, "session.delete", target);
            Assert.Equal(id, (await connection.ReadAsync())["data"]!.GetValue<string>());
            await connection.SendAsync(++requestId, "session.list", list);
            Assert.DoesNotContain(JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray(),
                item => item!["id"]!.GetValue<string>() == id);
        }
        Assert.False(Directory.Exists(project));
    }

    [Fact]
    public async Task ArchivedSessions_DeleteDoesNotRemoveRestoredTask()
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));
        var session = _runtime!.Sessions.Create(_runtime.Workspace);
        var id = session.Header.Id;
        _runtime.Sessions.UpdateMetadata(_runtime.Workspace, id, archived: true);
        _runtime.Sessions.UpdateMetadata(_runtime.Workspace, id, archived: false);
        await connection.SendAsync(1, "session.delete", new JsonObject { ["id"] = id, ["requireArchived"] = true });
        var rejected = await connection.ReadAsync();
        Assert.Equal("error", rejected["event"]!.GetValue<string>());
        Assert.Contains("已恢复", rejected["data"]!.GetValue<string>());
        Assert.False(_runtime.Sessions.GetHeader(_runtime.Workspace, id)!.Archived);
    }

    [Fact]
    public async Task ProjectUpsert_PersistsWorkspaceFoldersAndAttachesThemToTheWorkspace()
    {
        var primary = CreateWorkspace("folder-project");
        var extra = CreateWorkspace("folder-extra");
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)), primary);

        await connection.SendAsync(1, "project.upsert", new JsonObject
        {
            ["id"] = "folder-project",
            ["path"] = primary,
            ["name"] = "Folder project",
            ["workspaceFolders"] = new JsonArray(extra),
        });
        var saved = ParseData(await connection.ReadAsync());
        Assert.Equal("folder-project", saved["id"]!.GetValue<string>());
        Assert.Equal([extra], saved["workspaceFolders"]!.AsArray().Select(node => node!.GetValue<string>()));

        await connection.SendAsync(2, "project.list");
        var projects = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        var listed = Assert.Single(projects, item => item!["id"]!.GetValue<string>() == "folder-project");
        Assert.Equal([extra], listed!["workspaceFolders"]!.AsArray().Select(node => node!.GetValue<string>()));

        await connection.SendAsync(3, "project.upsert", new JsonObject
        {
            ["id"] = "folder-project",
            ["path"] = primary,
            ["name"] = "Renamed project",
        });
        var renamed = ParseData(await connection.ReadAsync());
        Assert.Equal([extra], renamed["workspaceFolders"]!.AsArray().Select(node => node!.GetValue<string>()));

        var attached = _runtime!.AttachProjectWorkspaceFolders(_runtime.Workspaces.Detect(primary), primary);
        Assert.Contains(Path.GetFullPath(extra), attached.WorkspaceFolders);
        var fromExtra = _runtime.AttachProjectWorkspaceFolders(_runtime.Workspaces.Detect(extra), extra);
        Assert.Contains(Path.GetFullPath(primary), fromExtra.WorkspaceFolders);
    }

    [Fact]
    public async Task ProjectUpsert_RejectsForbiddenAdditionalWorkspaceFolder()
    {
        var primary = CreateWorkspace("folder-project-forbidden");
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)), primary);

        await connection.SendAsync(1, "project.upsert", new JsonObject
        {
            ["id"] = "folder-project",
            ["path"] = primary,
            ["name"] = "Project",
            ["workspaceFolders"] = new JsonArray(SeekClawPaths.Home),
        });
        Assert.Equal("error", (await connection.ReadAsync())["event"]!.GetValue<string>());
    }

    [Fact]
    public async Task ProjectUpsert_RejectsUserProfileAndSeekClawStateDirectories()
    {
        var workspace = CreateWorkspace("forbidden-project");
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)), workspace);

        await connection.SendAsync(1, "project.upsert", new JsonObject
        {
            ["id"] = "home-project",
            ["path"] = Path.GetDirectoryName(SeekClawPaths.Home)!,
            ["name"] = "Home",
        });
        Assert.Equal("error", (await connection.ReadAsync())["event"]!.GetValue<string>());

        await connection.SendAsync(2, "project.upsert", new JsonObject
        {
            ["id"] = "state-project",
            ["path"] = SeekClawPaths.Home,
            ["name"] = "State",
        });
        Assert.Equal("error", (await connection.ReadAsync())["event"]!.GetValue<string>());

        // A normal project directory still registers fine.
        await connection.SendAsync(3, "project.upsert", new JsonObject
        {
            ["id"] = "ok-project",
            ["path"] = workspace,
            ["name"] = "OK",
        });
        Assert.Equal("result", (await connection.ReadAsync())["event"]!.GetValue<string>());
    }

    [Fact]
    public async Task ProjectContextUsage_UsesProjectRouteAndOnlyProjectedContributions()
    {
        var initialWorkspace = CreateWorkspace("initial");
        var projectRoot = CreateWorkspace("usage-project", """
            {
              "provider": "project-test", "model": "project-model", "disabledSkills": ["disabled-test-skill"],
              "mcp": { "servers": { "local-mcp": { "command": "unused-project-command" } } }
            }
            """);
        var connection = await StartServerAsync(null, initialWorkspace);
        var runtime = _runtime!;
        var cfg = runtime.ConfigStore.Config;
        cfg.Provider = "project-test";
        cfg.Model = "global-model";
        var projectModel = new ModelConfig { Id = "project-model", ContextWindow = 10_000, MaxOutput = 2_000 };
        var textModel = new ModelConfig
        {
            Id = "global-model", ContextWindow = 30_000, MaxOutput = 4_000,
            Capabilities = new ModelCapabilities { ToolCalling = false },
        };
        var provider = new ProviderConfig { Id = "project-test", Models = [projectModel, textModel] };
        cfg.Providers.Add(provider);
        cfg.Agent.NetworkEnabled = false;
        cfg.Mcp.Servers["remote-mcp"] = new()
        {
            Transport = "http", Url = "http://127.0.0.1:1/hidden-mcp-url",
            Headers = new() { ["Authorization"] = "hidden-mcp-credential" },
        };
        cfg.Mcp.Servers["disabled-mcp"] = new() { Enabled = false };
        var workspace = runtime.Workspaces.Detect(projectRoot);
        var ruleFile = Path.Combine(projectRoot, "AGENTS.md");
        File.WriteAllText(ruleFile, string.Concat(Enumerable.Repeat("private-rule-text ", 4_000)));
        var templateFolder = Directory.CreateDirectory(Path.Combine(workspace.PromptsDir, "builtin")).FullName;
        File.WriteAllText(Path.Combine(templateFolder, "agents_md.txt"), "Project policy {{model}}: {{agents_md}}");

        foreach (var name in new[] { "enabled-test-skill", "disabled-test-skill", "missing-test-skill" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(workspace.SkillsDir, name)).FullName;
            File.WriteAllText(Path.Combine(dir, "skill.yaml"), $"name: {name}\ndescription: hidden-skill-metadata\n");
            if (name != "missing-test-skill")
                File.WriteAllText(Path.Combine(dir, "prompt.txt"), "hidden-skill-body");
        }
        runtime.Projects.Upsert("context-usage-id", projectRoot, "Usage project");
        var parameters = new JsonObject { ["id"] = "context-usage-id" };
        await connection.SendAsync(1, "project.contextUsage", (JsonObject)parameters.DeepClone());
        var response = await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 1);
        Assert.Equal("result", response["event"]!.GetValue<string>());
        var data = ParseData(response);
        var budget = ContextRequestBudget.Estimate(new LlmRequest
        {
            Provider = provider, Model = projectModel, Messages = [], MaxTokens = projectModel.EffectiveMaxOutput,
        });
        Assert.Equal(budget.ContextWindow, data["contextWindow"]!.GetValue<int>());
        Assert.Equal(budget.SafeInputBudget, data["safeInputBudget"]!.GetValue<long>());
        var instructions = ContextPlanner.FitInjectedText(runtime.Workspaces.LoadAgentInstructions(workspace)!);
        var rules = Assert.Single(data["rules"]!.AsArray());
        Assert.Equal("AGENTS.md", rules!["label"]!.GetValue<string>());
        Assert.Equal(ContextRequestBudget.TextTokens("Project policy project-model: " + instructions),
            rules["tokens"]!.GetValue<long>());
        var skillLabels = data["skills"]!.AsArray().Select(item => item!["label"]!.GetValue<string>()).ToArray();
        Assert.Contains("enabled-test-skill", skillLabels);
        Assert.DoesNotContain("disabled-test-skill", skillLabels);
        Assert.DoesNotContain("missing-test-skill", skillLabels);
        Assert.Equal(new[] { "tool_search", "local-mcp" },
            data["mcp"]!.AsArray().Select(item => item!["label"]!.GetValue<string>()).ToArray());
        Assert.All(data["mcp"]!.AsArray(), item => Assert.True(item!["tokens"]!.GetValue<long>() > 0));
        Assert.DoesNotContain("hidden-", data.ToJsonString());
        Assert.DoesNotContain("private-rule-text", data.ToJsonString());
        Assert.False(runtime.Mcp.GetStatus(workspace).Single(server => server.Name == "local-mcp").Connected);

        parameters["model"] = "project-test/global-model";
        await connection.SendAsync(2, "project.contextUsage", (JsonObject)parameters.DeepClone());
        data = ParseData(await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 2));
        Assert.Equal(30_000, data["contextWindow"]!.GetValue<int>());
        Assert.Equal(24_500, data["safeInputBudget"]!.GetValue<long>());
        Assert.Empty(data["mcp"]!.AsArray());
        Assert.Contains(data["skills"]!.AsArray(), item => item!["label"]!.GetValue<string>() == "enabled-test-skill");

        await connection.SendAsync(3, "protocol.info");
        data = ParseData(await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 3));
        Assert.Contains(data["methods"]!.AsArray(), item => item!.GetValue<string>() == "project.contextUsage");
    }

    [Fact]
    public async Task ProjectContextUsage_DistinguishesUnavailableMcpFromNoContributionAndRejectsUnknownInputs()
    {
        var projectRoot = CreateWorkspace("unavailable-context");
        var connection = await StartServerAsync(null, projectRoot);
        var runtime = _runtime!;
        var cfg = runtime.ConfigStore.Config;
        cfg.Provider = "context-status";
        cfg.Model = "model";
        cfg.Providers.Add(new ProviderConfig { Id = "context-status", Models = [new ModelConfig { Id = "model" }] });
        cfg.Mcp.Servers["configured"] = new() { Command = "unused-project-command" };
        runtime.Projects.Upsert("context-status-id", projectRoot, "Context status");
        var workspace = runtime.Workspaces.Detect(projectRoot);
        Directory.CreateDirectory(workspace.SeekClawDir);
        File.WriteAllText(workspace.ConfigFile, "{invalid");
        var parameters = new JsonObject { ["id"] = "context-status-id" };
        await connection.SendAsync(1, "project.contextUsage", (JsonObject)parameters.DeepClone());
        var data = ParseData(await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 1));
        Assert.True(data.ContainsKey("mcp"));
        Assert.Null(data["mcp"]);
        Assert.Empty(data["rules"]!.AsArray());
        Assert.IsType<JsonArray>(data["skills"]);

        File.WriteAllText(workspace.ConfigFile, """{"disabledTools":["tool_search"]}""");
        await connection.SendAsync(2, "project.contextUsage", (JsonObject)parameters.DeepClone());
        data = ParseData(await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 2));
        Assert.Empty(data["mcp"]!.AsArray());

        parameters["model"] = "context-status/missing";
        await connection.SendAsync(3, "project.contextUsage", (JsonObject)parameters.DeepClone());
        Assert.Equal("error", (await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 3))["event"]!.GetValue<string>());
        parameters.Remove("model");
        parameters["id"] = "missing-project";
        await connection.SendAsync(4, "project.contextUsage", (JsonObject)parameters.DeepClone());
        Assert.Equal("error", (await connection.ReadUntilAsync(item => item["id"]!.GetValue<int>() == 4))["event"]!.GetValue<string>());
    }

    [Fact]
    public async Task RemoveProject_WithKeepSessions_PreservesSessionsInDatabase()
    {
        var workspace = CreateWorkspace("keep-sessions");
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)), workspace);

        await connection.SendAsync(1, "project.upsert", new JsonObject
        {
            ["id"] = "keep-project",
            ["path"] = workspace,
            ["name"] = "Keep",
        });
        Assert.Equal("result", (await connection.ReadAsync())["event"]!.GetValue<string>());

        await connection.SendAsync(2, "session.new", new JsonObject { ["workspace"] = workspace });
        var sessionId = (await connection.ReadAsync())["data"]!.GetValue<string>();

        await connection.SendAsync(3, "project.remove", new JsonObject
        {
            ["id"] = "keep-project",
            ["keepSessions"] = true,
        });
        Assert.Equal("keep-project", (await connection.ReadAsync())["data"]!.GetValue<string>());

        await connection.SendAsync(4, "session.get", new JsonObject
        {
            ["id"] = sessionId,
            ["workspace"] = workspace,
        });
        var response = await connection.ReadAsync();
        Assert.Equal("result", response["event"]!.GetValue<string>());
        Assert.Equal(sessionId, ParseData(response)["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task RemoveProject_AfterMovingDirectory_CanListAndDeleteSavedSessions()
    {
        var workspace = CreateWorkspace("moved-project");
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)), workspace);
        JsonObject Scope() => new() { ["workspace"] = workspace, ["includeArchived"] = true };
        var relocated = Path.Combine(_tempDir, "relocated-project");
        File.WriteAllText(Path.Combine(workspace, "notes.txt"), "keep this file");

        await connection.SendAsync(1, "project.upsert", new JsonObject { ["id"] = "moved", ["path"] = workspace });
        Assert.Equal("result", (await connection.ReadAsync())["event"]!.GetValue<string>());
        await connection.SendAsync(2, "session.new", Scope());
        var sessionId = (await connection.ReadAsync())["data"]!.GetValue<string>();
        Directory.Move(workspace, relocated);

        await connection.SendAsync(3, "session.list", Scope());
        var listed = await connection.ReadAsync();
        Assert.Equal("result", listed["event"]!.GetValue<string>());
        var saved = Assert.Single(JsonNode.Parse(listed["data"]!.GetValue<string>())!.AsArray());
        Assert.Equal(sessionId, saved!["id"]!.GetValue<string>());

        await connection.SendAsync(4, "project.remove", new JsonObject { ["id"] = "moved" });
        var removed = await connection.ReadAsync();
        Assert.Equal("result", removed["event"]!.GetValue<string>());
        Assert.Equal("moved", removed["data"]!.GetValue<string>());
        Assert.Null(_runtime!.Projects.Get("moved"));

        await connection.SendAsync(5, "session.list", Scope());
        var remaining = await connection.ReadAsync();
        Assert.Equal("result", remaining["event"]!.GetValue<string>());
        Assert.Empty(JsonNode.Parse(remaining["data"]!.GetValue<string>())!.AsArray());
        Assert.Equal("keep this file", File.ReadAllText(Path.Combine(relocated, "notes.txt")));
    }

    [Fact]
    public async Task RemoveProject_WithoutKeepSessions_DeletesWorkspaceMemories()
    {
        var workspace = CreateWorkspace("mem-project-test");
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)), workspace);

        await connection.SendAsync(1, "project.upsert", new JsonObject
        {
            ["id"] = "mem-project",
            ["path"] = workspace,
            ["name"] = "MemProject",
        });
        Assert.Equal("result", (await connection.ReadAsync())["event"]!.GetValue<string>());

        // Save a memory for this workspace via the runtime's memory store
        var wsInfo = new WorkspaceInfo { Root = workspace, ProjectKinds = [] };
        _runtime!.Memories.Save("测试记忆：该项目的特别规范", wsInfo);

        // Verify memory exists
        await connection.SendAsync(2, "memory.list", new JsonObject());
        var memListResp = await connection.ReadAsync();
        Assert.Equal("result", memListResp["event"]!.GetValue<string>());
        var memories = JsonNode.Parse(memListResp["data"]!.GetValue<string>())!.AsArray();
        Assert.Contains(memories, m => m!["content"]!.GetValue<string>() == "测试记忆：该项目的特别规范");

        // Remove the project (default keepSessions: false)
        await connection.SendAsync(3, "project.remove", new JsonObject
        {
            ["id"] = "mem-project",
        });
        Assert.Equal("mem-project", (await connection.ReadAsync())["data"]!.GetValue<string>());

        // Verify memory is automatically deleted
        await connection.SendAsync(4, "memory.list", new JsonObject());
        var memListAfterResp = await connection.ReadAsync();
        var memoriesAfter = JsonNode.Parse(memListAfterResp["data"]!.GetValue<string>())!.AsArray();
        Assert.DoesNotContain(memoriesAfter, m => m!["content"]!.GetValue<string>() == "测试记忆：该项目的特别规范");
    }

    [Fact]
    public async Task GlobalSessions_RunWithoutAProjectAndRemainSeparateFromWorkspaceSessions()
    {
        var observedGlobalContext = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspace = CreateWorkspace("project-sessions");
        var connection = await StartServerAsync((session, context, _, _) =>
        {
            observedGlobalContext.SetResult();
            Assert.True(context.IsGlobal);
            Assert.Null(session.Header.Workspace);
            return Task.FromResult(new AgentTurnResult("ok", false, null));
        }, workspace);

        await connection.SendAsync(30, "session.new", new JsonObject { ["global"] = true });
        var globalId = (await connection.ReadAsync())["data"]!.GetValue<string>();

        await connection.SendAsync(31, "session.get", new JsonObject
        {
            ["id"] = globalId,
            ["global"] = true,
        });
        var globalSession = ParseData(await connection.ReadAsync());
        Assert.Null(globalSession["workspace"]);

        await connection.SendAsync(32, "session.list", new JsonObject { ["global"] = true });
        var globalSessions = JsonNode.Parse((await connection.ReadAsync())["data"]!.GetValue<string>())!.AsArray();
        Assert.Contains(globalSessions, item => item!["id"]!.GetValue<string>() == globalId);

        await connection.SendAsync(33, "session.list", new JsonObject { ["workspace"] = workspace });
        var projectResponse = await connection.ReadAsync();
        Assert.True(projectResponse["event"]!.GetValue<string>() == "result", projectResponse["data"]!.GetValue<string>());
        var projectSessions = JsonNode.Parse(projectResponse["data"]!.GetValue<string>())!.AsArray();
        Assert.DoesNotContain(projectSessions, item => item!["id"]!.GetValue<string>() == globalId);

        await connection.SendAsync(34, "chat", new JsonObject
        {
            ["message"] = "hello without a directory",
            ["global"] = true,
        });
        Assert.Equal("done", (await connection.ReadAsync())["event"]!.GetValue<string>());
        await observedGlobalContext.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private async Task<TestConnection> StartServerAsync(
        Func<AgentSession, WorkspaceInfo, string, CancellationToken, Task<AgentTurnResult>>? runTurn,
        string? workspace = null,
        IProviderManager? providers = null,
        string? worktreeRoot = null)
    {
        workspace ??= CreateWorkspace("workspace");
        var configStore = new ConfigStore(
            Path.Combine(_tempDir, "config.json"),
            Path.Combine(_tempDir, "state.json"));
        var databaseFile = Path.Combine(_tempDir, "seekclaw.db");
        var health = new OfflineHealthChecker(new HealthChecker(new LlmHttpFactory(), configStore));
        var workspaces = TestWorkspaceManager();
        _runtime = providers is null && worktreeRoot is null
            ? SeekClawRuntime.Create(workspace, configStore, databaseFile, health, workspaces)
            : SeekClawRuntime.CreateIsolated(workspaces.Detect(workspace), configureServices: services =>
            {
                services.AddSingleton<IWorkspaceManager>(workspaces);
                services.AddSingleton<IConfigStore>(configStore);
                services.AddSingleton(new SeekClawDatabase(databaseFile));
                services.AddSingleton<IHealthChecker>(health);
                if (providers is not null) services.AddSingleton(providers);
                if (worktreeRoot is not null)
                    services.AddSingleton(sp => new WorktreeManager(
                        sp.GetRequiredService<Runtime.Execution.ExecutionRecordStore>(), workspaces, worktreeRoot));
            });
        var globalWorkspace = new WorkspaceManager().CreateGlobal(Path.Combine(_tempDir, "global-state"));
        _server = new DaemonServer(_runtime, runTurn, globalWorkspace, isolateTurns: providers is null);
        _asyncDisposables.Add(_server);
        return await ConnectServerAsync(_server);
    }

    private async Task<TestConnection> ConnectServerAsync(DaemonServer server)
    {
        var pipeName = $"seekclaw-test-{Guid.NewGuid():N}";
        var serverPipe = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var clientPipe = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        var serverTask = Task.Run(async () =>
        {
            await serverPipe.WaitForConnectionAsync(_serverCts.Token);
            await server.HandleConnectionAsync(serverPipe, _serverCts.Token);
        });
        await clientPipe.ConnectAsync(_serverCts.Token);

        var connection = new TestConnection(clientPipe, serverPipe, serverTask);
        _asyncDisposables.Add(connection);
        return connection;
    }

    [Fact]
    public async Task Config_Status_And_Rebuild()
    {
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));

        await connection.SendAsync(1, "config.status");
        var statusResp = await connection.ReadUntilAsync(
            r => r["id"]!.GetValue<long>() == 1 && r["event"]!.GetValue<string>() == "result");
        var statusData = JsonNode.Parse(statusResp["data"]!.GetValue<string>())!;
        Assert.False(statusData["hasAnomaly"]!.GetValue<bool>());

        await connection.SendAsync(2, "config.rebuild");
        var rebuildResp = await connection.ReadUntilAsync(
            r => r["id"]!.GetValue<long>() == 2 && r["event"]!.GetValue<string>() == "result");
        var rebuildData = JsonNode.Parse(rebuildResp["data"]!.GetValue<string>())!;
        Assert.True(rebuildData["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Provider_Upsert_WithModelDetails_PersistsCorrectly()
    {
        var connection = await StartServerAsync(
            (_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));

        await connection.SendAsync(1, "provider.upsert", new JsonObject
        {
            ["id"] = "test-provider",
            ["name"] = "Test Provider",
            ["kind"] = "openai",
            ["baseUrl"] = "https://api.test.com/v1",
            ["modelDetails"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "test-model-1",
                    ["alias"] = "Test Vision",
                    ["contextWindow"] = 64000,
                    ["maxOutput"] = 4096,
                    ["vision"] = true
                }
            }
        });

        var upsertResp = await connection.ReadUntilAsync(
            r => r["id"]!.GetValue<long>() == 1 && r["event"]!.GetValue<string>() == "result");
        var upsertData = JsonNode.Parse(upsertResp["data"]!.GetValue<string>())!;
        Assert.Equal("test-provider", upsertData["id"]!.GetValue<string>());
        var details = upsertData["modelDetails"]!.AsArray();
        Assert.Single(details);
        Assert.Equal("test-model-1", details[0]!["id"]!.GetValue<string>());
        Assert.Equal("Test Vision", details[0]!["alias"]!.GetValue<string>());
        Assert.Equal(64000, details[0]!["contextWindow"]!.GetValue<int>());
        Assert.True(details[0]!["vision"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Chat_Forwards_StatusDetail_And_ThinkingCompleted()
    {
        var connection = await StartServerAsync((_, _, _, _) =>
        {
            _runtime!.Events.Publish(new StatusEvent("Preparing tool call", "edit_file"));
            _runtime.Events.Publish(new ThinkingCompletedEvent());
            return Task.FromResult(new AgentTurnResult("done", false, null));
        });

        await connection.SendAsync(1, "chat", new JsonObject { ["message"] = "hi" });
        var status = await connection.ReadUntilAsync(
            item => item["event"]!.GetValue<string>() == "status" && item["data"]!.GetValue<string>() == "Preparing tool call");
        Assert.Equal("edit_file", status["details"]!["detail"]!.GetValue<string>());

        var thinkingDone = await connection.ReadUntilAsync(item => item["event"]!.GetValue<string>() == "thinking_done");
        Assert.Equal("thinking_done", thinkingDone["event"]!.GetValue<string>());
    }

    private string CreateWorkspace(string name, string? workspaceConfig = null)
    {
        var root = Path.Combine(_tempDir, name);
        Directory.CreateDirectory(root);
        if (workspaceConfig is not null)
        {
            var workspace = TestWorkspaceManager().Detect(root);
            Directory.CreateDirectory(workspace.SeekClawDir);
            File.WriteAllText(workspace.ConfigFile, workspaceConfig);
        }
        return root;
    }

    private WorkspaceManager TestWorkspaceManager() => new(Path.Combine(_tempDir, "profile", ".seekclaw"));

    private static JsonObject ParseData(JsonObject response) =>
        JsonNode.Parse(response["data"]!.GetValue<string>())!.AsObject();

    public async ValueTask DisposeAsync()
    {
        _serverCts.Cancel();
        foreach (var disposable in _asyncDisposables)
        {
            try { await disposable.DisposeAsync(); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
        }
        if (_runtime is not null) await _runtime.DisposeAsync();
        _serverCts.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>
    /// Keeps daemon tests hermetic: local <see cref="IHealthChecker.RunChecks"/> still run,
    /// but provider probes never touch the network. A filtered/absent localhost port could
    /// otherwise stall <c>doctor.run</c> past the test read timeout and flake the build.
    /// </summary>
    private sealed class OfflineHealthChecker(IHealthChecker inner) : IHealthChecker
    {
        public Task<HealthReport> CheckAsync(ProviderConfig provider, CancellationToken ct = default)
            => Task.FromResult(new HealthReport(provider.Id, false, 0, "offline (test stub)"));

        public IReadOnlyList<HealthCheckResult> RunChecks(WorkspaceInfo workspace)
            => inner.RunChecks(workspace);
    }

    private sealed class SteerGateProviders : IProviderManager
    {
        private static readonly ModelInfo Model = new(new ProviderConfig { Id = "steer-test" },
            new ModelConfig { Id = "steer-model", ContextWindow = 128_000, MaxOutput = 1024 });
        public List<LlmRequest> Requests { get; } = [];
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ModelInfo ResolveActive(WorkspaceConfig? workspace = null) => Model;
        public IReadOnlyList<ModelInfo> BuildCandidates(WorkspaceConfig? workspace = null) => [Model];
        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(Func<ModelInfo, LlmRequest> requestFactory,
            WorkspaceConfig? workspace, [EnumeratorCancellation] CancellationToken ct,
            Func<ModelInfo, bool>? candidateFilter = null, ModelInfo? pinnedModel = null)
        {
            var request = requestFactory(Model);
            var index = Requests.Count;
            Requests.Add(request);
            if (index == 0)
            {
                FirstStarted.TrySetResult();
                await ReleaseFirst.Task.WaitAsync(ct);
                yield return new LlmCompleted(new LlmCompletion { Text = "先处理你的请求", FinishReason = "stop" });
            }
            else
            {
                SecondStarted.TrySetResult();
                yield return new LlmCompleted(new LlmCompletion { Text = "巡检结果：构建已通过", FinishReason = "stop" });
            }
            await Task.CompletedTask;
        }
        public Task<(bool Success, string Detail, double LatencyMs)> TestModelAsync(ModelInfo model, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> FetchModelsAsync(ProviderConfig provider, string? url = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubTitleProviders(LlmCompletion reply, bool titleFails = false, LlmCompletion? followUp = null) : IProviderManager
    {
        private ModelInfo Model { get; } = new(
            new ProviderConfig { Id = "test-provider" }, new ModelConfig { Id = "test-title" });
        public TaskCompletionSource<LlmRequest> TurnRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<LlmRequest> TitleRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StartOutput { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseTurn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseTitle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ModelInfo ResolveActive(WorkspaceConfig? workspace = null) => Model;
        public IReadOnlyList<ModelInfo> BuildCandidates(WorkspaceConfig? workspace = null) => [Model];

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            Func<ModelInfo, LlmRequest> requestFactory, WorkspaceConfig? workspace,
            [EnumeratorCancellation] CancellationToken ct, Func<ModelInfo, bool>? candidateFilter = null,
            ModelInfo? pinnedModel = null)
        {
            var request = requestFactory(Model);
            if (request.System?.Contains("chat title", StringComparison.Ordinal) == true)
            {
                TitleRequest.TrySetResult(request);
                await ReleaseTitle.Task.WaitAsync(ct);
                if (titleFails) throw new HttpRequestException("Simulated title provider failure");
                yield return new LlmCompleted(new LlmCompletion { Text = GeneratedTitle });
            }
            else
            {
                var first = TurnRequest.TrySetResult(request);
                if (await Task.WhenAny(StartOutput.Task, ReleaseTurn.Task).WaitAsync(ct) == StartOutput.Task)
                    yield return new LlmTextDelta(reply.Text);
                await ReleaseTurn.Task.WaitAsync(ct);
                yield return new LlmCompleted(first ? reply : followUp ?? reply);
            }
        }

        public Task<(bool Success, string Detail, double LatencyMs)> TestModelAsync(ModelInfo model, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> FetchModelsAsync(ProviderConfig provider, string? url = null, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    [Fact]
    public void DaemonAdminApi_GetDownloadedFileName_ResolvesUrlSlugsAndSanitizes()
    {
        // 1. Download endpoint URL with /download
        using var resp1 = new HttpResponseMessage();
        resp1.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
        var fn1 = DaemonAdminApi.GetDownloadedFileName(resp1, "https://example.com/skills/dotnet-dev/download");
        Assert.Equal("dotnet-dev.zip", fn1);

        // 2. Download endpoint URL with query string
        using var resp2 = new HttpResponseMessage();
        resp2.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
        var fn2 = DaemonAdminApi.GetDownloadedFileName(resp2, "https://example.com/skills/dotnet-dev/download?version=1.2.0");
        Assert.Equal("dotnet-dev.zip", fn2);

        // 3. Fallback when given a bare filename/slug
        using var resp3 = new HttpResponseMessage();
        resp3.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
        var fn3 = DaemonAdminApi.GetDownloadedFileName(resp3, "git-flow");
        Assert.Equal("git-flow.zip", fn3);

        // 4. Content-Disposition takes precedence if clean
        using var resp4 = new HttpResponseMessage();
        resp4.Content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
        {
            FileName = "\"custom-skill-v2.zip\""
        };
        var fn4 = DaemonAdminApi.GetDownloadedFileName(resp4, "https://example.com/skills/custom/download");
        Assert.Equal("custom-skill-v2.zip", fn4);

        // 5. Content-Disposition with invalid Windows path characters is sanitized
        using var resp5 = new HttpResponseMessage();
        resp5.Content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
        {
            FileName = "bad:name?test*.zip"
        };
        var fn5 = DaemonAdminApi.GetDownloadedFileName(resp5, "test");
        Assert.DoesNotContain(":", fn5);
        Assert.DoesNotContain("?", fn5);
        Assert.DoesNotContain("*", fn5);
        Assert.EndsWith(".zip", fn5);
    }

    private sealed class TestConnection(
        NamedPipeClientStream client,
        NamedPipeServerStream server,
        Task serverTask) : IAsyncDisposable
    {
        private readonly StreamReader _reader = new(client, Encoding.UTF8, leaveOpen: true);
        private readonly StreamWriter _writer = new(client, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true,
        };

        public Task SendAsync(long id, string method, JsonObject? parameters = null)
        {
            var request = new JsonObject
            {
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters ?? new JsonObject(),
            };
            return _writer.WriteLineAsync(request.ToJsonString());
        }

        public async Task<JsonObject> ReadAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var line = await _reader.ReadLineAsync(timeout.Token);
            Assert.False(string.IsNullOrWhiteSpace(line));
            return JsonNode.Parse(line)!.AsObject();
        }

        public async Task<JsonObject> ReadUntilAsync(Func<JsonObject, bool> predicate)
        {
            while (true)
            {
                var response = await ReadAsync();
                if (predicate(response)) return response;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _writer.DisposeAsync();
            client.Dispose();
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException) { }
            server.Dispose();
            _reader.Dispose();
        }
    }
}
