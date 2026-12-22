using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Browser;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Tools.Builtin;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class BrowserTests
{
    [Fact]
    public async Task Bridge_CorrelatesConcurrentReplies_AndRejectsForeignOrExpiredReplies()
    {
        var requests = new List<JsonObject>();
        using var bridge = new DesktopBrowserBridge((name, data) => { if (name == "browser.request") requests.Add(data); return Task.CompletedTask; }) { Enabled = true };
        using var other = new DesktopBrowserBridge((_, _) => Task.CompletedTask) { Enabled = true };
        var a = bridge.ExecuteAsync("a", "first", new JsonObject { ["action"] = "snapshot" }, CancellationToken.None);
        var b = bridge.ExecuteAsync("b", "second", new JsonObject { ["action"] = "click" }, CancellationToken.None);
        var aid = requests[0]["requestId"]!.GetValue<string>();
        var bid = requests[1]["requestId"]!.GetValue<string>();
        Assert.False(other.Complete(aid, new JsonObject()));
        Assert.True(bridge.Complete(bid, new JsonObject { ["value"] = "b" }));
        Assert.False(a.IsCompleted);
        Assert.True(bridge.Complete(aid, new JsonObject { ["value"] = "a" }));
        Assert.Equal("a", (await a)["value"]!.GetValue<string>());
        Assert.Equal("b", (await b)["value"]!.GetValue<string>());
        Assert.False(bridge.Complete(aid, new JsonObject()));
    }

    [Theory]
    [InlineData("open", null, true)]
    [InlineData("open", "panel", true)]
    [InlineData("open", "window", true)]
    [InlineData("open", "popup", false)]
    [InlineData("navigate", "window", false)]
    public async Task Tool_ValidatesPresentation_AndForwardsItThroughDesktopBridge(string action, string? host, bool succeeds)
    {
        using var prompts = new FilePromptProvider();
        JsonObject? request = null;
        using var bridge = new DesktopBrowserBridge((name, payload) =>
        {
            if (name == "browser.request") request = payload;
            return Task.CompletedTask;
        }) { Enabled = true };
        var args = new JsonObject { ["action"] = action };
        if (host is not null) args["presentation"] = host;
        var tool = new BrowserTool(prompts, bridge);
        var result = tool.ExecuteAsync(args, new ToolContext
        {
            Workspace = new WorkspaceManager().Detect(Directory.GetCurrentDirectory()),
            SessionId = "presentation", Events = new EventBus(), Agent = new AgentConfig(),
        }, CancellationToken.None);
        if (succeeds)
        {
            Assert.NotNull(request);
            Assert.Equal("presentation", request["sessionId"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(args, request["command"]));
            Assert.True(bridge.Complete(request["requestId"]!.GetValue<string>(), new JsonObject { ["tab_id"] = "tab" }));
        }
        else Assert.Null(request);
        Assert.Equal(succeeds, (await result).Success);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tool_ValidatesAutoClose_AndForwardsItThroughDesktopBridge(bool autoClose)
    {
        using var prompts = new FilePromptProvider();
        JsonObject? request = null;
        using var bridge = new DesktopBrowserBridge((name, payload) =>
        {
            if (name == "browser.request") request = payload;
            return Task.CompletedTask;
        }) { Enabled = true };
        var args = new JsonObject
        {
            ["action"] = "open", ["presentation"] = "window", ["url"] = "https://example.com",
            ["auto_close"] = autoClose,
        };
        var context = new ToolContext
        {
            Workspace = new WorkspaceManager().Detect(Directory.GetCurrentDirectory()),
            SessionId = "auto-close", Events = new EventBus(), Agent = new AgentConfig(),
        };
        var tool = new BrowserTool(prompts, bridge);
        var pending = tool.ExecuteAsync(args, context, CancellationToken.None);
        Assert.NotNull(request);
        Assert.Equal(autoClose, request!["command"]!["auto_close"]!.GetValue<bool>());
        Assert.True(bridge.Complete(request["requestId"]!.GetValue<string>(),
            new JsonObject { ["tab_id"] = "tab", ["auto_close"] = autoClose }));
        Assert.True((await pending).Success);

        var invalid = await tool.ExecuteAsync(new JsonObject
        {
            ["action"] = "open", ["presentation"] = "window", ["auto_close"] = "yes",
        }, context, CancellationToken.None);
        Assert.False(invalid.Success);
        Assert.Contains("auto_close must be a boolean", invalid.Output);
    }

    [Fact]
    public async Task Bridge_CancelsTimesOutAndDisconnects_WithoutReplayingActions()
    {
        var events = new List<string>();
        using var bridge = new DesktopBrowserBridge((name, _) => { events.Add(name); return Task.CompletedTask; }, TimeSpan.FromMilliseconds(20)) { Enabled = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.ExecuteAsync("a", "s", new JsonObject(), CancellationToken.None));
        Assert.Equal(1, events.Count(name => name == "browser.request"));
        Assert.Contains("browser.cancel", events);
        using var cancellation = new CancellationTokenSource();
        var pending = bridge.ExecuteAsync("a", "s", new JsonObject(), cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var disconnected = bridge.ExecuteAsync("a", "s", new JsonObject(), CancellationToken.None);
        bridge.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => disconnected);
    }

    [Fact]
    public async Task Tool_UsesStorageScopeAcrossWorktrees_AndPreservesScreenshotAndValidJson()
    {
        using var prompts = new FilePromptProvider();
        var workspace = new WorkspaceManager().Detect(Directory.GetCurrentDirectory());
        var storage = new WorkspaceManager().Detect(Path.GetTempPath());
        var bridge = new StubBridge();
        var tool = new BrowserTool(prompts, bridge);
        var result = await tool.ExecuteAsync(new JsonObject { ["action"] = "screenshot" }, new ToolContext
        {
            Workspace = workspace, SessionWorkspace = storage, SessionId = "session", Events = new EventBus(), Agent = new AgentConfig(), MaxOutputChars = 1200,
        }, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal(BrowserTool.Scope(storage.Root, "session"), bridge.Scope);
        Assert.NotEqual(bridge.Scope, BrowserTool.Scope(storage.Root, "other"));
        Assert.NotNull(JsonNode.Parse(result.Output));
        Assert.Single(result.Images!);
        Assert.DoesNotContain("base64", result.Output);
        foreach (var blocked in new[] { "click", "right_click", "double_click", "drag", "fill", "select_option", "evaluate", "download" })
        {
            var denied = await tool.ExecuteAsync(new JsonObject { ["action"] = blocked }, new ToolContext
            {
                Workspace = workspace, SessionId = "session", Events = new EventBus(), Agent = new AgentConfig { Mode = "readonly" },
            }, CancellationToken.None);
            Assert.False(denied.Success);
        }
        foreach (var allowedRead in new[] { "console", "network", "downloads" })
        {
            var allowed = await tool.ExecuteAsync(new JsonObject { ["action"] = allowedRead }, new ToolContext
            {
                Workspace = workspace, SessionId = "session", Events = new EventBus(), Agent = new AgentConfig { Mode = "readonly" },
            }, CancellationToken.None);
            Assert.True(allowed.Success);
        }
    }

    [Theory]
    [InlineData("open")]
    [InlineData("tabs")]
    [InlineData("select")]
    [InlineData("navigate")]
    [InlineData("snapshot")]
    [InlineData("fill")]
    [InlineData("type")]
    [InlineData("scroll")]
    [InlineData("drag")]
    [InlineData("screenshot")]
    public async Task BrowserActionsStayOnTheConversationBridge(string action)
    {
        using var prompts = new FilePromptProvider();
        var bridge = new StubBridge();
        var tool = new BrowserTool(prompts, bridge);
        var workspace = new WorkspaceManager().Detect(Directory.GetCurrentDirectory());
        const string text = "  中文 Ω 🙂\nLine two  ";
        var command = new JsonObject { ["action"] = action, ["tab_id"] = "tab", ["text"] = text };
        var result = await tool.ExecuteAsync(command, new ToolContext
        {
            Workspace = workspace, SessionId = "user-session", Events = new EventBus(), Agent = new AgentConfig(),
        }, default);

        Assert.True(result.Success);
        var forwarded = Assert.Single(bridge.Commands);
        Assert.Same(command, forwarded);
        Assert.Equal(text, forwarded["text"]!.GetValue<string>());
        Assert.Equal(BrowserTool.Scope(workspace.Root, "user-session"), bridge.Scope);
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("readonly")]
    public async Task BrowserTypeIsBlockedBeforeBridgeInReadOnlyModes(string mode)
    {
        using var prompts = new FilePromptProvider();
        var bridge = new StubBridge();
        var tool = new BrowserTool(prompts, bridge);
        var command = new JsonObject { ["action"] = "type", ["text"] = "new text" };
        var result = await tool.ExecuteAsync(command, new ToolContext
        {
            Workspace = new WorkspaceInfo { Root = Directory.GetCurrentDirectory(), ProjectKinds = [] },
            SessionId = "user-session", Events = new EventBus(), Agent = new AgentConfig { Mode = mode },
        }, default);

        Assert.False(result.Success);
        Assert.Contains("disabled in plan/read-only mode", result.Output);
        Assert.Empty(bridge.Commands);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("disconnected")]
    [InlineData("browser error")]
    public async Task BrowserFailureDoesNotRetryOrSuggestNativeInput(string reason)
    {
        using var prompts = new FilePromptProvider();
        var requests = new List<string>();
        var workspace = new WorkspaceManager().Detect(Directory.GetCurrentDirectory());
        DesktopBrowserBridge? bridge = null;
        using var transport = bridge = new DesktopBrowserBridge((name, data) =>
        {
            if (name != "browser.request") return Task.CompletedTask;
            requests.Add(name);
            if (reason == "disconnected") throw new IOException("Desktop browser disconnected.");
            bridge!.Complete(data["requestId"]!.GetValue<string>(), new JsonObject { ["error"] = "Browser tab closed." });
            return Task.CompletedTask;
        }) { Enabled = reason != "unavailable" };
        var tool = new BrowserTool(prompts, transport);
        var result = await tool.ExecuteAsync(new JsonObject { ["action"] = "screenshot" }, new ToolContext
        {
            Workspace = workspace, SessionId = "user-session", Events = new EventBus(), Agent = new AgentConfig(),
        }, default);

        Assert.False(result.Success);
        Assert.Contains(UiToolRouting.NoBrowserFallback, result.Output);
        Assert.Equal(reason == "unavailable" ? 0 : 1, requests.Count);
    }

    [Fact]
    public void BrowserAvailabilityAndRoutingKeepAuthorizedDesktopToolsAvailable()
    {
        using var prompts = new FilePromptProvider([Path.Combine(AppContext.BaseDirectory, "prompts")]);
        using var bridge = new DesktopBrowserBridge((_, _) => Task.CompletedTask) { Enabled = true };
        var browser = new BrowserTool(prompts, bridge);
        var desktop = new CaptureScreenTool(prompts);
        ITool[] registered = [browser, desktop];
        var workspace = new WorkspaceInfo { Root = Directory.GetCurrentDirectory(), ProjectKinds = [] };
        var model = new ModelInfo(new ProviderConfig { Id = "test" }, new ModelConfig { Id = "test", Capabilities = new() { Vision = true } });
        IReadOnlyList<ITool> Available(bool online = true, string session = "session") =>
            Agent.FilterActiveTools(registered, new AgentConfig(), workspace, model, online, session);

        Assert.Contains(browser, Available());
        Assert.Contains("navigation, tabs, forms, and screenshot verification", UiToolRouting.AppendInstructions("base", Available()));
        Assert.NotNull(browser.ParameterSchema["properties"]!["auto_close"]);
        Assert.Contains("auto_close", browser.Description);
        Assert.Contains("presentation=panel (the default)", browser.Description);
        Assert.Contains("presentation=window", browser.Description);
        Assert.Contains("follow explicit user choice", browser.Description);
        Assert.StartsWith(prompts.Get("tool/browser"), browser.Description);
        Assert.Contains(UiToolRouting.NoBrowserFallback, browser.Description);
        Assert.Contains(UiToolRouting.DesktopOnly, desktop.Description);
        Assert.Same(desktop, Assert.Single(Available(online: false)));
        Assert.Same(desktop, Assert.Single(Available(session: "")));

        bridge.Dispose();
        var available = Available();
        Assert.Same(desktop, Assert.Single(available));
        var prompt = UiToolRouting.AppendInstructions("base", available);
        Assert.Contains("browser is unavailable", prompt);
        Assert.Contains(UiToolRouting.NoBrowserFallback, prompt);
        Assert.Contains("explicitly authorized", prompt);
    }

    private sealed class StubBridge : IBrowserBridge
    {
        public string? Scope { get; private set; }
        public List<JsonObject> Commands { get; } = [];
        public Task<JsonObject> ExecuteAsync(string scope, string sessionId, JsonObject command, CancellationToken ct)
        {
            Scope = scope;
            Commands.Add(command);
            return Task.FromResult(new JsonObject { ["snapshot_id"] = "snapshot", ["text"] = new string('x', 5000),
                ["elements"] = new JsonArray("button"), ["image"] = new JsonObject { ["data"] = "AQID" } });
        }
    }
}
