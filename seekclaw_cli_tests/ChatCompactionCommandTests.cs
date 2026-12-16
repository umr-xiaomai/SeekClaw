using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Cli.Ui;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Cli.Tests;

[CollectionDefinition("Process current directory", DisableParallelization = true)]
public sealed class CurrentDirectoryCollection;

[Collection("Process current directory")]
public sealed class ChatCompactionCommandTests
{
    [Fact]
    public async Task CompactAfterCdReloadsOriginalSessionAndUsesCurrentExecutionWorkspace()
    {
        var directory = Directory.CreateTempSubdirectory("seekclaw-cli-compact-cd-");
        var previousDirectory = Directory.GetCurrentDirectory();
        var database = new SeekClawDatabase(Path.Combine(directory.FullName, "data.db"));
        try
        {
            var originalRoot = directory.CreateSubdirectory("original").FullName;
            var targetRoot = directory.CreateSubdirectory("target").FullName;
            var workspaces = new WorkspaceManager(directory.CreateSubdirectory("state").FullName);
            var originalWorkspace = workspaces.Detect(originalRoot);
            var config = new ConfigStore(Path.Combine(directory.FullName, "config.json"), Path.Combine(directory.FullName, "state.json"));
            config.Config.Providers = [new ProviderConfig
            {
                Id = "test",
                Kind = "openai",
                BaseUrl = "https://example.invalid/v1",
                Models = [new ModelConfig { Id = "model", ContextWindow = 128_000, MaxOutput = 8_192 }],
            }];
            config.Config.Provider = "test";
            config.Config.Model = "model";
            config.Config.Agent.EnableCrossSessionMemory = false;
            await using var runtime = SeekClawRuntime.CreateIsolated(originalWorkspace, configureServices: services =>
            {
                services.AddSingleton<IConfigStore>(config);
                services.AddSingleton<IWorkspaceManager>(workspaces);
                services.AddSingleton(database);
                services.AddSingleton(new SessionTurnCoordinator());
            });
            var session = runtime.Sessions.Create(originalWorkspace);
            var sessionState = new ChatLoop.InteractiveSessionState(session, originalWorkspace);
            var loop = new ChatLoop(runtime);
            using var screen = new TerminalTestScreen(new TerminalSize(100, 24));
            using var renderer = new TerminalRenderer(runtime.Events, new LiveRegion(screen), () => screen.Size);
            string? promptWorkspace = null;
            using var probe = runtime.PromptRegistry.Register(new PromptContribution("compact-cd-probe", PromptSlot.Workspace, (context, _) =>
            {
                promptWorkspace = context.WorkspaceRoot;
                return ValueTask.FromResult<string?>(null);
            }));

            Assert.False(await loop.HandleSlashCommandAsync("/cd " + targetRoot, sessionState, renderer, false, CancellationToken.None));
            Assert.Equal(targetRoot, runtime.Workspace.Root);
            Assert.Same(originalWorkspace, sessionState.StorageWorkspace);

            var originalDefault = config.Config.Agent.Mode;
            Assert.False(await loop.HandleSlashCommandAsync("/mode readonly", sessionState, renderer, false, CancellationToken.None));
            Assert.False(await loop.HandleSlashCommandAsync("/mode full", sessionState, renderer, true, CancellationToken.None));
            Assert.False(await loop.HandleSlashCommandAsync("/mode invalid", sessionState, renderer, false, CancellationToken.None));
            Assert.Equal("readonly", sessionState.Session.Header.ApprovalMode);
            Assert.Equal("readonly", runtime.Sessions.GetHeader(originalWorkspace, session.Header.Id)!.ApprovalMode);
            Assert.Equal(originalDefault, config.Config.Agent.Mode);

            // Persist history through a different session object, as a scheduled turn can do while the REPL is idle.
            var writer = Assert.IsType<AgentSession>(runtime.Sessions.Load(originalWorkspace, session.Header.Id));
            runtime.Sessions.Append(writer, ChatMessage.User("Fresh saved user message"));
            runtime.Sessions.Append(writer, ChatMessage.Assistant("Fresh saved response"));
            Assert.Empty(session.Messages);
            Assert.Null(runtime.Sessions.Load(runtime.Workspace, session.Header.Id));

            Assert.False(await loop.HandleSlashCommandAsync("/compact", sessionState, renderer, false, CancellationToken.None));
            renderer.Flush();

            Assert.Equal(targetRoot, promptWorkspace);
            Assert.Equal(writer.Messages.Select(message => message.Text), session.Messages.Select(message => message.Text));
            Assert.Contains("当前会话没有可压缩的历史", screen.Transcript);
            var saved = Assert.IsType<AgentSession>(runtime.Sessions.Load(originalWorkspace, session.Header.Id));
            Assert.Equal(writer.MessageIds, saved.MessageIds);
            Assert.Null(runtime.Sessions.Load(runtime.Workspace, session.Header.Id));
        }
        finally
        {
            Directory.SetCurrentDirectory(previousDirectory);
            using (var connection = database.OpenConnection())
                SqliteConnection.ClearPool(connection);
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("idle", "当前会话没有可压缩的历史")]
    [InlineData("running", "Wait for the current turn to finish")]
    [InlineData("locked", "会话正在运行")]
    [InlineData("cancelled", "Context compaction cancelled")]
    public async Task CompactReportsTheCurrentSessionStateWithoutAddingChatMessages(string sessionState, string expected)
    {
        var directory = Directory.CreateTempSubdirectory("seekclaw-cli-compact-");
        SeekClawDatabase? database = null;
        try
        {
            database = new SeekClawDatabase(Path.Combine(directory.FullName, "data.db"));
            var config = new ConfigStore(Path.Combine(directory.FullName, "config.json"), Path.Combine(directory.FullName, "state.json"));
            var turns = new SessionTurnCoordinator();
            await using var runtime = SeekClawRuntime.CreateIsolated(
                new WorkspaceInfo { Root = directory.FullName, ProjectKinds = [] }, configureServices: services =>
                {
                    services.AddSingleton<IConfigStore>(config);
                    services.AddSingleton(database);
                    services.AddSingleton(turns);
                });
            var session = runtime.Sessions.Create(runtime.Workspace);
            using var held = sessionState == "locked"
                ? await turns.AcquireAsync($"{session.FilePath}|{session.Scope}|{session.Header.Id}", CancellationToken.None)
                : null;
            using var screen = new TerminalTestScreen(new TerminalSize(100, 24));
            using var renderer = new TerminalRenderer(runtime.Events, new LiveRegion(screen), () => screen.Size);
            var cancellation = new CancellationToken(canceled: sessionState == "cancelled");

            await new ChatLoop(runtime).HandleSlashCommandAsync("/compact", new(session, runtime.Workspace), renderer,
                sessionState == "running", cancellation);
            renderer.Flush();

            Assert.Contains(expected, screen.Transcript);
            Assert.Empty(session.Messages);
        }
        finally
        {
            if (database is not null)
            {
                using var connection = database.OpenConnection();
                SqliteConnection.ClearPool(connection);
            }
            directory.Delete(recursive: true);
        }
    }
}
