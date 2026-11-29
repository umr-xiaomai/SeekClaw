using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Coordination;
using SeekClaw.Runtime.Daemon;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Ssh;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class SshProjectContextUsageTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "seekclaw-ssh-project-usage", Guid.NewGuid().ToString("N"));
    private readonly SeekClawRuntime _runtime;
    private readonly DaemonAdminApi _admin;
    private readonly ConfigStore _config;

    public SshProjectContextUsageTests()
    {
        Directory.CreateDirectory(_root);
        _config = new ConfigStore(Path.Combine(_root, "config.json"), Path.Combine(_root, "state.json"));
        _config.Config.Providers.Clear();
        _config.Config.Provider = "test";
        _config.Config.Model = "global";
        _config.Config.Providers.Add(new ProviderConfig
        {
            Id = "test",
            Models =
            [
                new ModelConfig { Id = "global" },
                new ModelConfig { Id = "project", ContextWindow = 10_000, MaxOutput = 2_000 },
            ],
        });
        var workspaces = new WorkspaceManager(Path.Combine(_root, "profile"));
        var global = workspaces.CreateGlobal();
        _runtime = SeekClawRuntime.CreateIsolated(global, configureServices: services => services
            .AddSingleton<IConfigStore>(_config)
            .AddSingleton<IWorkspaceManager>(workspaces)
            .AddSingleton<ISshConnectionStore>(new SshConnectionStore(Path.Combine(_root, "ssh-connections.json")))
            .AddSingleton(new SeekClawDatabase(Path.Combine(_root, "test.db"))));
        _admin = new DaemonAdminApi(_runtime, global, new FileLockCoordinator());
    }

    [Fact]
    public async Task UsesLocalStateAndFreshTurnProjectionWithoutOpeningConnections()
    {
        using var sshEndpoint = new TcpListener(IPAddress.Loopback, 0);
        using var mcpEndpoint = new TcpListener(IPAddress.Loopback, 0);
        sshEndpoint.Start();
        mcpEndpoint.Start();
        var workspace = RegisterProject(((IPEndPoint)sshEndpoint.LocalEndpoint).Port);
        var mcpPort = ((IPEndPoint)mcpEndpoint.LocalEndpoint).Port;
        File.WriteAllText(workspace.ConfigFile, $$"""
            {
              "provider": "test", "model": "project", "disabledSkills": ["ssh-disabled-skill"],
              "mcp": { "servers": { "ssh-project-mcp": {
                "transport": "http", "url": "http://127.0.0.1:{{mcpPort}}/mcp"
              } } }
            }
            """);
        File.WriteAllText(Path.Combine(workspace.SeekClawDir, "AGENTS.md"), "not injected as SSH project rules");
        AddSkill(workspace, "ssh-local-skill");
        AddSkill(workspace, "ssh-disabled-skill");

        var usage = await GetUsageAsync();
        Assert.Equal(10_000, usage["contextWindow"]!.GetValue<int>());
        Assert.Equal(7_500, usage["safeInputBudget"]!.GetValue<long>());
        Assert.Empty(usage["rules"]!.AsArray());
        Assert.Contains(usage["skills"]!.AsArray(), row => row!["label"]!.GetValue<string>() == "ssh-local-skill");
        Assert.DoesNotContain(usage["skills"]!.AsArray(), row => row!["label"]!.GetValue<string>() == "ssh-disabled-skill");
        Assert.Equal(new[] { "tool_search", "ssh-project-mcp" },
            usage["mcp"]!.AsArray().Select(row => row!["label"]!.GetValue<string>()).ToArray());
        Assert.False(usage.ContainsKey("unavailableReasons"));

        _config.Config.Agent.NetworkEnabled = false;
        usage = await GetUsageAsync();
        Assert.Empty(usage["mcp"]!.AsArray());
        Assert.False(sshEndpoint.Pending());
        Assert.False(mcpEndpoint.Pending());
    }

    [Fact]
    public async Task UnavailableMcpIsExplicitAndRetainsKnownContributions()
    {
        var workspace = RegisterProject(22);
        File.WriteAllText(workspace.ConfigFile, "{invalid");
        AddSkill(workspace, "ssh-known-skill");

        var usage = await GetUsageAsync();
        Assert.Empty(usage["rules"]!.AsArray());
        Assert.Contains(usage["skills"]!.AsArray(), row => row!["label"]!.GetValue<string>() == "ssh-known-skill");
        Assert.True(usage.ContainsKey("mcp"));
        Assert.Null(usage["mcp"]);
        Assert.Contains("local project configuration", usage["unavailableReasons"]!["mcp"]!.GetValue<string>());
    }

    private WorkspaceInfo RegisterProject(int port)
    {
        var profile = _runtime.SshConnections.Upsert(new SshConnectionProfile { Host = "127.0.0.1", Port = port });
        var workspace = _runtime.Workspaces.CreateSsh(profile, "/home/seekclaw-tests/project");
        _runtime.Projects.Upsert("ssh-project", workspace.Root, "SSH test project");
        Directory.CreateDirectory(workspace.SeekClawDir);
        return workspace;
    }

    private static void AddSkill(WorkspaceInfo workspace, string name)
    {
        var dir = Directory.CreateDirectory(Path.Combine(workspace.SkillsDir, name)).FullName;
        File.WriteAllText(Path.Combine(dir, "skill.yaml"), $"name: {name}\ndescription: Local skill metadata\n");
        File.WriteAllText(Path.Combine(dir, "prompt.txt"), "Local skill instructions");
    }

    private async Task<JsonObject> GetUsageAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await _admin.GetProjectContextUsageAsync(new JsonObject { ["id"] = "ssh-project" },
            _runtime.Providers, timeout.Token);
        return JsonNode.Parse(result)!.AsObject();
    }

    public async ValueTask DisposeAsync()
    {
        await _runtime.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }
}
