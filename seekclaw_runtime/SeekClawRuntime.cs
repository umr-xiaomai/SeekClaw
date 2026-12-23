using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Coordination;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Extensions;
using SeekClaw.Runtime.Goals;
using SeekClaw.Runtime.Mcp;
using SeekClaw.Runtime.Memory;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Projects;
using SeekClaw.Runtime.Scheduling;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Skills;
using SeekClaw.Runtime.Ssh;
using SeekClaw.Runtime.SubAgents;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Tools.Builtin;
using SeekClaw.Runtime.Verification;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime;

/// <summary>
/// Composition root and facade of the SeekClaw runtime. Every front end
/// (CLI today; GUI / Web / daemon clients tomorrow) drives the runtime through this type.
/// </summary>
public sealed class SeekClawRuntime : IAsyncDisposable, IDisposable
{
    private readonly ServiceProvider _services;

    public WorkspaceInfo Workspace { get; private set; }

    public IConfigStore ConfigStore => _services.GetRequiredService<IConfigStore>();
    public IEventBus Events => _services.GetRequiredService<IEventBus>();
    public IPromptProvider Prompts => _services.GetRequiredService<IPromptProvider>();
    public IPromptRegistry PromptRegistry => _services.GetRequiredService<IPromptRegistry>();
    public IModelRegistry Models => _services.GetRequiredService<IModelRegistry>();
    public IProviderManager Providers => _services.GetRequiredService<IProviderManager>();
    public IUsageTracker Usage => _services.GetRequiredService<IUsageTracker>();
    public IHealthChecker Health => _services.GetRequiredService<IHealthChecker>();
    public IToolRegistry Tools => _services.GetRequiredService<IToolRegistry>();
    public IWorkspaceManager Workspaces => _services.GetRequiredService<IWorkspaceManager>();
    public ISessionStore Sessions => _services.GetRequiredService<ISessionStore>();
    public ICrossSessionMemoryStore Memories => _services.GetRequiredService<ICrossSessionMemoryStore>();
    public IProjectStore Projects => _services.GetRequiredService<IProjectStore>();
    public ISshConnectionStore SshConnections => _services.GetRequiredService<ISshConnectionStore>();
    public IScheduleStore Schedules => _services.GetRequiredService<IScheduleStore>();
    public SeekClawDatabase Database => _services.GetRequiredService<SeekClawDatabase>();
    public SkillManager Skills => _services.GetRequiredService<SkillManager>();
    public ExtensionManager Extensions { get; } = ExtensionManager.CreateDefault();
    public IMcpManager Mcp => _services.GetRequiredService<IMcpManager>();
    public ISubAgentRegistry SubAgents => _services.GetRequiredService<ISubAgentRegistry>();
    public SubAgentRunner SubAgentRunner => _services.GetRequiredService<SubAgentRunner>();
    public ToolApprovalService Approvals => _services.GetRequiredService<ToolApprovalService>();
    public Agent Agent => _services.GetRequiredService<Agent>();
    public CommandSessionManager Commands => _services.GetRequiredService<CommandSessionManager>();
    public WorktreeManager Worktrees => _services.GetRequiredService<WorktreeManager>();
    public ExecutionBackendGate BackendGate => _services.GetRequiredService<ExecutionBackendGate>();
    public SessionTurnCoordinator Turns => _services.GetRequiredService<SessionTurnCoordinator>();
    public SessionGoalStore Goals => _services.GetRequiredService<SessionGoalStore>();
    public ExecutionRecordStore ExecutionRecords => _services.GetRequiredService<ExecutionRecordStore>();
    public McpAuthentication McpAuth => _services.GetRequiredService<McpAuthentication>();
    public RuntimeTaskServices TaskServices => _services.GetRequiredService<RuntimeTaskServices>();
    public SubAgentTaskManager SubAgentTasks => TaskServices.SubAgents;

    /// <summary>Long-lived services are shared by foreground, background and delegated runtimes.</summary>
    internal void ShareTaskServices(IServiceCollection services)
    {
        TaskServices.ShareWith(services);
        services.AddSingleton(BackendGate);
        if (_services.GetService<Browser.IBrowserBridge>() is { } browser)
            services.AddSingleton(browser);
        services.AddSingleton<IConfigStore>(new TaskConfigStore(ConfigStore));
    }

    private SeekClawRuntime(ServiceProvider services, WorkspaceInfo workspace)
    {
        _services = services;
        Workspace = workspace;
    }

    public static SeekClawRuntime Create(string? startDirectory = null)
        => CreateCore(startDirectory, null);

    /// <summary>
    /// Creates an isolated runtime for one concurrent agent turn. The daemon uses one
    /// instance per task so workspace prompts, skills, MCP registrations and event
    /// subscriptions cannot leak between tasks.
    /// </summary>
    internal static SeekClawRuntime CreateIsolated(
        WorkspaceInfo workspace,
        IFileLockCoordinator? coordinator,
        string? turnOwner,
        Action<IServiceCollection>? configureServices)
        => CreateIsolated(workspace, coordinator, turnOwner, null, configureServices);

    internal static SeekClawRuntime CreateIsolated(
        WorkspaceInfo workspace,
        IFileLockCoordinator? coordinator = null,
        string? turnOwner = null,
        SubAgentScope? subAgentScope = null,
        Action<IServiceCollection>? configureServices = null)
    {
        SeekClawPaths.EnsureCreated();

        var serviceCollection = new ServiceCollection()
            .AddSeekClawRuntime(coordinator, turnOwner, subAgentScope);
        // Lets the daemon inject process-wide shared infrastructure (HttpClient
        // pool, circuit breaker) before per-turn state is added.
        configureServices?.Invoke(serviceCollection);
        var services = serviceCollection.BuildServiceProvider();
        var runtime = new SeekClawRuntime(services, workspace);
        runtime.Prompts.SetWorkspaceRoot(workspace.IsGlobal ? null : workspace.PromptsDir);
        runtime.Skills.Attach(workspace);
        runtime.RegisterBasePromptContributions();
        runtime.RegisterBuiltinTools();
        return runtime;
    }

    internal static SeekClawRuntime Create(
        string startDirectory,
        IConfigStore configStore,
        string? databaseFile = null,
        IHealthChecker? healthChecker = null,
        IWorkspaceManager? workspaceManager = null)
        => CreateCore(startDirectory, services =>
        {
            services.AddSingleton(configStore);
            if (workspaceManager is not null)
                services.AddSingleton(workspaceManager);
            if (databaseFile is not null)
                services.AddSingleton(new SeekClawDatabase(databaseFile));
            if (healthChecker is not null)
                services.AddSingleton(healthChecker);
        });

    private static SeekClawRuntime CreateCore(
        string? startDirectory,
        Action<IServiceCollection>? configureServices)
    {
        SeekClawPaths.EnsureCreated();

        var serviceCollection = new ServiceCollection().AddSeekClawRuntime();
        configureServices?.Invoke(serviceCollection);
        var services = serviceCollection.BuildServiceProvider();
        var workspace = services.GetRequiredService<IWorkspaceManager>().Detect(startDirectory);

        var runtime = new SeekClawRuntime(services, workspace);
        runtime.Workspace = runtime.AttachProjectWorkspaceFolders(workspace, startDirectory ?? Directory.GetCurrentDirectory());
        runtime.Prompts.SetWorkspaceRoot(runtime.Workspace.PromptsDir);
        runtime.Skills.Attach(runtime.Workspace);
        runtime.RegisterBasePromptContributions();
        runtime.RegisterBuiltinTools();
        return runtime;
    }

    /// <summary>Re-detects the workspace (used after directory changes or init).</summary>
    public void RefreshWorkspace(string? startDirectory = null)
    {
        var requested = startDirectory ?? Directory.GetCurrentDirectory();
        var detected = Workspaces.Detect(requested);
        Workspace = AttachProjectWorkspaceFolders(detected, requested);
        Prompts.SetWorkspaceRoot(Workspace.PromptsDir);
        Skills.Attach(Workspace);
    }

    /// <summary>Attaches persisted extra workspace folders when the workspace is a project's primary folder.</summary>
    public WorkspaceInfo AttachProjectWorkspaceFolders(WorkspaceInfo workspace, string? requestedPath = null)
    {
        if (workspace.IsGlobal) return workspace;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in new[] { workspace.Root, requestedPath })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try { keys.Add(SeekClawDatabase.PathKey(candidate)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        var project = Projects.List().FirstOrDefault(item =>
            item.AllWorkspaceFolders().Any(folder => keys.Contains(SeekClawDatabase.PathKey(folder)))
            || item.WorkspaceFolders.Any(folder => keys.Contains(SeekClawDatabase.PathKey(folder))));
        if (project is null) return workspace;
        var currentKey = SeekClawDatabase.PathKey(workspace.Root);
        var extra = project.AllWorkspaceFolders()
            .Where(folder => !SeekClawDatabase.PathKey(folder).Equals(currentKey, StringComparison.Ordinal))
            .ToList();
        return extra.Count == 0 ? workspace : workspace.WithWorkspaceFolders(extra);
    }

    public Task<IReadOnlyList<McpServerStatus>> ConnectMcpAsync(CancellationToken ct) =>
        Mcp.ConnectAllAsync(Workspace, ct);

    private void RegisterBasePromptContributions()
    {
        var registry = PromptRegistry;
        var prompts = Prompts;
        var configStore = ConfigStore;

        // Main system prompt — key configurable, overridable per workspace.
        registry.Register(new PromptContribution("system", PromptSlot.System, (ctx, _) =>
        {
            if (ctx.Variables.TryGetValue("scope", out var scope) && scope == "global")
                return ValueTask.FromResult(prompts.TryGet("system/global"));

            var defaultKey = ctx.WorkspaceConfig?.SystemPrompt ?? configStore.Config.Agent.SystemPrompt;
            return ValueTask.FromResult(prompts.TryGet(defaultKey));
        }));

        // Personality is a small, swappable voice layer. It never changes tool authority.
        registry.Register(new PromptContribution("personality", PromptSlot.System, (ctx, _) =>
        {
            var personality = ctx.Variables.TryGetValue("personality", out var value) && !string.IsNullOrWhiteSpace(value)
                ? value
                : "pragmatic";
            return ValueTask.FromResult(prompts.TryGet($"personality/{personality}"));
        }));

        // Model capabilities are part of the runtime contract, not an assumption the model
        // must infer from its name. Keep this after the user-configurable system prompt so a
        // workspace override cannot accidentally make a declared vision model deny image input.
        registry.Register(new PromptContribution("model-capabilities", PromptSlot.System, (ctx, _) =>
        {
            var vision = ctx.Variables.TryGetValue("vision", out var visionValue)
                && bool.TryParse(visionValue, out var supportsVision)
                && supportsVision;
            var imageOutput = ctx.Variables.TryGetValue("image", out var imageValue)
                && bool.TryParse(imageValue, out var supportsImageOutput)
                && supportsImageOutput;
            return ValueTask.FromResult<string?>(PromptVariables.BuildCapabilityInstruction(vision, imageOutput));
        }));

        // Collaboration & approval mode supplies the behavioral contract for runs.
        registry.Register(new PromptContribution("collaboration-mode", PromptSlot.System, (ctx, _) =>
        {
            var mode = ctx.Variables.TryGetValue("mode", out var modeValue) ? modeValue : "guardrail";
            var key = mode switch
            {
                "manual" or "plan" => "system/planner",
                "readonly" => "system/readonly",
                "full" or "auto" => "system/auto",
                _ => null,
            };
            return ValueTask.FromResult(key is null ? null : prompts.TryGet(key));
        }));

        // Permission context is runtime state, not a model assumption. It tells the model
        // what authority it has before it can make a dangerous or disallowed tool call.
        registry.Register(new PromptContribution("permissions", PromptSlot.System, (ctx, _) =>
            ValueTask.FromResult(prompts.TryGet("system/permissions"))));

        // Behavioral boundary calibration (few-shot examples for critical tool-use boundaries).
        registry.Register(new PromptContribution("calibration", PromptSlot.System, (ctx, _) =>
        {
            var enabled = ctx.WorkspaceConfig?.EnableCalibration ?? configStore.Config.Agent.EnableCalibration;
            if (!enabled)
                return ValueTask.FromResult<string?>(null);

            var key = ctx.WorkspaceConfig?.CalibrationPrompt ?? configStore.Config.Agent.CalibrationPrompt;
            return ValueTask.FromResult(prompts.TryGet(key));
        }));

        // Developer prompts per detected project kind (dotnet, node, python, rust, unity, vue…).
        registry.Register(new PromptContribution("developer", PromptSlot.Developer, (ctx, _) =>
        {
            var parts = ctx.ProjectKinds
                .Select(kind => prompts.TryGet($"developer/{kind}"))
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .Select(text => text!.Trim())
                .ToList();
            return ValueTask.FromResult<string?>(parts.Count == 0 ? null : string.Join("\n\n", parts));
        }));

        // Repository instructions (AGENTS.md) are injected as bounded, user-authored context.
        registry.Register(new PromptContribution("agents-md", PromptSlot.Workspace, (ctx, _) =>
        {
            if (!ctx.Variables.TryGetValue("agents_md", out var agentsMd) || string.IsNullOrWhiteSpace(agentsMd))
                return ValueTask.FromResult<string?>(null);
            return ValueTask.FromResult(prompts.TryGet("builtin/agents_md"));
        }));

        // Workspace memory (MEMORY.md), injected through the builtin/memory template.
        registry.Register(new PromptContribution("memory", PromptSlot.Memory, (ctx, _) =>
        {
            if (!ctx.Variables.TryGetValue("memory", out var memory) || string.IsNullOrWhiteSpace(memory))
                return ValueTask.FromResult<string?>(null);
            return ValueTask.FromResult<string?>(prompts.TryGet("builtin/memory") ?? memory);
        }));

        // Opt-in user-level memory, kept separate from workspace-authored MEMORY.md.
        registry.Register(new PromptContribution("cross-session-memory", PromptSlot.Memory, (ctx, _) =>
        {
            if (!ctx.Variables.TryGetValue("cross_session_memory", out var memory) || string.IsNullOrWhiteSpace(memory))
                return ValueTask.FromResult<string?>(null);
            return ValueTask.FromResult<string?>(prompts.TryGet("builtin/cross_session_memory") ?? memory);
        }));

        // Explicit guidance when operating on a remote SSH server workspace.
        registry.Register(new PromptContribution("ssh-environment", PromptSlot.Workspace, (ctx, _) =>
        {
            if (!SshPath.IsSshPath(ctx.WorkspaceRoot))
                return ValueTask.FromResult<string?>(null);
            ctx.Variables.TryGetValue("ssh_host", out var hostLabel);
            ctx.Variables.TryGetValue("cwd", out var remoteCwd);
            return ValueTask.FromResult<string?>(
                $"[REMOTE SSH ENVIRONMENT]\n" +
                $"You are operating directly on the remote SSH server ({hostLabel ?? "SSH"}) at working directory `{remoteCwd ?? "~"}`.\n" +
                $"All file tools (read_file, write_file, edit_file, list_dir, glob, grep) and shell execution tools (bash, exec_command) execute remotely on this server over SSH. Use POSIX paths and remote shell commands.");
        }));

        registry.Register(new PromptContribution("workspace-folders", PromptSlot.Workspace, (ctx, _) =>
        {
            var folders = ctx.Workspace?.AllWorkspaceFolders() ?? [];
            if (folders.Count <= 1) return ValueTask.FromResult<string?>(null);
            var additional = string.Join("\n", folders.Skip(1).Select(folder => $"- {folder}"));
            return ValueTask.FromResult<string?>(
                "[PROJECT WORKSPACE FOLDERS]\n" +
                "This project includes additional workspace folders:\n" +
                additional + "\n" +
                "They are part of the workspace. Use absolute paths when reading, searching, editing, or running commands in these folders.");
        }));

        // Only optional, non-authority context is eligible for lazy loading. System,
        // developer, permission, mode, and workspace-boundary contributions stay eager.
        registry.RegisterAdditionalContext(new AdditionalContextDescriptor(
            "agents_md", "Repository instructions and workspace rules from AGENTS.md.", "agents-md"));
        registry.RegisterAdditionalContext(new AdditionalContextDescriptor(
            "cross_session_memory", "Facts recalled from earlier conversations; these may be stale.", "cross-session-memory"));
        registry.RegisterAdditionalContext(new AdditionalContextDescriptor(
            "skills", "Available skill names and descriptions. Use load_skill for full skill instructions.", "skills"));
    }

    private void RegisterBuiltinTools()
    {
        var prompts = Prompts;
        Tools.Register(new GetAdditionalContextTool(prompts, PromptRegistry, Workspaces, Memories));
        if (Sessions is ISessionHistoryReader reader)
        {
            // Transient specialists use memory for their own turns. A delegated
            // read still targets persisted sessions in the parent's database.
            var central = Sessions is InMemorySessionStore && _services.GetRequiredService<SubAgentScope>().Depth > 0
                ? new SessionStore(Database) : null;
            Tools.Register(new ReadSessionTool(prompts, reader, central));
        }
        if (_services.GetService<Browser.IBrowserBridge>() is { } browser)
            Tools.Register(new Browser.BrowserTool(prompts, browser));
        foreach (var tool in new ITool[]
                 {
                     new PlanTool(prompts),
                     new GoalTool(prompts, Goals),
                     new AskUserTool(prompts),
                     new UltraWaitTool(prompts),
                     new LoadSkillTool(prompts, Skills),
                     new ScheduleTool(prompts, Schedules),
                     new SeekClaw.Runtime.Presentation.PresentArtifactTool(prompts),
                     new CommandSessionTool(prompts, Commands),
                     new ExecCommandTool(prompts, Commands),
                     new WriteStdinTool(prompts, Commands),
                     new ReadFileTool(prompts),
                     new WriteFileTool(prompts),
                     new EditFileTool(prompts),
                     new ListDirTool(prompts),
                     new GlobTool(prompts),
                     new GrepTool(prompts),
                     new BashTool(prompts),
                     new WebSearchTool(prompts),
                     new WebFetchTool(prompts),
                     new CaptureScreenTool(prompts),
                     new InvokeSubAgentTool(prompts, SubAgentRunner),
                     new SubAgentControlTool(prompts, SubAgentRunner, SubAgentTasks),
                  })
            Tools.Register(tool);

        if (BashTool.CreatePowerShellTool(prompts) is { } powerShellTool)
            Tools.Register(powerShellTool);

        Extensions.InitializeAll(this);
    }

    public async ValueTask DisposeAsync()
    {
        await Extensions.DisposeAsync().ConfigureAwait(false);
        await Mcp.DisposeAsync().ConfigureAwait(false);
        await _services.DisposeAsync().ConfigureAwait(false);
    }


    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

public static class RuntimeServiceCollectionExtensions
{
    public static IServiceCollection AddSeekClawRuntime(
        this IServiceCollection services,
        IFileLockCoordinator? coordinator = null,
        string? turnOwner = null,
        SubAgentScope? subAgentScope = null)
    {
        services.AddSingleton<IEventBus, EventBus>();
        services.AddSingleton<IConfigStore>(_ => new ConfigStore());
        services.AddSingleton<IPromptProvider>(_ => new FilePromptProvider());
        services.AddSingleton<IPromptRegistry, PromptRegistry>();
        services.AddSingleton<PromptComposer>();

        services.AddSingleton<ILlmHttpFactory, LlmHttpFactory>();
        services.AddSingleton<ILlmClient, OpenAiCompatibleClient>();
        services.AddSingleton<ILlmClient, AnthropicClient>();
        services.AddSingleton<ILlmClient, OpenAiResponsesClient>();
        services.AddSingleton<ILlmClient, GeminiClient>();
        services.AddSingleton<ILlmClientFactory, LlmClientFactory>();
        services.AddSingleton<IModelRegistry, ModelRegistry>();
        services.AddSingleton<IUsageTracker>(sp => new UsageTracker(sp.GetRequiredService<IEventBus>()));
        services.AddSingleton<IHealthChecker, HealthChecker>();
        // Resolvable breaker so every runtime has one; the daemon overrides this
        // registration with a process-wide instance shared across turn runtimes.
        services.AddSingleton<CircuitBreaker>(sp =>
            new CircuitBreaker(sp.GetRequiredService<IConfigStore>().Config.Routing.Retry));
        services.AddSingleton<IProviderManager, ProviderManager>();

        services.AddSingleton<IToolRegistry, ToolRegistry>();
        services.AddSingleton<CommandSessionManager>();
        services.AddSingleton<ToolApprovalService>();
        services.AddSingleton<IToolApprovalGate>(sp => sp.GetRequiredService<ToolApprovalService>());
        services.AddSingleton<IWorkspaceManager, WorkspaceManager>();
        services.AddSingleton<SeekClawDatabase>();
        services.AddSingleton<ExecutionRecordStore>();
        services.AddSingleton<SessionGoalStore>();
        services.AddSingleton<SubAgentTaskManager>();
        services.AddSingleton<RuntimeTaskServices>();
        services.AddSingleton(sp =>
        {
            var path = sp.GetRequiredService<SeekClawDatabase>().FilePath;
            return path == SeekClawPaths.DatabaseFile ? ExecutionBackendGate.Shared : new ExecutionBackendGate(Path.GetDirectoryName(path)!);
        });
        services.AddSingleton<WorktreeManager>();
        services.AddSingleton(sp => new SessionTurnCoordinator(Path.Combine(
            Path.GetDirectoryName(sp.GetRequiredService<SeekClawDatabase>().FilePath)!, "task-locks")));
        services.AddSingleton<McpCredentialStore>();
        services.AddSingleton<McpAuthentication>();
        services.AddSingleton<McpConnectionPool>();
        services.AddSingleton<ISessionStore, SessionStore>();
        services.AddSingleton<ICrossSessionMemoryStore, CrossSessionMemoryStore>();
        services.AddSingleton<IProjectStore, ProjectStore>();
        services.AddSingleton<ISshConnectionStore>(_ => new SshConnectionStore());
        services.AddSingleton<IScheduleStore, ScheduleStore>();
        services.AddSingleton<IVerifier, BuildVerifier>();
        services.AddSingleton(sp => new SkillManager(
            sp.GetRequiredService<IConfigStore>(),
            sp.GetRequiredService<IPromptRegistry>()));
        services.AddSingleton<ISkillManager>(sp => sp.GetRequiredService<SkillManager>());
        services.AddSingleton<IMcpManager, McpManager>();
        // Central file write-lock coordinator shared by all concurrent turns in the
        // daemon; single-turn (CLI) runtimes fall back to the no-op implementation.
        services.AddSingleton<IFileLockCoordinator>(coordinator ?? new NoopFileLockCoordinator());
        services.AddSingleton(new FileLockScope(string.IsNullOrWhiteSpace(turnOwner) ? Guid.NewGuid().ToString("N")[..8] : turnOwner));
        services.AddSingleton(subAgentScope ?? new SubAgentScope(0));
        services.AddSingleton<ISubAgentRegistry, SubAgentRegistry>();
        services.AddSingleton<SubAgentRunner>();
        services.AddSingleton<Agent>();
        return services;
    }
}
