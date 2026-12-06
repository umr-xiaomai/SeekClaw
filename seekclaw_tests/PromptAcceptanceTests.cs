using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Goals;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Skills;
using SeekClaw.Runtime.Verification;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class PromptAcceptanceTests : IDisposable
{
    private const string ReleaseTest = "dotnet test SeekClaw.slnx -c Release";
    private const string CalibrationHeading = "# Behavioral boundaries & calibration";
    private static readonly string[] SeekClawGates =
        [ReleaseTest, "pnpm test", "pnpm build", @".\build.cmd --platform windows --target installer --verbose"];

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("seekclaw-prompt-acceptance-");
    private SeekClawDatabase? _database;

    [Theory]
    [InlineData(null, "default")]
    [InlineData(null, "disabled")]
    [InlineData(null, "missing")]
    [InlineData("system/coder", "default")]
    [InlineData("system/coder", "disabled")]
    [InlineData("system/coder", "missing")]
    public async Task ShippedSystemPrompt_IncludesValidationAndRepositoryGates(string? promptKey, string calibration)
    {
        var workspace = DetectWorkspace(FindCheckout(), new WorkspaceConfig
        {
            SystemPrompt = promptKey,
            EnableCalibration = calibration switch { "disabled" => false, "missing" => true, _ => null },
            CalibrationPrompt = calibration == "missing" ? "system/missing-calibration-for-test" : null,
        });
        var provider = new RecordingProvider();
        await using var runtime = CreateRuntime(workspace, provider);
        if (calibration == "disabled") runtime.ConfigStore.Config.Agent.EnableCalibration = true;
        Assert.Contains(CalibrationHeading, runtime.Prompts.Get("system/calibration"));

        var prompt = (await RunTurn(runtime, provider, workspace)).System;

        Assert.NotNull(prompt);
        Assert.StartsWith(promptKey is null ? "You are SeekClaw, an industrial-grade AI coding agent" :
            "You are SeekClaw in coder mode", prompt);
        var validation = Regex.Match(prompt, @"(?m)^# Validation[ \t]*\r?\n(?<rules>[\s\S]*?)(?=^#{1,6} |\z)");
        Assert.True(validation.Success, "The selected system prompt must contain its own # Validation section.");
        AssertAnchors(validation.Groups["rules"].Value, "acceptance criteria", "normal entry point", "Release", "evidence", "working directory");
        Assert.DoesNotContain(CalibrationHeading, prompt);
        Assert.DoesNotContain("{{agents_md}}", prompt);

        var workspaceSection = prompt.IndexOf("## AGENTS.md", StringComparison.Ordinal);
        Assert.True(workspaceSection >= 0, "Repository instructions must be rendered in the model request.");
        foreach (var gate in SeekClawGates) Assert.Contains(gate, prompt[workspaceSection..]);
    }

    [Fact]
    public async Task ChangingWorkspace_RendersItsOwnInstructionsAndKeepsReadOnlyToolBoundary()
    {
        var seekClaw = DetectWorkspace(FindCheckout(), new WorkspaceConfig());
        var otherRoot = _temp.CreateSubdirectory("other-repository").FullName;
        Directory.CreateDirectory(Path.Combine(otherRoot, ".git"));
        const string ownRule = "Run cargo check --workspace for the synthetic repository.";
        File.WriteAllText(Path.Combine(otherRoot, "AGENTS.md"), ownRule);
        var other = DetectWorkspace(otherRoot, new WorkspaceConfig { Mode = "readonly", EnableCalibration = true });
        var provider = new RecordingProvider();
        await using var runtime = CreateRuntime(seekClaw, provider);

        Assert.Contains(ReleaseTest, (await RunTurn(runtime, provider, seekClaw)).System);
        var request = await RunTurn(runtime, provider, other);

        Assert.NotNull(request.System);
        Assert.Contains(ownRule, request.System);
        Assert.Contains("[MODE: READ-ONLY]", request.System);
        Assert.Contains(CalibrationHeading, request.System);
        foreach (var gate in SeekClawGates) Assert.DoesNotContain(gate, request.System);
        Assert.Contains(request.Tools, tool => tool.Name == "read_file");
        Assert.DoesNotContain(request.Tools, tool => tool.Name is "write_file" or "edit_file" or "bash" or "exec_command");
    }

    [Fact]
    public async Task MainAndTesterRequests_UseShippedGoalDescriptionAndTesterInstructions()
    {
        var workspace = DetectWorkspace(_temp.CreateSubdirectory("role-workspace").FullName, new WorkspaceConfig());
        var provider = new RecordingProvider();
        await using var runtime = CreateRuntime(workspace, provider);

        var main = await RunTurn(runtime, provider, workspace);
        var goal = Assert.Single(main.Tools, tool => tool.Name == GoalTool.ToolName);
        AssertAnchors(goal.Description, "evidence", "criteria", "pending");

        // Select the registered specialist key the same way the child runner selects its system prompt.
        var tester = runtime.SubAgents.Resolve("tester");
        Assert.NotNull(tester);
        workspace.Config!.SystemPrompt = tester.PromptKey;
        var childPrompt = (await RunTurn(runtime, provider, workspace)).System;
        AssertAnchors(childPrompt, "Testing & Verification Sub-Agent", "working directory", "exit status");
    }

    [Fact]
    public async Task VerificationFailure_RendersShippedRepairInstructionsWithCommandAndOutput()
    {
        var root = _temp.CreateSubdirectory("repair-workspace").FullName;
        var workspace = DetectWorkspace(root, new WorkspaceConfig { Mode = "auto", AutoVerify = true });
        var provider = new RecordingProvider(
            new LlmCompletion
            {
                ToolCalls = [new ToolCallRequest("edit", "write_file", """{"path":"sample.txt","content":"edited"}""")],
                FinishReason = "tool_calls",
            },
            Answer("The edit is ready."));
        await using var runtime = CreateRuntime(workspace, provider, new FailedVerifier());

        var repairRequest = await RunTurn(runtime, provider, workspace);

        Assert.Equal("edited", File.ReadAllText(Path.Combine(root, "sample.txt")));
        Assert.Equal(3, provider.Requests.Count);
        var repair = Assert.Single(repairRequest.Messages, message => message.Role == ChatRole.User
            && message.Text.Contains(FailedVerifier.Output, StringComparison.Ordinal));
        AssertAnchors(repair.Text, "acceptance criteria", "failing stage", "pending");
        Assert.Contains(FailedVerifier.Command, repair.Text);
        Assert.DoesNotContain("{{command}}", repair.Text);
        Assert.DoesNotContain("{{error}}", repair.Text);
    }

    [Fact]
    public async Task ManualCompaction_SendsShippedSummaryInstructionsAndPriorVerificationHistory()
    {
        var workspace = DetectWorkspace(_temp.CreateSubdirectory("compaction-workspace").FullName, new WorkspaceConfig());
        const string evidence = "Debug filter: 301 passed. Release tests: passed before the edit (stale). Publish: exit 1. Installer: pending.";
        var provider = new RecordingProvider(Answer(evidence));
        await using var runtime = CreateRuntime(workspace, provider);
        var session = runtime.Sessions.Create(workspace, networkEnabled: false);
        runtime.Sessions.Append(session, ChatMessage.User("Validate the Release installer.", images: null, startsTurn: true));
        runtime.Sessions.Append(session, ChatMessage.Assistant(evidence + "\n" + new string('x', 2_000)));
        runtime.Sessions.Append(session, ChatMessage.User("Resume the checks.", images: null, startsTurn: true));
        runtime.Sessions.Append(session, ChatMessage.Assistant("Installer is still pending."));
        runtime.Sessions.Append(session, ChatMessage.User("What changed?", images: null, startsTurn: true));
        runtime.Sessions.Append(session, ChatMessage.Assistant("Publish output still needs review."));

        var result = await runtime.Agent.CompactSessionAsync(session, workspace, CancellationToken.None);

        Assert.Equal("compacted", result.Status);
        var summaryRequest = Assert.Single(provider.Requests);
        Assert.Equal("compaction", summaryRequest.Purpose);
        AssertAnchors(summaryRequest.System, "acceptance criteria", "evidence", "failed", "pending", "stale");
        Assert.Contains(summaryRequest.Messages, message => message.Text.Contains(evidence, StringComparison.Ordinal));
        var resumed = await RunTurn(runtime, provider, workspace, session);
        Assert.Contains(resumed.Messages, message => message.IsContextSummary && message.Text.Contains(evidence, StringComparison.Ordinal));
    }

    private static void AssertAnchors(string? text, params string[] anchors)
    {
        Assert.NotNull(text);
        foreach (var anchor in anchors) Assert.Contains(anchor, text, StringComparison.OrdinalIgnoreCase);
    }

    private static string FindCheckout()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "SeekClaw.slnx"))) return directory.FullName;

        throw new DirectoryNotFoundException("Run the prompt acceptance tests from a SeekClaw checkout containing SeekClaw.slnx.");
    }

    private WorkspaceInfo DetectWorkspace(string path, WorkspaceConfig config)
    {
        var detected = new WorkspaceManager(Path.Combine(_temp.FullName, "profile")).Detect(path);
        return new WorkspaceInfo
        {
            Root = detected.Root,
            ProjectKinds = detected.ProjectKinds,
            ProjectStateDirectory = detected.ProjectStateDirectory,
            Config = config,
        };
    }

    private SeekClawRuntime CreateRuntime(WorkspaceInfo workspace, RecordingProvider provider, IVerifier? verifier = null)
    {
        var config = new ConfigStore(Path.Combine(_temp.FullName, "config.json"), Path.Combine(_temp.FullName, "state.json"));
        var database = _database = new SeekClawDatabase(Path.Combine(_temp.FullName, "state.db"));
        return SeekClawRuntime.CreateIsolated(workspace, configureServices: services =>
        {
            services.AddSingleton<IConfigStore>(config);
            services.AddSingleton<IWorkspaceManager>(new WorkspaceManager(Path.Combine(_temp.FullName, "profile")));
            services.AddSingleton<IPromptProvider>(_ => new FilePromptProvider([Path.Combine(AppContext.BaseDirectory, "prompts")]));
            services.AddSingleton<IProviderManager>(provider);
            services.AddSingleton<ISessionStore, InMemorySessionStore>();
            services.AddSingleton(sp => new SkillManager(config, sp.GetRequiredService<IPromptRegistry>(),
                Path.Combine(_temp.FullName, "skills")));
            services.AddSingleton(database);
            if (verifier is not null) services.AddSingleton<IVerifier>(verifier);
        });
    }

    private static async Task<LlmRequest> RunTurn(SeekClawRuntime runtime, RecordingProvider provider,
        WorkspaceInfo workspace, AgentSession? session = null)
    {
        session ??= runtime.Sessions.Create(workspace, networkEnabled: false);
        var result = await runtime.Agent.RunTurnAsync(session, workspace, "Review the current verification status.",
            CancellationToken.None, captureCrossSessionMemory: false);
        Assert.Null(result.Error);
        return provider.Requests[^1];
    }

    private static LlmCompletion Answer(string text) => new() { Text = text, FinishReason = "stop" };

    private sealed class RecordingProvider(params LlmCompletion[] responses) : IProviderManager
    {
        private static readonly ModelInfo Model = new(new ProviderConfig { Id = "test", Kind = "openai" },
            new ModelConfig { Id = "test", ContextWindow = 128_000, MaxOutput = 1024 });
        public List<LlmRequest> Requests { get; } = [];
        public ModelInfo ResolveActive(WorkspaceConfig? workspace = null) => Model;
        public IReadOnlyList<ModelInfo> BuildCandidates(WorkspaceConfig? workspace = null) => [Model];

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(Func<ModelInfo, LlmRequest> requestFactory,
            WorkspaceConfig? workspace, [EnumeratorCancellation] CancellationToken ct,
            Func<ModelInfo, bool>? candidateFilter = null, ModelInfo? pinnedModel = null)
        {
            ct.ThrowIfCancellationRequested();
            var index = Requests.Count;
            Requests.Add(requestFactory(Model));
            yield return new LlmCompleted(index < responses.Length ? responses[index] : Answer("Verification status noted."));
            await Task.CompletedTask;
        }

        public Task<(bool Success, string Detail, double LatencyMs)> TestModelAsync(ModelInfo model, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<string>> FetchModelsAsync(ProviderConfig provider, string? url = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FailedVerifier : IVerifier
    {
        public const string Command = "dotnet publish -c Release";
        public const string Output = "Synthetic publish failure (exit 1).";
        public string ResolveCommand(WorkspaceInfo workspace) => Command;
        public Task<VerifyResult> VerifyAsync(WorkspaceInfo workspace, CancellationToken ct) =>
            Task.FromResult(new VerifyResult(false, Command, Output));
    }

    public void Dispose()
    {
        if (_database is not null)
        {
            using var connection = _database.OpenConnection();
            SqliteConnection.ClearPool(connection);
        }
        _temp.Delete(recursive: true);
    }
}
