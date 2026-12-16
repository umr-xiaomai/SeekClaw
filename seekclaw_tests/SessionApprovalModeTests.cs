using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class SessionApprovalModeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("seekclaw-session-permissions-");

    [Fact]
    public void LegacyDatabaseSnapshotsExistingDefaultsAtMigration()
    {
        var config = CreateConfig();
        config.Config.Agent.Mode = "manual";
        var workspaces = new WorkspaceManager(Path.Combine(_root.FullName, "profile", ".seekclaw"));
        var global = workspaces.CreateGlobal();
        var workspace = CreateWorkspace(workspaces);
        Directory.CreateDirectory(workspace.SeekClawDir);
        File.WriteAllText(workspace.ConfigFile, "{\"mode\":\"readonly\"}");
        workspace = workspaces.Detect(workspace.Root);
        var file = Path.Combine(_root.FullName, "legacy.db");
        using (var connection = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE sessions (
                    scope TEXT NOT NULL, id TEXT NOT NULL, workspace TEXT NULL, title TEXT NULL,
                    archived INTEGER NOT NULL DEFAULT 0, reasoning_level INTEGER NOT NULL,
                    created_at TEXT NOT NULL, updated_at TEXT NOT NULL, PRIMARY KEY(scope, id)
                );
                INSERT INTO sessions(scope, id, workspace, reasoning_level, created_at, updated_at)
                VALUES ($global, 'legacy-global', NULL, 0, $now, $now),
                       ($scope, 'legacy-project', $workspace, 0, $now, $now);
                """;
            command.Parameters.AddWithValue("$global", SeekClawDatabase.ScopeKey(global));
            command.Parameters.AddWithValue("$scope", SeekClawDatabase.ScopeKey(workspace));
            command.Parameters.AddWithValue("$workspace", workspace.Root);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }

        ISessionStore migrated = new SessionStore(new SeekClawDatabase(file), config, workspaces);
        config.Config.Agent.Mode = "full";
        workspace.Config!.Mode = "full";

        Assert.Equal("manual", migrated.Load(global, "legacy-global")!.Header.ApprovalMode);
        Assert.Equal("readonly", migrated.Load(workspace, "legacy-project")!.Header.ApprovalMode);
        Assert.Equal("readonly", migrated.Fork(workspace, "legacy-project").Header.ApprovalMode);
        Assert.Equal("full", migrated.Create(workspace).Header.ApprovalMode);
        Assert.Equal("full", migrated.Create(global).Header.ApprovalMode);
        Assert.Null(migrated.GetHeader(global, "legacy-project"));
    }

    [Fact]
    public void InMemorySessionsKeepIndependentModesAndInheritOnFork()
    {
        var config = CreateConfig();
        var workspaces = new WorkspaceManager(Path.Combine(_root.FullName, "profile", ".seekclaw"));
        var workspace = CreateWorkspace(workspaces);
        config.Config.Agent.Mode = "manual";
        ISessionStore sessions = new InMemorySessionStore(config);
        var first = sessions.Create(workspace);
        config.Config.Agent.Mode = "full";
        var second = sessions.Create(workspace);
        sessions.UpdateMetadata(workspace, first.Header.Id, approvalMode: "ro");

        Assert.Equal("readonly", sessions.Fork(workspace, first.Header.Id).Header.ApprovalMode);
        Assert.Equal("full", sessions.Load(workspace, second.Header.Id)!.Header.ApprovalMode);
        Assert.Throws<FileNotFoundException>(() => sessions.UpdateMetadata(workspaces.CreateGlobal(), first.Header.Id, approvalMode: "full"));
    }

    [Fact]
    public void LegacyJsonlImportUsesDefaultsFromBeforeLazyMigration()
    {
        var config = CreateConfig();
        config.Config.Agent.Mode = "manual";
        var workspaces = new WorkspaceManager(Path.Combine(_root.FullName, "profile", ".seekclaw"));
        var global = workspaces.CreateGlobal();
        var pendingProject = CreateWorkspace(workspaces);
        var changedProject = workspaces.Detect(_root.CreateSubdirectory("changed-workspace").FullName);
        Directory.CreateDirectory(changedProject.SeekClawDir);
        File.WriteAllText(changedProject.ConfigFile, "{\"mode\":\"readonly\"}");
        changedProject = workspaces.Detect(changedProject.Root);

        WriteLegacySession(pendingProject, "legacy-before-global-change");
        WriteLegacySession(changedProject, "legacy-before-project-change");
        WriteLegacySession(global, "legacy-global");
        var database = new SeekClawDatabase(Path.Combine(_root.FullName, "legacy-jsonl.db"));
        var store = new SessionStore(database, config, workspaces);

        store.PreserveLegacyApprovalModes(global, changingGlobalDefault: true, changingWorkspaceDefault: false);
        store.PreserveLegacyApprovalModes(changedProject, changingGlobalDefault: false, changingWorkspaceDefault: true);
        config.Config.Agent.Mode = "full";
        File.WriteAllText(changedProject.ConfigFile, "{\"mode\":\"full\"}");
        changedProject = workspaces.Detect(changedProject.Root);
        var reopened = new SessionStore(database, config, workspaces);

        Assert.Equal("manual", reopened.Load(pendingProject, "legacy-before-global-change")!.Header.ApprovalMode);
        Assert.Equal("readonly", reopened.Load(changedProject, "legacy-before-project-change")!.Header.ApprovalMode);
        Assert.Equal("manual", reopened.Load(global, "legacy-global")!.Header.ApprovalMode);
        Assert.Equal("full", reopened.Create(global).Header.ApprovalMode);
        Assert.Equal("full", reopened.Create(changedProject).Header.ApprovalMode);
    }

    [Fact]
    public async Task ConcurrentTurnsEnforceTheSessionModeAtTheActualFileTool()
    {
        var config = CreateConfig();
        config.Config.Agent.Mode = "full";
        var workspaces = new WorkspaceManager(Path.Combine(_root.FullName, "profile", ".seekclaw"));
        var workspace = CreateWorkspace(workspaces);
        var client = new FileWriteClient(_root.FullName);
        await using var runtime = SeekClawRuntime.CreateIsolated(workspace, configureServices: services =>
        {
            services.AddSingleton<IConfigStore>(config);
            services.AddSingleton<IWorkspaceManager>(workspaces);
            services.AddSingleton(new SeekClawDatabase(Path.Combine(_root.FullName, "permissions.db")));
            services.AddSingleton<ILlmClientFactory>(client);
        });
        var readOnly = runtime.Sessions.Create(workspace, approvalMode: "readonly");
        var manual = runtime.Sessions.Create(workspace, approvalMode: "manual");
        var full = runtime.Sessions.Create(workspace);
        config.Config.Agent.Mode = "guardrail";
        var approvals = new ConcurrentQueue<ToolApprovalRequest>();
        runtime.Approvals.SetHandler((request, _) =>
        {
            approvals.Enqueue(request);
            return ValueTask.FromResult(ToolApprovalDecision.Deny("Denied by test"));
        });

        var turns = await Task.WhenAll(new[] { readOnly, manual, full }.Select(s =>
            runtime.Agent.RunTurnAsync(s, workspace, "write one file", CancellationToken.None)));

        Assert.All(turns, turn => Assert.Null(turn.Error));
        Assert.DoesNotContain(client.Requests[readOnly.Header.Id].Tools, tool => tool.Name == "write_file");
        Assert.Contains(client.Requests[manual.Header.Id].Tools, tool => tool.Name == "write_file");
        Assert.False(File.Exists(client.OutputPath(readOnly.Header.Id)));
        Assert.False(File.Exists(client.OutputPath(manual.Header.Id)));
        Assert.Equal("approved output", File.ReadAllText(client.OutputPath(full.Header.Id)));
        var approval = Assert.Single(approvals);
        Assert.Equal(manual.Header.Id, approval.SessionId);
        Assert.Equal(AgentMode.Manual, approval.Mode);
        Assert.Contains(readOnly.Messages, message => message.Role == ChatRole.Tool && message.ToolSuccess == false);
    }

    [Fact]
    public async Task QueuedTurnReloadsApprovalModeAfterAcquiringTheSessionLease()
    {
        var config = CreateConfig();
        var workspaces = new WorkspaceManager(Path.Combine(_root.FullName, "profile"));
        var workspace = CreateWorkspace(workspaces);
        var client = new FileWriteClient(_root.FullName);
        await using var runtime = SeekClawRuntime.CreateIsolated(workspace, configureServices: services =>
        {
            services.AddSingleton<IConfigStore>(config);
            services.AddSingleton<IWorkspaceManager>(workspaces);
            services.AddSingleton(new SeekClawDatabase(Path.Combine(_root.FullName, "permissions.db")));
            services.AddSingleton<ILlmClientFactory>(client);
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var session = runtime.Sessions.Create(workspace, approvalMode: "full");
        Task<AgentTurnResult> queued;
        using (await runtime.Turns.AcquireAsync($"{session.FilePath}|{session.Scope}|{session.Header.Id}", timeout.Token))
        {
            queued = runtime.Agent.RunTurnAsync(session, workspace, "write one file", timeout.Token);
            Assert.False(queued.IsCompleted);
            runtime.Sessions.UpdateMetadata(workspace, session.Header.Id, approvalMode: "readonly");
        }

        Assert.Null((await queued).Error);
        Assert.Equal("readonly", session.Header.ApprovalMode);
        Assert.DoesNotContain(client.Requests[session.Header.Id].Tools, tool => tool.Name == "write_file");
        Assert.False(File.Exists(client.OutputPath(session.Header.Id)));
    }

    private ConfigStore CreateConfig()
    {
        var config = new ConfigStore(Path.Combine(_root.FullName, "config.json"), Path.Combine(_root.FullName, "state.json"));
        config.Config.Provider = "test";
        config.Config.Model = "test/model";
        config.Config.Providers = [new ProviderConfig
        {
            Id = "test", Kind = "openai", BaseUrl = "https://test.invalid/v1",
            Models = [new ModelConfig { Id = "model", ContextWindow = 32_000, MaxOutput = 1_024 }],
        }];
        config.Config.Agent.EnableCrossSessionMemory = false;
        config.Config.Agent.AutoVerify = false;
        return config;
    }

    private WorkspaceInfo CreateWorkspace(WorkspaceManager manager) =>
        manager.Detect(_root.CreateSubdirectory("workspace").FullName);

    private static void WriteLegacySession(WorkspaceInfo workspace, string id)
    {
        Directory.CreateDirectory(workspace.SessionsDir);
        File.WriteAllText(Path.Combine(workspace.SessionsDir, id + ".jsonl"),
            System.Text.Json.JsonSerializer.Serialize(new SessionHeader { Id = id },
                SeekClawJsonContext.Compact.SessionHeader) + Environment.NewLine);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }

    private sealed class FileWriteClient(string outputDirectory) : ILlmClientFactory, ILlmClient
    {
        public ConcurrentDictionary<string, LlmRequest> Requests { get; } = new();
        public string Kind => "openai";
        public ILlmClient GetClient(string kind) => this;
        public string OutputPath(string id) => Path.Combine(outputDirectory, $"{id}.txt");

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            var id = request.SessionId!;
            if (!Requests.TryAdd(id, request))
            {
                yield return new LlmCompleted(new LlmCompletion { Text = "Done" });
                yield break;
            }
            var arguments = new JsonObject { ["path"] = OutputPath(id), ["content"] = "approved output" };
            yield return new LlmCompleted(new LlmCompletion
            {
                ToolCalls = [new ToolCallRequest("write", "write_file", arguments.ToJsonString())],
                FinishReason = "tool_calls",
            });
        }
    }
}
