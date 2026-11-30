using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Tools.Builtin;

namespace SeekClaw.Runtime.ComputerUse;

/// <summary>
/// Tool for structural inspection of the desktop and active application UI hierarchy.
/// Gives the AI agent exact control names, IDs, bounding boxes, and center coordinates.
/// </summary>
public sealed class ComputerInspectTool(
    IPromptProvider prompts,
    IComputerDriver driver) : BuiltinTool(prompts)
{
    public override string Name => "computer_inspect";
    public override string Description => base.Description + " " + UiToolRouting.DesktopOnly;
    protected override string DefaultDescription =>
        "Inspect the foreground desktop window for visible control bounds, with an optional desktop screenshot.";
    public override string StatusLabel => "Inspecting desktop UI";
    public override bool Mutating => false;
    public override bool RequiresWorkspace => false;

    public override JsonObject ParameterSchema => ToolSchema.Object(
        ("take_screenshot", ToolSchema.Boolean("Whether to attach a screenshot of the host desktop along with UI elements"), false));

    private readonly ComputerUseSession _session = ComputerUseSession.For(driver);

    public override Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct) =>
        _session.ExecuteAsync(token => InspectAsync(arguments, context, token), ct);

    private async Task<ToolResult> InspectAsync(JsonObject arguments, ToolContext context, CancellationToken ct)
    {
        var takeScreenshot = GetBool(arguments, "take_screenshot");
        var inspectedTarget = takeScreenshot && driver.WindowManager.SupportsForegroundIdentity
            ? await driver.WindowManager.GetActiveWindowIdentityAsync(ct).ConfigureAwait(false)
            : null;
        var hierarchy = await driver.GetVisualElementsAsync(ct).ConfigureAwait(false);
        var observation = takeScreenshot
            ? await _session.CaptureAsync(ComputerUseSession.GetOwner(context), ct).ConfigureAwait(false)
            : default;
        var capture = observation.Capture;
        if (inspectedTarget is not null && observation.Frame is { } frame && inspectedTarget != frame.ForegroundIdentity)
            hierarchy = UiHierarchyResult.Failed("The foreground changed between inspection and capture. The screenshot is current, but the inspected bounds were discarded.");
        ct.ThrowIfCancellationRequested();

        var sb = new StringBuilder();
        var metrics = driver.ScreenCapture.GetScreenMetrics();
        sb.AppendLine($"[Display]: {metrics.PhysicalWidth}x{metrics.PhysicalHeight} (Scale: {metrics.ScaleFactor * 100:0}%, Logical: {metrics.LogicalWidth}x{metrics.LogicalHeight})");
        sb.AppendLine($"[Active Window]: {hierarchy.ActiveWindowTitle ?? "(None/Desktop)"}");
        if (hierarchy.Success)
        {
            sb.AppendLine($"[Interactive Elements Found]: {hierarchy.Elements.Count} (use coordinate_space: screen for these bounds)");
            foreach (var el in hierarchy.Elements.Take(40))
            {
                var label = string.IsNullOrWhiteSpace(el.Name) ? "(unnamed)" : el.Name;
                sb.AppendLine($"  - [{el.ControlType}] \"{label}\" Center:({el.CenterX}, {el.CenterY}) Bounds:[{el.X}, {el.Y}, {el.Width}x{el.Height}] Id:{el.Id}");
                if (el.Children is { Count: > 0 })
                {
                    foreach (var child in el.Children.Take(20))
                    {
                        var childLabel = string.IsNullOrWhiteSpace(child.Name) ? "(unnamed)" : child.Name;
                        sb.AppendLine($"      * [{child.ControlType}] \"{childLabel}\" Center:({child.CenterX}, {child.CenterY}) Bounds:[{child.X}, {child.Y}, {child.Width}x{child.Height}] Id:{child.Id}");
                    }
                }
            }
        }
        else
        {
            sb.AppendLine($"[UI Inspection Warning]: {hierarchy.Error ?? "Could not retrieve control hierarchy, falling back to visual coordinates."}");
        }

        List<ChatImageAttachment>? attachments = null;
        string? base64 = null;
        if (capture is not null)
        {
            base64 = capture.ToBase64();
            attachments =
            [
                new ChatImageAttachment(
                    Id: Guid.NewGuid().ToString("N")[..8],
                    Name: "computer_inspect.png",
                    MediaType: capture.Format,
                    Data: base64,
                    SizeBytes: capture.Bytes.Length)
            ];
            sb.AppendLine().AppendLine(observation.Frame!.Describe());
        }

        if (observation.Error is not null) sb.AppendLine($"[Screenshot warning]: {observation.Error}");
        // Keep hierarchy-only inspection and vision fallback compatible with existing callers.
        var success = !takeScreenshot || capture is not null;
        context.Events.Publish(new ComputerActionEvent(
            Action: "inspect",
            X: null,
            Y: null,
            Target: hierarchy.ActiveWindowTitle,
            Success: success && (hierarchy.Success || capture is not null),
            Error: observation.Error ?? (capture is null ? hierarchy.Error : null),
            Base64Screenshot: base64));

        return new ToolResult
        {
            Success = success,
            Output = sb.ToString(),
            Images = attachments,
            Summary = $"Inspected UI: {hierarchy.ActiveWindowTitle ?? "Desktop"}",
            StructuredContent = observation.Frame?.ToJson()
        };
    }
}


/// <summary>
/// High-precision screen coordinate transformation engine.
/// Maps coordinates produced by AI models (based on downsampled screenshots,
/// DPI-virtualized viewports, or normalized coordinates) to exact physical display pixels.
/// </summary>
public static class ScreenCoordinateTransformer
{
    public static (int physicalX, int physicalY) ToPhysicalCoordinates(
        int modelX,
        int modelY,
        ScreenCapture? referenceCapture,
        ScreenMetrics metrics)
    {
        var targetPhysW = referenceCapture?.EffectivePhysicalWidth ?? metrics.PhysicalWidth;
        var targetPhysH = referenceCapture?.EffectivePhysicalHeight ?? metrics.PhysicalHeight;
        var originX = referenceCapture?.OriginX ?? metrics.OriginX;
        var originY = referenceCapture?.OriginY ?? metrics.OriginY;

        if (targetPhysW <= 0) targetPhysW = 1920;
        if (targetPhysH <= 0) targetPhysH = 1080;

        // When the AI model observed a captured image of specific width/height:
        if (referenceCapture is not null && referenceCapture.Width > 0 && referenceCapture.Height > 0)
        {
            var scaleX = (double)targetPhysW / referenceCapture.Width;
            var scaleY = (double)targetPhysH / referenceCapture.Height;

            var mappedX = originX + (int)Math.Round(modelX * scaleX);
            var mappedY = originY + (int)Math.Round(modelY * scaleY);

            return (
                Math.Clamp(mappedX, originX, originX + targetPhysW - 1),
                Math.Clamp(mappedY, originY, originY + targetPhysH - 1));
        }

        // Direct coordinates with clamping to physical display boundaries
        return (
            Math.Clamp(modelX, originX, originX + targetPhysW - 1),
            Math.Clamp(modelY, originY, originY + targetPhysH - 1));
    }
}

/// <summary>
/// Unified computer operation tool supporting clicks, cursor movement, typing, key combinations,
/// scrolling, and screen capture. Compatible with standard AI computer use conventions.
/// </summary>
public sealed class ComputerTool(
    IPromptProvider prompts,
    IComputerDriver driver,
    ComputerUseConfig config) : BuiltinTool(prompts)
{
    private const string Actions = "screenshot, left_click, right_click, middle_click, double_click, mouse_move, type, key, scroll, focus_window, list_windows";
    private string SupportedActions => Actions + (driver.GetCapabilities().CanDrag ? ", drag" : "");

    public override string Name => "computer";
    protected override string DefaultDescription => "Native desktop operations: " + SupportedActions + ".";
    public override string Description =>
        base.Description + " " + UiToolRouting.DesktopOnly +
        " Windows pointer input moves the system cursor. Focus the intended visible window, then inspect or capture it before acting." +
        (driver.GetCapabilities().CanDrag
            ? " For drag, pass a start coordinate and to_coordinate inside the same foreground window. Both points use the same coordinate_space and screenshot observation. Take a fresh screenshot after dragging."
            : "");
    public override string StatusLabel => "Operating computer";
    public override bool Mutating => true;
    public override bool RequiresWorkspace => false;

    public override JsonObject ParameterSchema => ToolSchema.Object(
        ("action", ToolSchema.String("Action: " + SupportedActions), true),
        ("coordinate", ToolSchema.Array("Coordinate pair [x, y] for pointer input, or the drag start", ToolSchema.Integer("pixel value")), false),
        ("to_coordinate", ToolSchema.Array("Drag destination [x, y] in the same coordinate space as the start", ToolSchema.Integer("pixel value")), false),
        ("x", ToolSchema.Integer("X coordinate (alternative to coordinate array)"), false),
        ("y", ToolSchema.Integer("Y coordinate (alternative to coordinate array)"), false),
        ("text", ToolSchema.String("Text to type, key combo to press, or window title/id to focus"), false),
        ("delta_x", ToolSchema.Integer("Horizontal scroll delta"), false),
        ("delta_y", ToolSchema.Integer("Vertical scroll delta"), false),
        ("observation_id", ToolSchema.String("Screenshot reference from this conversation; required to name a specific frame"), false),
        ("coordinate_space", ToolSchema.String("'screen' for absolute desktop or UI inspection coordinates, 'screenshot' to require a frame, or omit to use the latest screenshot when available"), false),
        ("auto_screenshot", ToolSchema.Boolean("Whether to capture and return screenshot after the action (default false)"), false));

    private readonly ComputerUseSession _session = ComputerUseSession.For(driver);

    public override Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct) =>
        _session.ExecuteAsync(token => ExecuteActionAsync(arguments, context, token), ct);

    private async Task<ToolResult> ExecuteActionAsync(JsonObject arguments, ToolContext context, CancellationToken ct)
    {
        var rawAction = GetString(arguments, "action")?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(rawAction))
        {
            return ToolResult.Fail("The 'action' parameter is required.");
        }

        var (x, y) = ResolveCoordinates(arguments);
        var drag = rawAction == "drag";
        var destination = default((int X, int Y));
        if (drag)
        {
            if (!driver.GetCapabilities().CanDrag)
                return ToolResult.Fail("This desktop driver does not support drag.");
            if (arguments["coordinate"] is not null && !TryReadCoordinatePair(arguments["coordinate"], out _))
                return ToolResult.Fail("Drag requires a valid start coordinate pair [x, y].");
            if (!TryReadCoordinatePair(arguments["to_coordinate"], out destination))
                return ToolResult.Fail("Drag requires a destination coordinate pair 'to_coordinate': [x, y].");
        }
        var text = GetString(arguments, "text") ?? "";
        var deltaX = ReadIntNode(arguments["delta_x"]) ?? 0;
        var deltaY = ReadIntNode(arguments["delta_y"]) ?? 0;
        var autoScreenshot = arguments.ContainsKey("auto_screenshot") && GetBool(arguments, "auto_screenshot");

        var owner = ComputerUseSession.GetOwner(context);
        var (known, frame) = _session.GetObservation(owner);
        var observationId = GetString(arguments, "observation_id");
        var space = GetString(arguments, "coordinate_space");
        var pointerAction = rawAction is "left_click" or "click" or "right_click" or "middle_click" or "double_click"
            or "mouse_move" or "move" or "scroll" or "drag";
        var inputAction = pointerAction || rawAction is "type" or "key";
        if (arguments["observation_id"] is not null && string.IsNullOrWhiteSpace(observationId))
            return ToolResult.Fail("observation_id must be a non-empty screenshot reference.");
        if ((arguments["coordinate_space"] is not null && space is null) || space is not (null or "screen" or "screenshot"))
            return ToolResult.Fail("coordinate_space must be 'screen' or 'screenshot'.");
        if (observationId is not null && (frame is null || frame.Id != observationId || space == "screen"))
            return ToolResult.Fail("The observation_id is stale, belongs to another conversation, or conflicts with coordinate_space. Take another screenshot.");
        if (inputAction && space != "screen" && frame is null && (known || space == "screenshot"))
            return ToolResult.Fail("The screenshot reference is unavailable. Take another screenshot or specify coordinate_space: screen for absolute coordinates.");

        var reference = inputAction && space != "screen" ? frame : null;
        if (reference is not null && await _session.ValidateAsync(reference, ct).ConfigureAwait(false) is { } bindingError)
        {
            _session.InvalidateObservation(owner);
            return ToolResult.Fail(bindingError);
        }
        if (pointerAction && x.HasValue && y.HasValue && reference is not null)
        {
            if (!reference.TryMap(x.Value, y.Value, out var point))
                return ToolResult.Fail("Coordinates are outside the referenced screenshot. Use a point inside the image.");
            (x, y) = point;
            if (drag && !reference.TryMap(destination.X, destination.Y, out destination))
                return ToolResult.Fail("The drag destination is outside the referenced screenshot. Use a point inside the image.");
        }
        // With no reference, drag endpoints are absolute screen pixels. Never clamp a drag onto another target.
        else if (!drag && pointerAction && x.HasValue && y.HasValue && space is null)
        {
            (x, y) = ScreenCoordinateTransformer.ToPhysicalCoordinates(x.Value, y.Value, null, driver.GetScreenMetrics());
        }

        if (pointerAction && (x.HasValue != y.HasValue || (!x.HasValue && (rawAction != "scroll"
                || arguments.ContainsKey("coordinate") || arguments.ContainsKey("x") || arguments.ContainsKey("y")))))
            return ToolResult.Fail("This action requires a valid coordinate pair [x, y].");
        if ((rawAction == "type" && text.Length == 0)
            || ((rawAction is "key" or "focus_window") && string.IsNullOrWhiteSpace(text)))
            return ToolResult.Fail($"The '{rawAction}' action requires non-empty 'text'.");

        ct.ThrowIfCancellationRequested();
        if (inputAction || rawAction == "focus_window") _session.InvalidateOtherObservations(owner);
        // A drag can move content even if it later fails or is canceled.
        if (drag) _session.InvalidateObservation(owner);
        ActionResult result;
        switch (rawAction)
        {
            case "screenshot":
                autoScreenshot = true;
                result = ActionResult.Ok("Screenshot captured", "screenshot");
                break;

            case "left_click" or "click":
                result = await driver.ClickAsync(x.GetValueOrDefault(), y.GetValueOrDefault(), MouseButton.Left, 1, ct).ConfigureAwait(false);
                break;

            case "right_click":
                result = await driver.ClickAsync(x.GetValueOrDefault(), y.GetValueOrDefault(), MouseButton.Right, 1, ct).ConfigureAwait(false);
                break;

            case "middle_click":
                result = await driver.ClickAsync(x.GetValueOrDefault(), y.GetValueOrDefault(), MouseButton.Middle, 1, ct).ConfigureAwait(false);
                break;

            case "double_click":
                result = await driver.ClickAsync(x.GetValueOrDefault(), y.GetValueOrDefault(), MouseButton.Left, 2, ct).ConfigureAwait(false);
                break;

            case "mouse_move" or "move":
                result = await driver.MoveMouseAsync(x.GetValueOrDefault(), y.GetValueOrDefault(), ct).ConfigureAwait(false);
                break;

            case "drag":
                var request = new DesktopDragRequest((x.GetValueOrDefault(), y.GetValueOrDefault()), destination,
                    reference?.ForegroundIdentity, reference?.LiveGeometry);
                result = await driver.DragAsync(request, ct).ConfigureAwait(false);
                break;

            case "type":
                result = await driver.TypeTextAsync(text, ct).ConfigureAwait(false);
                break;

            case "key":
                result = await driver.SendKeyAsync(text, ct).ConfigureAwait(false);
                break;

            case "scroll":
                result = await driver.ScrollAsync(x ?? 0, y ?? 0, deltaX, deltaY, ct).ConfigureAwait(false);
                break;

            case "focus_window":
                var focused = await driver.WindowManager.FocusWindowAsync(text, ct).ConfigureAwait(false);
                result = focused 
                    ? ActionResult.Ok($"Focused window matching '{text}'", "focus_window", target: text)
                    : ActionResult.Failed($"Could not find or focus window matching '{text}'", "focus_window");
                break;

            case "list_windows":
                var windows = await driver.WindowManager.ListWindowsAsync(ct).ConfigureAwait(false);
                var winSb = new StringBuilder();
                winSb.AppendLine($"Found {windows.Count} open windows:");
                foreach (var w in windows)
                {
                    winSb.AppendLine($"  - [{(w.IsActive ? "ACTIVE" : "WINDOW")}] \"{w.Title}\" ({w.Width}x{w.Height} at {w.X},{w.Y}) Id:{w.Id}");
                }
                result = ActionResult.Ok(winSb.ToString().TrimEnd(), "list_windows");
                break;

            default:
                return ToolResult.Fail($"Unsupported action '{rawAction}'. Supported: {SupportedActions}.");
        }

        if (config.ActionDelayMs > 0 && rawAction != "screenshot")
        {
            await Task.Delay(config.ActionDelayMs, ct).ConfigureAwait(false);
        }

        var observation = autoScreenshot ? await _session.CaptureAsync(owner, ct).ConfigureAwait(false) : default;
        var postCapture = observation.Capture;
        ct.ThrowIfCancellationRequested();
        if (rawAction == "screenshot" && observation.Error is { } screenshotError)
            result = ActionResult.Failed(screenshotError, rawAction);

        List<ChatImageAttachment>? images = null;
        string? base64 = null;
        if (postCapture is not null)
        {
            base64 = postCapture.ToBase64();
            images =
            [
                new ChatImageAttachment(
                    Id: Guid.NewGuid().ToString("N")[..8],
                    Name: $"computer_{rawAction}.png",
                    MediaType: postCapture.Format,
                    Data: base64,
                    SizeBytes: postCapture.Bytes.Length)
            ];
        }

        // Publish event for Desktop Live Panel and Daemon subscribers
        context.Events.Publish(new ComputerActionEvent(
            Action: rawAction,
            X: x,
            Y: y,
            Target: rawAction == "type" || string.IsNullOrEmpty(text) ? null : text,
            Success: result.Success,
            Error: result.Success ? null : result.Message,
            Base64Screenshot: base64));

        var message = result.Success ? result.Message ?? $"Executed {rawAction}"
            : $"Computer action '{rawAction}' failed: {result.Message}";
        if (observation.Frame is { } captured)
            message += "\n" + captured.Describe();
        else if (rawAction != "screenshot" && observation.Error is { } captureError)
            message += $"\nPost-action screenshot unavailable: {captureError}";

        return new ToolResult
        {
            Success = result.Success,
            Output = message,
            Images = images,
            Summary = result.Success ? $"Computer: {rawAction}" : $"Computer {rawAction} failed",
            StructuredContent = new JsonObject
            {
                ["action"] = rawAction,
                ["success"] = result.Success,
                ["screen_x"] = x,
                ["screen_y"] = y,
                ["to_screen_x"] = drag ? destination.X : null,
                ["to_screen_y"] = drag ? destination.Y : null,
                ["error"] = result.Success ? null : result.Message,
                ["screenshot"] = observation.Frame?.ToJson(),
                ["screenshot_error"] = observation.Error
            }
        };
    }

    private static (int? x, int? y) ResolveCoordinates(JsonObject args)
    {
        if (args["coordinate"] is JsonArray arr && arr.Count >= 2)
        {
            var cx = ReadIntNode(arr[0]);
            var cy = ReadIntNode(arr[1]);
            if (cx.HasValue && cy.HasValue) return (cx, cy);
        }

        var x = ReadIntNode(args["x"]);
        var y = ReadIntNode(args["y"]);
        return (x, y);
    }

    private static bool TryReadCoordinatePair(JsonNode? node, out (int X, int Y) point)
    {
        point = default;
        if (node is not JsonArray { Count: 2 } pair || ReadIntNode(pair[0]) is not { } x || ReadIntNode(pair[1]) is not { } y)
            return false;
        point = (x, y);
        return true;
    }

    private static int? ReadIntNode(JsonNode? node)
    {
        if (node is null) return null;
        try
        {
            if (node is JsonValue val)
            {
                if (val.TryGetValue<int>(out var i)) return i;
                if (val.TryGetValue<double>(out var d) && double.IsFinite(d) && d is >= int.MinValue and <= int.MaxValue) return (int)d;
                if (val.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
                if (int.TryParse(val.ToString(), out var parsed)) return parsed;
            }
        }
        catch { }
        return null;
    }
}

