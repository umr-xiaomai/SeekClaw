using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Skills;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class PromptCatalogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("seekclaw-catalog-tests-").FullName;

    [Fact]
    public void Catalog_FillsDescriptionsOnlyAfterReservingEveryName()
    {
        ContextPlanner.CatalogEntry[] entries =
        [
            new("first", "\n- first", ": " + new string('x', 1_000)),
            new("second", "\n- second", ": complete"),
            new("\u6280\u80fd\U0001f4a1", "\n- \u6280\u80fd\U0001f4a1"),
        ];
        const string header = "Skills";
        var expected = header + "\n- first\n- second: complete\n- \u6280\u80fd\U0001f4a1";
        var budget = (int)ContextRequestBudget.TextTokens(expected);

        var fitted = ContextPlanner.FitCatalog(entries, budget, header, "List skills.");

        Assert.NotNull(fitted);
        Assert.Equal(entries.Select(entry => entry.Name), fitted.Entries.Select(entry => entry.Name));
        Assert.Equal(expected, fitted.Text);
        Assert.Equal(budget, ContextRequestBudget.TextTokens(fitted.Text));
    }

    [Fact]
    public void Catalog_UsesWholeEntriesAndFallsBackToListing()
    {
        ContextPlanner.CatalogEntry[] entries = [new(new string('x', 500), "\n- " + new string('x', 500)), new("short", "\n- short", ": detail")];
        var partial = ContextPlanner.FitCatalog(entries, 8, "Skills", "List skills.");
        Assert.NotNull(partial);
        Assert.Equal("Skills\n- short\nList skills.", partial.Text);
        Assert.Equal("short", Assert.Single(partial.Entries).Name);
        var fallback = ContextPlanner.FitCatalog(entries, 3, "Skills", "List skills.");
        Assert.NotNull(fallback);
        Assert.Equal("List skills.", fallback.Text);
        Assert.Empty(fallback.Entries);
        Assert.Null(ContextPlanner.FitCatalog(entries, 2, "Skills", "List skills."));
    }

    [Fact]
    public void CatalogBudget_FollowsSafeInputAndCapsLargeWindows()
    {
        var provider = new ProviderConfig { Id = "test" };
        var model = new ModelConfig { Id = "test", ContextWindow = 10_000, MaxOutput = 2_000 };
        Assert.Equal(7_500 / 16, ContextPlanner.CatalogTokenBudget(new(provider, model)));
        model.MaxOutput = 10_000;
        Assert.Equal(0, ContextPlanner.CatalogTokenBudget(new(provider, model)));
        model.ContextWindow = 1_000_000;
        Assert.Equal(ContextPlanner.MaxCatalogTokens, ContextPlanner.CatalogTokenBudget(new(provider, model)));
    }

    [Fact]
    public async Task Skills_KeepWorkspaceOverridesSeparateAndRefreshOnSameTimestampEdit()
    {
        var first = Workspace("first");
        var second = Workspace("second");
        var global = Path.Combine(_root, "global-skills");
        AddSkill(global, "shared", "global", "global instructions");
        var localYaml = AddSkill(first.SkillsDir, "shared", "{{memory}} first", "first instructions");
        AddSkill(second.SkillsDir, "shared", "second", "second instructions");
        var config = new ConfigStore(Path.Combine(_root, "config.json"), Path.Combine(_root, "state.json"));
        var registry = new PromptRegistry();
        var skills = new SkillManager(config, registry, global);
        using var prompts = new FilePromptProvider([]);
        var composer = new PromptComposer(prompts, registry);
        skills.Attach(second);
        var firstContext = Render(first, 100);
        var secondContext = Render(second, 100);

        var composed = await Task.WhenAll(composer.ComposeAsync(firstContext), composer.ComposeAsync(secondContext));
        Assert.Contains("- shared: {{memory}} first", composed[0]);
        Assert.Contains("- shared: second", composed[1]);
        Assert.DoesNotContain("private test memory", composed[0]);
        Assert.Contains("first instructions", skills.Load(first, "shared"));
        var exposed = Assert.Single(skills.Discover(first));
        exposed.Manifest.Name = "external-mutation";
        Assert.Equal("shared", Assert.Single(skills.Discover(first)).Name);

        var timestamp = File.GetLastWriteTimeUtc(localYaml);
        File.WriteAllText(localYaml, File.ReadAllText(localYaml).Replace("first", "third", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(localYaml, timestamp);
        Assert.Contains("- shared: {{memory}} third", await composer.ComposeAsync(firstContext));
        File.Delete(Path.Combine(Path.GetDirectoryName(localYaml)!, "prompt.txt"));
        Assert.Empty(await composer.ComposeAsync(firstContext));
        File.Delete(localYaml);
        Assert.Contains("- shared: global", await composer.ComposeAsync(firstContext));
        skills.SetEnabled("shared", false);
        Assert.Empty(await composer.ComposeAsync(firstContext));
        Assert.Empty(await composer.ComposeAsync(secondContext));
    }

    [Fact]
    public async Task LoadSkill_ListsOverflowInPagesAndKeepsNamedLoading()
    {
        var workspace = Workspace("list");
        for (var i = 0; i < 34; i++)
            AddSkill(workspace.SkillsDir, $"skill-{i:00}", "metadata", $"workflow-{i:00}");
        var config = new ConfigStore(Path.Combine(_root, "config.json"), Path.Combine(_root, "state.json"));
        var registry = new PromptRegistry();
        var skills = new SkillManager(config, registry, Path.Combine(_root, "global-skills"));
        using var prompts = new FilePromptProvider([]);
        var tool = new LoadSkillTool(prompts, skills);
        var context = new ToolContext { Workspace = workspace, Events = new EventBus(), Agent = config.Config.Agent };
        var catalog = await new PromptComposer(prompts, registry).ComposeAsync(Render(workspace, 15));
        Assert.Equal("Call load_skill without a name to list skills.", catalog);
        var first = JsonNode.Parse((await tool.ExecuteAsync(new(), context, CancellationToken.None)).Output)!;
        Assert.Equal(32, first["skills"]!.AsArray().Count);
        var second = JsonNode.Parse((await tool.ExecuteAsync(new() { ["offset"] = first["nextOffset"]!.GetValue<int>() },
            context, CancellationToken.None)).Output)!;
        Assert.Equal(new[] { "skill-32", "skill-33" }, second["skills"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Null(second["nextOffset"]);
        Assert.False((await tool.ExecuteAsync(new() { ["offset"] = -1 }, context, CancellationToken.None)).Success);
        Assert.Contains("workflow-33", (await tool.ExecuteAsync(new() { ["name"] = "skill-33" },
            context, CancellationToken.None)).Output);
    }

    private WorkspaceInfo Workspace(string name) => new()
    {
        Root = Directory.CreateDirectory(Path.Combine(_root, name)).FullName,
        ProjectKinds = [],
        ProjectStateDirectory = Path.Combine(_root, "state", name),
    };

    private static PromptRenderContext Render(WorkspaceInfo workspace, int budget) => new()
    {
        Variables = new Dictionary<string, string> { ["memory"] = "private test memory", ["tool"] = "load_skill" },
        Workspace = workspace,
        WorkspaceRoot = workspace.Root,
        CatalogTokenBudget = budget,
    };

    private static string AddSkill(string root, string name, string description, string body)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var file = Path.Combine(directory, "skill.yaml");
        File.WriteAllText(file, $"name: {name}\ndescription: '{description}'\n");
        File.WriteAllText(Path.Combine(directory, "prompt.txt"), body);
        return file;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
