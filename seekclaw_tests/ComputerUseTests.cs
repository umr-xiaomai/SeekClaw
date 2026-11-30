using System.Diagnostics;
using System.Text.Json.Nodes;
using SeekClaw.Runtime;
using SeekClaw.Runtime.ComputerUse;
using SeekClaw.Runtime.ComputerUse.Abstractions;
using SeekClaw.Runtime.ComputerUse.Drivers.Windows;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;
using Xunit;

namespace SeekClaw.Tests;

public sealed class ComputerUseTests : IAsyncDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"seekclaw_cu_test_{Guid.NewGuid():N}");

    public ComputerUseTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public ValueTask DisposeAsync()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
        return ValueTask.CompletedTask;
    }

    [Fact]
    public void DefaultConfig_ComputerUseIsDisabled()
    {
        var config = new SeekClawConfig();
        Assert.NotNull(config.ComputerUse);
        Assert.False(config.ComputerUse.Enabled);
        Assert.Equal("auto", config.ComputerUse.Driver);
        Assert.True(config.ComputerUse.RequireConfirmation);
        Assert.Equal(30, config.ComputerUse.MaxStepsPerTurn);
    }

    [Fact]
    public void Runtime_DisabledByDefault_RegistersNoComputerTools()
    {
        var configPath = Path.Combine(_tempDir, "config_disabled.json");
        var statePath = Path.Combine(_tempDir, "state_disabled.json");
        var store = new ConfigStore(configPath, statePath);
        store.Config.ComputerUse.Enabled = false;

        using var runtime = SeekClawRuntime.Create(_tempDir, store);

        Assert.Null(runtime.Tools.Resolve("computer"));
        Assert.Null(runtime.Tools.Resolve("computer_inspect"));
    }

    [Fact]
    public void Runtime_Enabled_RegistersComputerTools()
    {
        var configPath = Path.Combine(_tempDir, "config_enabled.json");
        var statePath = Path.Combine(_tempDir, "state_enabled.json");
        var store = new ConfigStore(configPath, statePath);
        store.Config.ComputerUse.Enabled = true;
        store.Config.ComputerUse.Driver = "vision";

        using var runtime = SeekClawRuntime.Create(_tempDir, store);

        Assert.NotNull(runtime.Tools.Resolve("computer"));
        Assert.NotNull(runtime.Tools.Resolve("computer_inspect"));
    }

    [Fact]
    public async Task ExtensionManager_CanDisableAndReEnableComputerUseAtRuntime()
    {
        var configPath = Path.Combine(_tempDir, "config_toggle.json");
        var statePath = Path.Combine(_tempDir, "state_toggle.json");
        var store = new ConfigStore(configPath, statePath);
        store.Config.ComputerUse.Enabled = true;
        store.Config.ComputerUse.Driver = "vision";

        using var runtime = SeekClawRuntime.Create(_tempDir, store);
        Assert.NotNull(runtime.Tools.Resolve("computer"));
        Assert.NotNull(runtime.Tools.Resolve("computer_inspect"));

        store.Config.ComputerUse.Enabled = false;
        await runtime.Extensions.DisposeAsync();
        Assert.Null(runtime.Tools.Resolve("computer"));
        Assert.Null(runtime.Tools.Resolve("computer_inspect"));

        store.Config.ComputerUse.Enabled = true;
        runtime.Extensions.InitializeAll(runtime);
        Assert.NotNull(runtime.Tools.Resolve("computer"));
        Assert.NotNull(runtime.Tools.Resolve("computer_inspect"));
    }


    [Fact]
    public void ComputerDriverFactory_ResolvesRequestedDriverOrFallback()
    {
        var visionDriver = ComputerDriverFactory.CreateDriver(new ComputerUseConfig { Driver = "vision" });
        Assert.NotNull(visionDriver);
        Assert.Equal("UniversalVision", visionDriver.PlatformName);

        var autoDriver = ComputerDriverFactory.CreateDriver(new ComputerUseConfig { Driver = "auto" });
        Assert.NotNull(autoDriver);
        Assert.NotEmpty(autoDriver.PlatformName);
    }

    [Fact]
    public async Task DriverFaultSandbox_CatchesAllExceptions_WithoutThrowing()
    {
        var failingDriver = new MockFaultyDriver();
        var sandboxed = new DriverFaultSandbox(failingDriver, maxConsecutiveFailures: 3);

        // 1. Inspect UI should return failed result, never throw
        var inspectResult = await sandboxed.GetVisualElementsAsync(CancellationToken.None);
        Assert.False(inspectResult.Success);
        Assert.NotNull(inspectResult.Error);
        Assert.Contains("Simulated hardware failure", inspectResult.Error);

        // 2. Click should return failed ActionResult, never throw
        var clickResult = await sandboxed.ClickAsync(100, 200, MouseButton.Left, 1, CancellationToken.None);
        Assert.False(clickResult.Success);
        Assert.Contains("Simulated driver crash", clickResult.Message);

        // 3. CaptureScreen should safely return null
        var capture = await sandboxed.CaptureScreenAsync(0, CancellationToken.None);
        Assert.Null(capture);

        // Verify circuit breaker tripped after 3 failures
        Assert.True(sandboxed.IsCircuitTripped);
        Assert.Equal(3, sandboxed.ConsecutiveFailures);

        // Subsequent call is blocked by circuit breaker
        var blockedResult = await sandboxed.ClickAsync(50, 50, MouseButton.Left, 1, CancellationToken.None);
        Assert.False(blockedResult.Success);
        Assert.Contains("circuit breaker", blockedResult.Message, StringComparison.OrdinalIgnoreCase);

        // Reset circuit
        sandboxed.ResetCircuit();
        Assert.False(sandboxed.IsCircuitTripped);
    }

    [Fact]
    public async Task ComputerTool_ValidatesActionParameters()
    {
        var prompts = new MockPromptProvider();
        var driver = new MockWorkingDriver();
        var tool = new ComputerTool(prompts, driver, new ComputerUseConfig());
        var context = CreateToolContext();

        // Missing action
        var res1 = await tool.ExecuteAsync(new JsonObject(), context, CancellationToken.None);
        Assert.False(res1.Success);
        Assert.Contains("action", res1.Output, StringComparison.OrdinalIgnoreCase);

        // Missing coordinate for click
        var res2 = await tool.ExecuteAsync(new JsonObject { ["action"] = "left_click" }, context, CancellationToken.None);
        Assert.False(res2.Success);
        Assert.Contains("coordinate", res2.Output, StringComparison.OrdinalIgnoreCase);

        // Valid click with coordinate array
        var res3 = await tool.ExecuteAsync(new JsonObject
        {
            ["action"] = "left_click",
            ["coordinate"] = new JsonArray { 150, 250 },
            ["auto_screenshot"] = false
        }, context, CancellationToken.None);

        Assert.True(res3.Success);
        Assert.Equal(150, driver.LastClickX);
        Assert.Equal(250, driver.LastClickY);
    }

    [Fact]
    public async Task ComputerTool_DragMapsBothEndpointsAndRefreshesTheFrame()
    {
        var metrics = new ScreenMetrics(1600, 1200, 800, 600, 2, -1600, -1200);
        var driver = new MockWorkingDriver
        {
            SupportsForegroundIdentity = true, ForegroundIdentity = "window",
            SupportsLiveCaptureGeometry = true, LiveGeometry = metrics,
            NextCapture = new ScreenCapture([1], 800, 600, PhysicalWidth: 1600, PhysicalHeight: 1200,
                ScaleFactor: 2, OriginX: -1600, OriginY: -1200),
        };
        await using var sandbox = new DriverFaultSandbox(driver);
        var tool = new ComputerTool(new MockPromptProvider(), sandbox, new() { ActionDelayMs = 0 });
        var context = CreateToolContext();
        var capture = await tool.ExecuteAsync(new() { ["action"] = "screenshot" }, context, default);
        var id = capture.StructuredContent!["screenshot"]!["observation_id"]!.GetValue<string>();
        var drag = Drag(100, 150, 400, 300);
        drag["observation_id"] = id;
        drag["coordinate_space"] = "screenshot";
        drag["auto_screenshot"] = true;

        var result = await tool.ExecuteAsync(drag, context, default);

        Assert.True(result.Success, result.Output);
        Assert.Equal(new DesktopDragRequest((-1400, -900), (-800, -600), "window", metrics), Assert.Single(driver.Drags));
        Assert.Single(result.Images!);
        Assert.NotEqual(id, result.StructuredContent!["screenshot"]!["observation_id"]!.GetValue<string>());
        Assert.False((await tool.ExecuteAsync(drag, context, default)).Success);
        Assert.Single(driver.Drags);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("geometry")]
    [InlineData("foreground")]
    [InlineData("destination_outside")]
    [InlineData("destination_missing")]
    [InlineData("start_outside")]
    public async Task ComputerTool_RejectsInvalidDragBeforeDesktopInput(string invalid)
    {
        var driver = new MockWorkingDriver
        {
            SupportsForegroundIdentity = true, ForegroundIdentity = "window",
            SupportsLiveCaptureGeometry = true, LiveGeometry = ScreenMetrics.Default,
        };
        var tool = new ComputerTool(new MockPromptProvider(), driver, new() { ActionDelayMs = 0 });
        var context = CreateToolContext();
        var capture = await tool.ExecuteAsync(new() { ["action"] = "screenshot" }, context, default);
        var drag = Drag(10, 20, 30, 40);
        drag["observation_id"] = capture.StructuredContent!["screenshot"]!["observation_id"]!.GetValue<string>();
        drag["coordinate_space"] = "screenshot";
        switch (invalid)
        {
            case "foreign": context = CreateToolContext("other-session"); break;
            case "geometry": driver.LiveGeometry = ScreenMetrics.Default with { PhysicalWidth = 2048 }; break;
            case "foreground": driver.ForegroundIdentity = "other-window"; break;
            case "destination_outside": drag["to_coordinate"] = new JsonArray(1920, 40); break;
            case "destination_missing": drag.Remove("to_coordinate"); break;
            case "start_outside": drag["coordinate"] = new JsonArray(-1, 0); break;
        }
        Assert.False((await tool.ExecuteAsync(drag, context, default)).Success);
        Assert.Empty(driver.Drags);
    }

    [Fact]
    public async Task ComputerTool_AbsoluteDragDoesNotClampSecondaryDisplayAndUnsupportedDriverDoesNotFallBack()
    {
        var driver = new MockWorkingDriver();
        using var prompts = new FilePromptProvider([]);
        var tool = new ComputerTool(prompts, driver, new() { ActionDelayMs = 0 });
        var inspect = new ComputerInspectTool(prompts, driver);
        Assert.StartsWith("Native desktop operations:", tool.Description);
        Assert.StartsWith("Inspect the foreground desktop window", inspect.Description);

        var toolPrompts = Directory.CreateDirectory(Path.Combine(_tempDir, "tool")).FullName;
        File.WriteAllText(Path.Combine(toolPrompts, "computer.txt"), "Custom desktop operations.");
        File.WriteAllText(Path.Combine(toolPrompts, "computer_inspect.txt"), "Custom desktop inspection.");
        prompts.SetWorkspaceRoot(_tempDir);
        Assert.StartsWith("Custom desktop operations.", tool.Description);
        Assert.StartsWith("Custom desktop inspection.", inspect.Description);
        Assert.Contains(UiToolRouting.DesktopOnly, tool.Description);
        Assert.Contains(UiToolRouting.DesktopOnly, inspect.Description);
        Assert.Contains("For drag", tool.Description);

        var drag = Drag(-400, 120, -50, 180);
        drag["coordinate_space"] = "screen";
        Assert.True((await tool.ExecuteAsync(drag, CreateToolContext(), default)).Success);
        Assert.Equal(new DesktopDragRequest((-400, 120), (-50, 180)), Assert.Single(driver.Drags));
        Assert.Contains("drag", tool.ParameterSchema["properties"]!["action"]!["description"]!.GetValue<string>());

        driver.SupportsDrag = false;
        Assert.DoesNotContain("For drag", tool.Description);
        Assert.DoesNotContain("drag", tool.ParameterSchema["properties"]!["action"]!["description"]!.GetValue<string>());
        Assert.False((await tool.ExecuteAsync(drag, CreateToolContext(), default)).Success);
        Assert.Single(driver.Drags);
        Assert.Equal(0, driver.Clicks);
    }

    [Fact]
    public async Task ComputerTool_DispatchesExistingDesktopInputAtTheNormalEntry()
    {
        var driver = new MockWorkingDriver();
        var tool = new ComputerTool(new MockPromptProvider(), driver, new() { ActionDelayMs = 0 });
        var context = CreateToolContext();
        foreach (var args in new JsonObject[]
        {
            new() { ["action"] = "left_click", ["coordinate"] = new JsonArray(80, 20) },
            new() { ["action"] = "type", ["text"] = "Example" },
            new() { ["action"] = "key", ["text"] = "Ctrl+A" },
            new() { ["action"] = "scroll", ["coordinate"] = new JsonArray(-80, 20), ["coordinate_space"] = "screen", ["delta_y"] = -120 },
        })
            Assert.True((await tool.ExecuteAsync(args, context, default)).Success);
        Assert.Equal(1, driver.Clicks);
        Assert.Equal("Example", driver.TypedText);
        Assert.Equal("Ctrl+A", driver.SentKey);
        Assert.Equal((-80, 20, 0, -120), driver.LastScroll);
    }

    private static JsonObject Drag(int x, int y, int toX, int toY) => new()
    {
        ["action"] = "drag", ["coordinate"] = new JsonArray(x, y), ["to_coordinate"] = new JsonArray(toX, toY),
    };

    [Fact]
    public async Task ComputerInspectTool_ReturnsFormattedHierarchy()
    {
        var prompts = new MockPromptProvider();
        var driver = new MockWorkingDriver();
        var tool = new ComputerInspectTool(prompts, driver);
        var context = CreateToolContext();

        var res = await tool.ExecuteAsync(new JsonObject { ["take_screenshot"] = false }, context, CancellationToken.None);
        Assert.True(res.Success);
        Assert.Contains("Mock Active Window", res.Output);
        Assert.Contains("SubmitButton", res.Output);
    }

    [Fact]
    public async Task ComputerTool_HandlesWindowActions()
    {
        var prompts = new MockPromptProvider();
        var driver = new MockWorkingDriver();
        var tool = new ComputerTool(prompts, driver, new ComputerUseConfig());
        var context = CreateToolContext();

        // List windows
        var listRes = await tool.ExecuteAsync(new JsonObject
        {
            ["action"] = "list_windows"
        }, context, CancellationToken.None);
        Assert.True(listRes.Success);
        Assert.Contains("Mock Active Window", listRes.Output);

        // Focus window
        var focusRes = await tool.ExecuteAsync(new JsonObject
        {
            ["action"] = "focus_window",
            ["text"] = "Mock Active Window"
        }, context, CancellationToken.None);
        Assert.True(focusRes.Success);
        Assert.Contains("Focused window", focusRes.Output);
    }

    [Fact]
    public void ExtensionManager_DiscoversAndManagesExtensions()
    {
        var manager = SeekClaw.Runtime.Extensions.ExtensionManager.CreateDefault();
        Assert.NotNull(manager);
        
        var ext = manager.Get("computer_use");
        Assert.NotNull(ext);
        Assert.Equal("computer_use", ext.Id);
    }

    [Fact]
    public void CompositeLinuxInputController_ProbeInitializesSafely()
    {
        var controller = new SeekClaw.Runtime.ComputerUse.Drivers.Linux.CompositeLinuxInputController();
        controller.Probe();
        Assert.NotEqual(SeekClaw.Runtime.ComputerUse.Drivers.Linux.LinuxInputBackend.Unknown, controller.DetectedBackend);
    }

    [Fact]
    public void ScreenCoordinateTransformer_ScalesDownsampledImage_ToPhysicalPixels()
    {
        // Screen is 3072x1920 (175% scaling on high-DPI display)
        var metrics = new ScreenMetrics(
            PhysicalWidth: 3072,
            PhysicalHeight: 1920,
            LogicalWidth: 1755,
            LogicalHeight: 1097,
            ScaleFactor: 1.75);

        // Screenshot was downsampled by 50% for vision token optimization (1536x960)
        var capture = new ScreenCapture(
            Bytes: [0x01],
            Width: 1536,
            Height: 960,
            Format: "image/png",
            PhysicalWidth: 3072,
            PhysicalHeight: 1920,
            ScaleFactor: 1.75);

        // AI model identifies button at (768, 480) in the 1536x960 image
        var (physX, physY) = ScreenCoordinateTransformer.ToPhysicalCoordinates(768, 480, capture, metrics);

        // Expect exact 2x upscale to physical screen coordinate (1536, 960)
        Assert.Equal(1536, physX);
        Assert.Equal(960, physY);
    }

    [Fact]
    public void ScreenCoordinateTransformer_ClampsOutOfBoundsCoordinates()
    {
        var metrics = new ScreenMetrics(3072, 1920, 1755, 1097, 1.75);
        var capture = new ScreenCapture([0x01], 3072, 1920, "image/png", 3072, 1920, 1.75);

        var (negX, negY) = ScreenCoordinateTransformer.ToPhysicalCoordinates(-50, -100, capture, metrics);
        Assert.Equal(0, negX);
        Assert.Equal(0, negY);

        var (overX, overY) = ScreenCoordinateTransformer.ToPhysicalCoordinates(4000, 3000, capture, metrics);
        Assert.Equal(3071, overX);
        Assert.Equal(1919, overY);
    }

    [Fact]
    public async Task ComputerTool_MapsDownsampledCoordinates_ToPhysicalClick()
    {
        var prompts = new MockPromptProvider();
        var driver = new MockWorkingDriver();

        // 3072x1920 physical, 1536x960 capture (e.g. 50% downsampled)
        driver.NextCapture = new ScreenCapture(
            Bytes: [0x01],
            Width: 1536,
            Height: 960,
            Format: "image/png",
            PhysicalWidth: 3072,
            PhysicalHeight: 1920,
            ScaleFactor: 1.75);

        var tool = new ComputerTool(prompts, driver, new ComputerUseConfig());
        var context = CreateToolContext();
        var screenshot = await tool.ExecuteAsync(new JsonObject { ["action"] = "screenshot" }, context, CancellationToken.None);
        Assert.True(screenshot.Success);

        var res = await tool.ExecuteAsync(new JsonObject
        {
            ["action"] = "left_click",
            ["coordinate"] = new JsonArray { 768, 480 }
        }, context, CancellationToken.None);

        Assert.True(res.Success);
        // Transformed from 768, 480 to 1536, 960
        Assert.Equal(1536, driver.LastClickX);
        Assert.Equal(960, driver.LastClickY);
    }

    [Fact]
    public async Task InspectScreenshot_UsesConversationGeometryAndRejectsForeignOrSupersededIds()
    {
        var prompts = new MockPromptProvider();
        var driver = new MockWorkingDriver { NextCapture = new([1], 100, 100, PhysicalWidth: 200,
            PhysicalHeight: 300, OriginX: -200, OriginY: 50) };
        var inspect = new ComputerInspectTool(prompts, driver);
        var tool = new ComputerTool(prompts, driver, new() { ActionDelayMs = 0 });
        var owner = CreateToolContext();
        var other = CreateToolContext("conversation-b");
        var observed = await inspect.ExecuteAsync(new() { ["take_screenshot"] = true }, owner, default);
        var id = observed.StructuredContent?["observation_id"]?.GetValue<string>();
        Assert.NotNull(id);
        Assert.Single(observed.Images!);
        Assert.Equal(-200, observed.StructuredContent?["screen_origin_x"]?.GetValue<int>());
        Assert.False((await tool.ExecuteAsync(Click(10, 20, id), other, default)).Success);
        Assert.False((await tool.ExecuteAsync(Click(100, 0, id), owner, default)).Success);
        Assert.Equal(0, driver.Clicks);

        Assert.True((await tool.ExecuteAsync(Click(10, 20, id), owner, default)).Success);
        Assert.Equal((-180, 110), (driver.LastClickX, driver.LastClickY));
        Assert.True((await tool.ExecuteAsync(Click(10, 20), other, default)).Success);
        Assert.Equal((10, 20), (driver.LastClickX, driver.LastClickY));
        Assert.False((await tool.ExecuteAsync(Click(10, 20), owner, default)).Success);

        var screenPoint = Click(-10, 20);
        screenPoint["coordinate_space"] = "screen";
        Assert.True((await tool.ExecuteAsync(screenPoint, owner, default)).Success);
        Assert.Equal((-10, 20), (driver.LastClickX, driver.LastClickY));
        Assert.False((await tool.ExecuteAsync(Click(10, 20, id), owner, default)).Success);
    }

    [Fact]
    public async Task CaptureFailure_InvalidatesReference_AndDoesNotHideSuccessfulInput()
    {
        var driver = new MockWorkingDriver();
        var tool = new ComputerTool(new MockPromptProvider(), driver, new() { ActionDelayMs = 0 });
        var context = CreateToolContext();
        var capture = new JsonObject { ["action"] = "screenshot" };
        Assert.True((await tool.ExecuteAsync(capture, context, default)).Success);
        driver.NextCapture = null;
        var failed = await tool.ExecuteAsync(capture, context, default);
        Assert.False(failed.Success);
        Assert.Null(failed.Images);
        Assert.NotNull(failed.StructuredContent?["screenshot_error"]);
        Assert.False((await tool.ExecuteAsync(Click(10, 20), context, default)).Success);
        Assert.Equal(0, driver.Clicks);

        var click = Click(10, 20);
        click["coordinate_space"] = "screen";
        click["auto_screenshot"] = true;
        var result = await tool.ExecuteAsync(click, context, default);
        Assert.True(result.Success);
        Assert.Contains("Post-action screenshot unavailable", result.Output);
        Assert.Equal(1, driver.Clicks);
    }

    [Fact]
    public async Task ForegroundChanges_DuringOrAfterCapture_RejectStaleActions()
    {
        var driver = new MockWorkingDriver { SupportsForegroundIdentity = true, ForegroundIdentity = "first-hwnd" };
        await using var wrapped = new DriverFaultSandbox(driver);
        var tool = new ComputerTool(new MockPromptProvider(), wrapped, new() { ActionDelayMs = 0 });
        var context = CreateToolContext();
        var capture = new JsonObject { ["action"] = "screenshot" };
        Assert.True((await tool.ExecuteAsync(capture, context, default)).Success);
        driver.ForegroundIdentity = "other-hwnd";
        var action = await tool.ExecuteAsync(Click(10, 20), context, default);
        Assert.False(action.Success);
        Assert.Contains("foreground window changed", action.Output);
        Assert.Equal(0, driver.Clicks);

        driver.CaptureOverride = _ =>
        {
            driver.ForegroundIdentity = "third-hwnd";
            return Task.FromResult(driver.NextCapture);
        };
        Assert.False((await tool.ExecuteAsync(capture, context, default)).Success);
    }

    [Fact]
    public async Task InspectAndInput_SerializeAndCancelQueuedWork()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new MockWorkingDriver();
        driver.CaptureOverride = async ct =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            return driver.NextCapture;
        };
        var prompts = new MockPromptProvider();
        var inspect = new ComputerInspectTool(prompts, driver);
        var tool = new ComputerTool(prompts, driver, new() { ActionDelayMs = 0 });
        var context = CreateToolContext();
        using var cancel = new CancellationTokenSource();
        var observation = inspect.ExecuteAsync(new() { ["take_screenshot"] = true }, context, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = tool.ExecuteAsync(Click(10, 20), context, cancel.Token);
        Assert.False(queued.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(0, driver.Clicks);
        release.SetResult();
        Assert.True((await observation).Success);
        Assert.True((await tool.ExecuteAsync(Click(10, 20), context, default)).Success);
    }

    [Fact]
    public async Task Shutdown_CancelsActiveAndQueuedCallsAndDisposesDriverOnce()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new MockWorkingDriver
        {
            CaptureOverride = async ct =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return null;
            }
        };
        var tool = new ComputerTool(new MockPromptProvider(), driver, new() { ActionDelayMs = 0 });
        var context = CreateToolContext();
        var active = tool.ExecuteAsync(new() { ["action"] = "screenshot" }, context, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = tool.ExecuteAsync(Click(10, 20), context, default);
        var session = ComputerUseSession.For(driver);
        await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.CloseAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.ExecuteAsync(Click(10, 20), context, default));
        Assert.Equal(1, driver.Disposals);
        Assert.Equal(0, driver.Clicks);
    }

    [Fact]
    public void WindowsInput_PartialKeyBatchReleasesOnlyAcceptedPressesEvenOnCancellation()
    {
        WindowsDriver.Win32.INPUT[] batch = Enumerable.Range(1, 6).Select(index =>
            new WindowsDriver.Win32.INPUT { type = (uint)index }).ToArray();
        var sent = new List<uint[]>();
        using var cancellation = new CancellationTokenSource();
        var failure = WindowsDriver.SendBatch(batch, 3, cancellation.Token, inputs =>
        {
            sent.Add(inputs.Select(input => input.type).ToArray());
            cancellation.Cancel();
            return sent.Count == 1 ? 2u : (uint)inputs.Length;
        });
        Assert.Contains("accepted 2 of 6", failure);
        Assert.Equal(new uint[] { 5, 6 }, sent[1]);
        Assert.Throws<OperationCanceledException>(() => WindowsDriver.SendBatch(batch, 3, cancellation.Token,
            _ => throw new InvalidOperationException("Canceled work must not reach SendInput.")));
    }

    [Theory]
    [InlineData(0u, 0u, null)]
    [InlineData(3u, 1u, 4u)]
    public void WindowsInput_PartialUnicodePairCleansUpOnlyUnreleasedUnit(uint accepted, uint cleanupAccepted, uint? release)
    {
        WindowsDriver.Win32.INPUT[] batch = Enumerable.Range(1, 4).Select(index =>
            new WindowsDriver.Win32.INPUT { type = (uint)index }).ToArray();
        var calls = 0;
        var failure = WindowsDriver.SendBatch(batch, 0, default, inputs =>
        {
            if (++calls == 1) return accepted;
            Assert.Equal(release, Assert.Single(inputs).type);
            return cleanupAccepted;
        }, interleavedPairs: true);
        Assert.Contains($"accepted {accepted} of 4", failure);
        Assert.Equal(release.HasValue ? 2 : 1, calls);
    }

    [Fact]
    public async Task UiTreeCoordinates_UseExplicitScreenSpaceEvenWithDownsampledFrame()
    {
        var driver = new MockWorkingDriver { NextCapture = new([1], 960, 540, PhysicalWidth: 1920, PhysicalHeight: 1080) };
        var prompts = new MockPromptProvider();
        var inspection = new ComputerInspectTool(prompts, driver);
        var tool = new ComputerTool(prompts, driver, new() { ActionDelayMs = 0 });
        var context = CreateToolContext();
        var inspected = await inspection.ExecuteAsync(new() { ["take_screenshot"] = true }, context, default);
        Assert.Contains("Center:(140, 215)", inspected.Output);
        var click = Click(140, 215);
        click["coordinate_space"] = "screen";
        Assert.True((await tool.ExecuteAsync(click, context, default)).Success);
        Assert.Equal((140, 215), (driver.LastClickX, driver.LastClickY));
    }

    [Fact]
    public async Task GeometryOrWindowBoundsChange_RejectsBoundInput()
    {
        var driver = new MockWorkingDriver
        {
            SupportsForegroundIdentity = true, ForegroundIdentity = "hwnd:0,0,100,100",
            SupportsLiveCaptureGeometry = true, LiveGeometry = ScreenMetrics.Default
        };
        await using var wrapped = new DriverFaultSandbox(driver);
        var tool = new ComputerTool(new MockPromptProvider(), wrapped, new() { ActionDelayMs = 0 });
        var context = CreateToolContext();
        var screenshot = new JsonObject { ["action"] = "screenshot" };
        var result = await tool.ExecuteAsync(screenshot, context, default);
        var id = result.StructuredContent?["screenshot"]?["observation_id"]?.GetValue<string>();
        Assert.NotNull(id);
        Assert.Equal("bound", result.StructuredContent?["screenshot"]?["geometry_binding"]?.GetValue<string>());

        driver.LiveGeometry = ScreenMetrics.Default with { OriginX = -100 };
        var movedScreen = await tool.ExecuteAsync(Click(10, 20, id), context, default);
        Assert.False(movedScreen.Success);
        Assert.Contains("screen geometry changed", movedScreen.Output);

        driver.LiveGeometry = ScreenMetrics.Default;
        Assert.False((await tool.ExecuteAsync(Click(10, 20, id), context, default)).Success);
        var refreshed = await tool.ExecuteAsync(screenshot, context, default);
        var refreshedId = refreshed.StructuredContent?["screenshot"]?["observation_id"]?.GetValue<string>();
        Assert.NotNull(refreshedId);
        Assert.NotEqual(id, refreshedId);
        Assert.False((await tool.ExecuteAsync(Click(10, 20, id), context, default)).Success);
        driver.ForegroundIdentity = "hwnd:101,0,200,100";
        var movedWindow = await tool.ExecuteAsync(Click(10, 20, refreshedId), context, default);
        Assert.False(movedWindow.Success);
        Assert.Contains("foreground window changed", movedWindow.Output);
        Assert.Equal(0, driver.Clicks);

        driver.CaptureOverride = _ =>
        {
            driver.LiveGeometry = ScreenMetrics.Default with { OriginX = -100 };
            return Task.FromResult(driver.NextCapture);
        };
        Assert.False((await tool.ExecuteAsync(screenshot, context, default)).Success);
    }

    [Theory]
    [InlineData(false, "unsupported", true)]
    [InlineData(true, "unavailable", false)]
    public async Task UnknownForeground_IsReportedAndNeverTreatedAsAValidatedMatch(
        bool supportsForeground, string expectedBinding, bool expectedClick)
    {
        var driver = new MockWorkingDriver { SupportsForegroundIdentity = supportsForeground };
        var tool = new ComputerTool(new MockPromptProvider(), driver, new() { ActionDelayMs = 0 });
        var context = CreateToolContext();
        var screenshot = await tool.ExecuteAsync(new() { ["action"] = "screenshot" }, context, default);
        Assert.True(screenshot.Success);
        var frame = screenshot.StructuredContent?["screenshot"];
        Assert.Equal(expectedBinding, frame?["foreground_binding"]?.GetValue<string>());
        var id = frame?["observation_id"]?.GetValue<string>();
        Assert.NotNull(id);
        Assert.Equal(expectedClick, (await tool.ExecuteAsync(Click(10, 20, id), context, default)).Success);
        Assert.Equal(expectedClick ? 1 : 0, driver.Clicks);
    }

    [Fact]
    public async Task InspectScreenshot_DiscardsHierarchyWhenForegroundChangesBetweenObservations()
    {
        var driver = new MockWorkingDriver { SupportsForegroundIdentity = true, ForegroundIdentity = "first" };
        driver.OnInspect = () => driver.ForegroundIdentity = "second";
        var inspection = new ComputerInspectTool(new MockPromptProvider(), driver);
        var result = await inspection.ExecuteAsync(new() { ["take_screenshot"] = true }, CreateToolContext(), default);
        Assert.True(result.Success);
        Assert.Single(result.Images!);
        Assert.DoesNotContain("SubmitButton", result.Output);
        Assert.Contains("inspected bounds were discarded", result.Output);
    }

    [Fact]
    public async Task SandboxTimeout_DoesNotReleaseNativeInputSlotUntilDriverReturns()
    {
        var deadlineSignaled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDriver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new MockWorkingDriver();
        driver.ClickOverride = async token =>
        {
            if (driver.Clicks == 1)
            {
                using var registration = token.Register(() => deadlineSignaled.TrySetResult());
                await finishDriver.Task;
            }
            return ActionResult.Ok("driver returned");
        };
        await using var sandbox = new DriverFaultSandbox(driver, 5, TimeSpan.FromMilliseconds(50));
        var timedOut = sandbox.ClickAsync(10, 20, MouseButton.Left, 1, default);
        await deadlineSignaled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = sandbox.ClickAsync(10, 20, MouseButton.Left, 1, default);
        Assert.False(timedOut.IsCompleted);
        Assert.False(queued.IsCompleted);
        Assert.Equal(1, driver.Clicks);
        finishDriver.TrySetResult();
        Assert.False((await timedOut.WaitAsync(TimeSpan.FromSeconds(5))).Success);
        Assert.True((await queued.WaitAsync(TimeSpan.FromSeconds(5))).Success);
    }

    [Fact]
    public async Task HelperCancellation_StopsIsolatedChildBeforeReturning()
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 30")
            : new ProcessStartInfo("/bin/sleep", "30");
        info.CreateNoWindow = true;
        info.UseShellExecute = false;
        using var child = ComputerUseProcess.Start(info, default)!;
        using var cancellation = new CancellationTokenSource();
        var waiting = ComputerUseProcess.WaitForExitAsync(child, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(child.HasExited);
    }

    private static JsonObject Click(int x, int y, string? observationId = null)
    {
        var args = new JsonObject { ["action"] = "left_click", ["coordinate"] = new JsonArray { x, y } };
        if (observationId is not null) args["observation_id"] = observationId;
        return args;
    }

    [Fact]
    public async Task WindowsDriver_DpiAwarenessAndScreenMetrics_AreValid()
    {
        if (!OperatingSystem.IsWindows()) return;

        WindowsDriver.EnsureDpiAwareness();
        await using var driver = new WindowsDriver();
        var metrics = driver.GetScreenMetrics();

        Assert.True(metrics.PhysicalWidth > 0);
        Assert.True(metrics.PhysicalHeight > 0);
        Assert.True(metrics.ScaleFactor > 0);
        Assert.True(metrics.LogicalWidth > 0);
        Assert.True(metrics.LogicalHeight > 0);
    }

    private ToolContext CreateToolContext(string sessionId = "conversation-a")
    {
        var bus = new EventBus();
        var ws = new WorkspaceManager().Detect(_tempDir);
        return new ToolContext
        {
            Workspace = ws,
            Events = bus,
            Agent = new AgentConfig(),
            SessionId = sessionId
        };
    }


    private sealed class MockFaultyDriver : IComputerDriver, IScreenCapture, IInputController, IWindowManager, IAccessibilityProvider
    {
        public string PlatformName => "MockFaulty";

        public IScreenCapture ScreenCapture => this;
        public IInputController InputController => this;
        public IWindowManager WindowManager => this;
        public IAccessibilityProvider AccessibilityProvider => this;

        public DriverCapabilities GetCapabilities() =>
            new(true, true, true, true, true, false, PlatformName, "Faulty mock");

        public Task<ScreenCapture?> CaptureScreenAsync(int monitorIndex, CancellationToken ct) =>
            throw new InvalidOperationException("Simulated GDI+ access violation");

        public Task<UiHierarchyResult> GetVisualElementsAsync(CancellationToken ct) =>
            throw new Exception("Simulated hardware failure in accessibility bridge");

        public Task<ActionResult> ClickAsync(int x, int y, MouseButton button, int clickCount, CancellationToken ct) =>
            throw new Exception("Simulated driver crash during mouse input injection");

        public Task<ActionResult> MoveMouseAsync(int x, int y, CancellationToken ct) =>
            throw new Exception("Simulated pointer move error");

        public Task<ActionResult> TypeTextAsync(string text, CancellationToken ct) =>
            throw new Exception("Simulated keyboard buffer overflow");

        public Task<ActionResult> SendKeyAsync(string keyCombo, CancellationToken ct) =>
            throw new Exception("Simulated key hook failure");

        public Task<ActionResult> ScrollAsync(int x, int y, int deltaX, int deltaY, CancellationToken ct) =>
            throw new Exception("Simulated scroll event deadlock");

        public Task<string?> GetActiveWindowTitleAsync(CancellationToken ct) =>
            throw new Exception("Simulated window title error");

        public Task<IReadOnlyList<WindowInfo>> ListWindowsAsync(CancellationToken ct) =>
            throw new Exception("Simulated list windows error");

        public Task<bool> FocusWindowAsync(string titleOrId, CancellationToken ct) =>
            throw new Exception("Simulated focus window error");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MockWorkingDriver : IComputerDriver, IScreenCapture, IInputController, IWindowManager, IAccessibilityProvider
    {
        public string PlatformName => "MockWorking";
        public int LastClickX { get; private set; }
        public int LastClickY { get; private set; }

        public IScreenCapture ScreenCapture => this;
        public IInputController InputController => this;
        public IWindowManager WindowManager => this;
        public IAccessibilityProvider AccessibilityProvider => this;

        public ScreenCapture? LastCapture { get; set; }
        public ScreenCapture? NextCapture { get; set; } = new([0x89, 0x50, 0x4E, 0x47], 1920, 1080);
        public Func<CancellationToken, Task<ScreenCapture?>>? CaptureOverride { get; set; }
        public bool SupportsForegroundIdentity { get; set; }
        public string? ForegroundIdentity { get; set; }
        public bool SupportsLiveCaptureGeometry { get; set; }
        public ScreenMetrics? LiveGeometry { get; set; }
        public Action? OnInspect { get; set; }
        public Func<CancellationToken, Task<ActionResult>>? ClickOverride { get; set; }
        public int Clicks { get; private set; }
        public bool SupportsDrag { get; set; } = true;
        public List<DesktopDragRequest> Drags { get; } = [];
        public string? TypedText { get; private set; }
        public string? SentKey { get; private set; }
        public (int X, int Y, int DeltaX, int DeltaY)? LastScroll { get; private set; }
        public int Disposals { get; private set; }
        public ScreenMetrics Metrics { get; set; } = ScreenMetrics.Default;
        public ScreenMetrics GetScreenMetrics() => Metrics;
        public ScreenMetrics? GetLiveCaptureGeometry() => LiveGeometry;

        public DriverCapabilities GetCapabilities() =>
            new(true, true, true, true, true, false, PlatformName, "Working mock") { CanDrag = SupportsDrag };

        public Task<ScreenCapture?> CaptureScreenAsync(int monitorIndex, CancellationToken ct) =>
            CaptureOverride?.Invoke(ct) ?? Task.FromResult(LastCapture = NextCapture);

        public Task<UiHierarchyResult> GetVisualElementsAsync(CancellationToken ct)
        {
            OnInspect?.Invoke();
            var elements = new List<UiElementInfo>
            {
                new("btn_submit", "SubmitButton", "Button", 100, 200, 80, 30)
            };
            return Task.FromResult(UiHierarchyResult.Ok("Mock Active Window", elements));
        }

        public Task<ActionResult> ClickAsync(int x, int y, MouseButton button, int clickCount, CancellationToken ct)
        {
            Clicks++;
            if (ClickOverride is { } click) return click(ct);
            LastClickX = x;
            LastClickY = y;
            return Task.FromResult(ActionResult.Ok($"Clicked at ({x}, {y})", "click", x, y));
        }

        public Task<ActionResult> MoveMouseAsync(int x, int y, CancellationToken ct) =>
            Task.FromResult(ActionResult.Ok($"Moved to ({x}, {y})", "move", x, y));

        public Task<ActionResult> DragAsync(DesktopDragRequest drag, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Drags.Add(drag);
            return Task.FromResult(ActionResult.Ok("Dragged", "drag"));
        }

        public Task<ActionResult> TypeTextAsync(string text, CancellationToken ct)
        {
            TypedText = text;
            return Task.FromResult(ActionResult.Ok($"Typed {text}", "type", target: text));
        }

        public Task<ActionResult> SendKeyAsync(string keyCombo, CancellationToken ct)
        {
            SentKey = keyCombo;
            return Task.FromResult(ActionResult.Ok($"Sent {keyCombo}", "key", target: keyCombo));
        }

        public Task<ActionResult> ScrollAsync(int x, int y, int deltaX, int deltaY, CancellationToken ct)
        {
            LastScroll = (x, y, deltaX, deltaY);
            return Task.FromResult(ActionResult.Ok($"Scrolled {deltaY}", "scroll", x, y));
        }

        public Task<string?> GetActiveWindowIdentityAsync(CancellationToken ct) => Task.FromResult(ForegroundIdentity);

        public Task<string?> GetActiveWindowTitleAsync(CancellationToken ct) =>
            Task.FromResult<string?>("Mock Active Window");

        public Task<IReadOnlyList<WindowInfo>> ListWindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WindowInfo>>(new List<WindowInfo>
            {
                new("w1", "Mock Active Window", "app", 0, 0, 1920, 1080, true)
            });

        public Task<bool> FocusWindowAsync(string titleOrId, CancellationToken ct) =>
            Task.FromResult(true);

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MockPromptProvider : IPromptProvider
    {
        public string? TryGet(string key) => null;
        public string Get(string key) => "";
        public string Render(string template, IReadOnlyDictionary<string, string> variables) => template;
        public string? GetRendered(string key, IReadOnlyDictionary<string, string> variables) => null;
        public void SetWorkspaceRoot(string? workspacePromptsDir) { }
    }
}

