using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Memory;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class CrossSessionMemoryTests
{
    private static string TempDir() => Path.Combine(
        Path.GetTempPath(), "seekclaw-memory-tests", Guid.NewGuid().ToString("N"));

    // ---------------------------------------------------------------- store

    [Fact]
    public void Store_SavesListsDeduplicates_AndDeletes()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var store = new CrossSessionMemoryStore(new SeekClawDatabase(Path.Combine(dir, "state.db")));
            var global = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));

            store.Save("用户偏好中文回复", global, "session-1");
            store.Save(" 用户偏好中文回复 ", global, "session-2");

            var list = store.ListRecent();
            Assert.Single(list);
            Assert.Equal("用户偏好中文回复", list[0].Content);
            Assert.Equal("session-2", list[0].SourceSessionId);
            Assert.Null(list[0].SourceWorkspace);
            Assert.Empty(store.ListRecent(excludeSessionId: "session-2"));
            Assert.Equal(list[0].Id, Assert.Single(store.ListRecent(excludeSessionId: "session-1")).Id);

            Assert.True(store.Delete(list[0].Id));
            Assert.Empty(store.ListRecent());

            store.Save("使用 pnpm 管理依赖", global);
            store.Save("提交前运行 dotnet test", global);
            Assert.Equal(2, store.ListRecent(excludeSessionId: "session-2").Count);
            Assert.Equal(2, store.Clear());
            Assert.Empty(store.ListRecent());

            Assert.Throws<ArgumentException>(() => store.Save(new string('x', 501), global));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Store_DeleteByWorkspace_RemovesOnlyWorkspaceMemories()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var store = new CrossSessionMemoryStore(new SeekClawDatabase(Path.Combine(dir, "state.db")));
            var global = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));
            var projectDirA = Path.Combine(dir, "projects", "app-a");
            var projectDirB = Path.Combine(dir, "projects", "app-b");
            Directory.CreateDirectory(projectDirA);
            Directory.CreateDirectory(projectDirB);
            var workspaceA = new WorkspaceInfo { Root = projectDirA, ProjectKinds = [] };
            var workspaceB = new WorkspaceInfo { Root = projectDirB, ProjectKinds = [] };

            store.Save("全局偏好：中文", global);
            store.Save("项目 A 偏好：使用 TypeScript", workspaceA);
            store.Save("项目 A 规则：遵循 ESLint", workspaceA);
            store.Save("项目 B 偏好：使用 Python", workspaceB);

            Assert.Equal(4, store.ListRecent().Count);

            // Deleting project A memories removes only workspaceA entries
            var deleted = store.DeleteByWorkspace(projectDirA);
            Assert.Equal(2, deleted);

            var remaining = store.ListRecent();
            Assert.Equal(2, remaining.Count);
            Assert.Contains(remaining, m => m.Content == "全局偏好：中文");
            Assert.Contains(remaining, m => m.Content == "项目 B 偏好：使用 Python");
            Assert.DoesNotContain(remaining, m => m.Content.Contains("项目 A"));

            // Idempotent when called again
            Assert.Equal(0, store.DeleteByWorkspace(projectDirA));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    // ---------------------------------------------------------------- parser

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParseCrossSessionMemories_AcceptsJsonWithVerbatimEvidence(bool fenced)
    {
        const string userInput = "请始终用中文回复。依赖统一用\n  pnpm 管理。我们决定使用 SQLite。";
        const string json = """
            [
              {"kind":"preference","content":"用户偏好中文回复","evidence":"始终用中文回复"},
              {"kind":"convention","content":"依赖管理使用 pnpm","evidence":"依赖统一用 pnpm 管理"},
              {"kind":"decision","content":"采用 SQLite","evidence":"我们决定使用 SQLite"}
            ]
            """;

        var memories = Agent.ParseCrossSessionMemories(fenced ? $"```json\n{json}\n```" : json, userInput);

        Assert.Equal(["用户偏好中文回复", "依赖管理使用 pnpm", "采用 SQLite"], memories);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("NONE")]
    [InlineData("[]")]
    [InlineData("- 项目使用 .NET 10")]
    [InlineData("[\"项目使用 .NET 10\"]")]
    [InlineData("{\"memories\":[{\"kind\":\"fact\",\"content\":\"项目使用 .NET 10\",\"evidence\":\"项目使用 .NET 10\"}]}")]
    [InlineData("```json\n[{\"kind\":\"fact\",\"content\":\"项目使用 .NET 10\",\"evidence\":\"项目使用 .NET 10\"}]")]
    [InlineData("```json\n[{\"kind\":\"fact\",\"content\":\"项目使用 .NET 10\",\"evidence\":\"项目使用 .NET 10\"}]\n```\n额外说明")]
    public void ParseCrossSessionMemories_RejectsUnsupportedOutput(string? output)
    {
        Assert.Empty(Agent.ParseCrossSessionMemories(output, "项目使用 .NET 10"));
    }

    [Theory]
    [InlineData("[{\"kind\":\"log\",\"content\":\"项目使用 .NET 10\",\"evidence\":\"项目使用 .NET 10\"}]")]
    [InlineData("[{\"kind\":1,\"content\":\"项目使用 .NET 10\",\"evidence\":\"项目使用 .NET 10\"}]")]
    [InlineData("[{\"kind\":\"fact\",\"content\":123,\"evidence\":\"项目使用 .NET 10\"}]")]
    [InlineData("[{\"kind\":\"fact\",\"content\":\"项目使用 .NET 10\",\"evidence\":true}]")]
    [InlineData("[{\"kind\":\"fact\",\"content\":\"项目使用 .NET 10\"}]")]
    [InlineData("[{\"kind\":\"fact\",\"content\":\"项目使用 .NET 10\",\"evidence\":\"项目使用 .NET 10 管理依赖\"}]")]
    [InlineData("[{\"kind\":\"fact\",\"content\":\"采用 SQLite\",\"evidence\":\"助手建议采用 SQLite\"}]")]
    public void ParseCrossSessionMemories_RejectsInvalidFieldsOrNonVerbatimEvidence(string output)
    {
        Assert.Empty(Agent.ParseCrossSessionMemories(output, "项目使用 .NET 10，并用 pnpm 管理依赖。"));
    }

    [Fact]
    public void ParseCrossSessionMemories_DeduplicatesAndKeepsAtMostThreeEntries()
    {
        const string userInput = "项目使用 .NET 10 和 SQLite；依赖用 pnpm；文档用中文。";
        const string output = """
            [
              {"kind":"fact","content":"项目使用 .NET 10","evidence":"项目使用 .NET 10"},
              {"kind":"fact","content":"  项目使用  .net 10  ","evidence":"项目使用 .NET 10"},
              {"kind":"fact","content":"项目使用 SQLite","evidence":"和 SQLite"},
              {"kind":"convention","content":"依赖管理使用 pnpm","evidence":"依赖用 pnpm"},
              {"kind":"convention","content":"文档使用中文","evidence":"文档用中文"}
            ]
            """;

        Assert.Equal(["项目使用 .NET 10", "项目使用 SQLite", "依赖管理使用 pnpm"],
            Agent.ParseCrossSessionMemories(output, userInput));
    }

    [Fact]
    public void ParseCrossSessionMemories_DiscardsOversizedContentInsteadOfTruncatingIt()
    {
        const string userInput = "项目使用 .NET 10";
        var maxLengthContent = new string('x', 240);
        var oversizedContent = new string('y', 241);
        var output = $$"""
            [
              {"kind":"fact","content":"{{oversizedContent}}","evidence":"项目使用 .NET 10"},
              {"kind":"fact","content":"{{maxLengthContent}}","evidence":"项目使用 .NET 10"}
            ]
            """;

        Assert.Equal([maxLengthContent], Agent.ParseCrossSessionMemories(output, userInput));
    }

    [Fact]
    public void ParseCrossSessionMemories_RejectsSensitiveCredentials()
    {
        const string userInput = "项目的 api_key=abc1234567890";
        const string output = """
            [{"kind":"fact","content":"api_key=abc1234567890","evidence":"api_key=abc1234567890"}]
            """;

        Assert.Empty(Agent.ParseCrossSessionMemories(output, userInput));
    }

    // ---------------------------------------------------------------- agent turn

    [Fact]
    public async Task AgentTurn_SavesMemory_AndRecallsItInANewSession()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var store = BuildConfig(dir, enable: true);
            const string userInput = "记住我偏好中文回复。本项目统一用 pnpm 管理依赖。";
            const string assistantReply = "任务已完成";
            var capture = new MemoryClientFactory(
                assistantReply,
                """
                [
                  {"kind":"preference","content":"用户偏好中文回复","evidence":"我偏好中文回复"},
                  {"kind":"convention","content":"依赖管理使用 pnpm","evidence":"本项目统一用 pnpm 管理依赖"}
                ]
                """);
            var globalWorkspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));

            await using (var runtime = CreateRuntimeAsync(globalWorkspace, store, dir, capture))
            {
                var session = runtime.Sessions.Create(globalWorkspace);
                var result = await runtime.Agent.RunTurnAsync(
                    session, globalWorkspace, userInput, CancellationToken.None);
                // Memory distillation is post-turn maintenance; it must be awaited explicitly.
                Assert.NotNull(result.Maintenance);
                await result.Maintenance!;

                Assert.Null(result.Error);
                Assert.Equal(assistantReply, result.Text);
                Assert.Equal(2, capture.Requests.Count);
                var extraction = capture.Requests[1];
                Assert.Contains("cross-conversation memory", extraction.System!);
                Assert.DoesNotContain(assistantReply, extraction.System!);
                Assert.Contains(extraction.Messages, message => message.Text?.Contains(userInput) == true);
                Assert.All(extraction.Messages, message => Assert.DoesNotContain(assistantReply, message.Text));

                var memories = runtime.Memories.ListRecent();
                Assert.Equal(2, memories.Count);
                Assert.Contains(memories, entry => entry.Content == "用户偏好中文回复");
                Assert.Contains(memories, entry => entry.Content == "依赖管理使用 pnpm");
            }

            var recallCapture = new MemoryClientFactory("新的任务已完成");
            await using (var runtime = CreateRuntimeAsync(globalWorkspace, store, dir, recallCapture))
            {
                var session = runtime.Sessions.Create(globalWorkspace);
                var result = await runtime.Agent.RunTurnAsync(
                    session, globalWorkspace, "帮我看一下这个项目", CancellationToken.None);

                Assert.Null(result.Error);
                // The distilled fact reaches the next session through the system prompt,
                // while the previous conversation's raw messages are never replayed.
                Assert.Contains("用户偏好中文回复", recallCapture.Requests[0].System!);
                Assert.DoesNotContain("记住我偏好中文回复", recallCapture.Requests[0].System!);
                Assert.DoesNotContain("任务已完成", recallCapture.Requests[0].System!);
                Assert.All(recallCapture.Requests[0].Messages,
                    message => Assert.DoesNotContain("记住我偏好中文回复", message.Text));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AgentTurn_OneOffAnswer_DoesNotSaveMemory()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var store = BuildConfig(dir, enable: true);
            const string assistantReply = "这次可以运行 dotnet --info 查看 SDK 版本。";
            var capture = new MemoryClientFactory(
                assistantReply,
                """
                [{"kind":"fact","content":"用 dotnet --info 查看 SDK 版本","evidence":"运行 dotnet --info 查看 SDK 版本"}]
                """);
            var globalWorkspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));

            await using var runtime = CreateRuntimeAsync(globalWorkspace, store, dir, capture);
            var session = runtime.Sessions.Create(globalWorkspace);
            var result = await runtime.Agent.RunTurnAsync(
                session, globalWorkspace, "这次怎么查看 SDK 版本？", CancellationToken.None);
            Assert.NotNull(result.Maintenance);
            await result.Maintenance!;

            Assert.Null(result.Error);
            Assert.Equal(assistantReply, result.Text);
            Assert.Equal(2, capture.Requests.Count);
            Assert.Empty(runtime.Memories.ListRecent());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AgentTurn_MemoryDisabled_DoesNotExtractAnything()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var store = BuildConfig(dir, enable: false);
            var capture = new MemoryClientFactory("任务已完成");
            var globalWorkspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));

            await using var runtime = CreateRuntimeAsync(globalWorkspace, store, dir, capture);
            var session = runtime.Sessions.Create(globalWorkspace);
            var result = await runtime.Agent.RunTurnAsync(
                session, globalWorkspace, "记住我偏好中文回复", CancellationToken.None);

            Assert.Null(result.Error);
            Assert.Single(capture.Requests);
            Assert.Empty(runtime.Memories.ListRecent());
            Assert.DoesNotContain("cross-conversation memory", capture.Requests[0].System!);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AgentTurn_MemoryExtractionFailure_DoesNotFailTheTurn()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var store = BuildConfig(dir, enable: true);
            var capture = new FailingMemoryClientFactory();
            var globalWorkspace = new WorkspaceManager().CreateGlobal(Path.Combine(dir, "global"));

            await using var runtime = CreateRuntimeAsync(globalWorkspace, store, dir, capture);
            var session = runtime.Sessions.Create(globalWorkspace);
            var result = await runtime.Agent.RunTurnAsync(
                session, globalWorkspace, "记住我偏好中文回复", CancellationToken.None);
            if (result.Maintenance is { } maintenance) await maintenance;

            Assert.Null(result.Error);
            Assert.Equal("任务已完成", result.Text);
            Assert.Equal(2, capture.Requests.Count);
            Assert.Empty(runtime.Memories.ListRecent());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static ConfigStore BuildConfig(string dir, bool enable)
    {
        var store = new ConfigStore(Path.Combine(dir, "config.json"), Path.Combine(dir, "state.json"));
        store.Config.Providers.Clear();
        store.Config.Providers.Add(new ProviderConfig
        {
            Id = "openai",
            Kind = "openai",
            BaseUrl = "https://test.local/v1",
            Models =
            [
                new ModelConfig
                {
                    Id = "small",
                    ContextWindow = 64_000,
                    MaxOutput = 1_024,
                    Capabilities = new ModelCapabilities { ToolCalling = true },
                },
            ],
        });
        store.Config.Provider = "openai";
        store.Config.Model = "small";
        store.Config.Routing.Fallback = ["openai/small"];
        store.Config.Routing.Retry.MaxAttempts = 1;
        store.Config.Agent.EnableCrossSessionMemory = enable;
        return store;
    }

    private static SeekClawRuntime CreateRuntimeAsync(
        WorkspaceInfo workspace, IConfigStore store, string dir, ILlmClientFactory factory) =>
        SeekClawRuntime.CreateIsolated(workspace, configureServices: services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(new SeekClawDatabase(Path.Combine(dir, "state.db")));
            services.AddSingleton<ILlmHttpFactory>(new LlmHttpFactory());
            services.AddSingleton(factory);
            services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
        });

    private sealed class MemoryClientFactory(params string[] texts) : ILlmClientFactory
    {
        public List<LlmRequest> Requests { get; } = [];
        private readonly Queue<string> _texts = new(texts);

        public ILlmClient GetClient(string kind) => new MemoryClient(this);

        private sealed class MemoryClient(MemoryClientFactory owner) : ILlmClient
        {
            public string Kind => "openai";

            public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
                LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
            {
                owner.Requests.Add(request);
                await Task.Yield();
                yield return new LlmCompleted(new LlmCompletion
                {
                    Text = owner._texts.Count > 0 ? owner._texts.Dequeue() : "[]",
                    FinishReason = "stop",
                });
            }
        }
    }

    private sealed class FailingMemoryClientFactory() : ILlmClientFactory
    {
        public List<LlmRequest> Requests { get; } = [];

        public ILlmClient GetClient(string kind) => new FailingClient(this);

        private sealed class FailingClient(FailingMemoryClientFactory owner) : ILlmClient
        {
            public string Kind => "openai";

            public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
                LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
            {
                owner.Requests.Add(request);
                await Task.Yield();
                // The main turn succeeds; only the memory extraction call fails.
                if (owner.Requests.Count > 1)
                    throw new LlmException("simulated memory extraction failure", retryable: false);
                yield return new LlmCompleted(new LlmCompletion { Text = "任务已完成", FinishReason = "stop" });
            }
        }
    }
}
