using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Tools.Builtin;

namespace SeekClaw.Runtime.Browser;

/// <summary>Browser actions stay inside the calling conversation's Desktop partition.</summary>
public sealed class BrowserTool(IPromptProvider prompts, IBrowserBridge bridge) : BuiltinTool(prompts)
{
    public override string Name => "browser";
    public override string Description => base.Description + " " + PresentationPolicy + " " + UiToolRouting.NoBrowserFallback;
    private const string PresentationPolicy = "Use open with presentation=panel (the default) for the conversation sidebar, or presentation=window for a separate window. Choose whichever presentation fits the task and the user's request, and follow explicit user choice. Browsers opened by the agent (panel or standalone window) close automatically when the current turn finishes by default; pass auto_close=false when the user asked to keep the browser open, or when they may want to inspect the page after your reply, and auto_close=true (or omit it) for a temporary task browser. auto_close can also be passed on a later action to change the choice for that presentation. The returned tab_id identifies the tab for subsequent actions; tabs identifies each tab's presentation.";
    protected override string DefaultDescription => """
        Operates the SeekClaw Desktop browser, in the conversation panel or a separate window. It works within this conversation's own tabs and web viewport, without moving the system cursor. Use open(url), tabs, select, and navigate for HTTP(S) pages, including localhost. Use snapshot to inspect and target controls with the latest snapshot_id and element_id, and screenshot to verify the page visually. Use fill, select_option, press, click, scroll, and drag for page interaction. Use type(text) to insert text at the caret or replace the selection in the focused editor, including in an iframe. Screenshot coordinates are viewport CSS pixels. After navigation or a UI change, inspect the page again before using element IDs. Request permissions or downloads only when the user authorized that task, and follow the Desktop approval dialog.
        """;
    public bool IsAvailable => bridge.IsAvailable;
    public override string StatusLabel => "Using conversation browser";
    public override bool RequiresWorkspace => false;
    public override bool RequiresNetwork => true;
    public override JsonObject ParameterSchema => ToolSchema.Object(
        ("action", ToolSchema.String("open | tabs | select | navigate | snapshot | screenshot | click | right_click | double_click | hover | drag | fill | type | select_option | press | scroll | evaluate | console | network | request_permission | download | downloads | back | forward | reload | close"), true),
        ("presentation", new JsonObject
        {
            ["type"] = "string", ["enum"] = new JsonArray("panel", "window"),
            ["description"] = "Only for open. panel (default) uses the conversation sidebar; window opens or reuses a separate window for this conversation. Choose whichever best fits the task or the user's request."
        }, false),
        ("auto_close", ToolSchema.Boolean("Browser lifecycle for the active presentation (panel or standalone window). Browsers opened by the agent default to true and close automatically when the current agent turn finishes; set false to keep the browser open. Can be passed on open or any later action."), false),
        ("tab_id", ToolSchema.String("Tab ID returned by open/tabs. Pass it to keep working on the same tab across both presentations."), false),
        ("url", ToolSchema.String("HTTP(S) URL for open, navigate, or download; localhost development servers are supported."), false),
        ("snapshot_id", ToolSchema.String("Latest snapshot ID, required for element actions."), false),
        ("element_id", ToolSchema.String("Element ID from the latest snapshot for click/right_click/double_click/hover/fill/select_option/drag source."), false),
        ("target_element_id", ToolSchema.String("Target element ID from the latest snapshot for drag drop destination."), false),
        ("text", ToolSchema.String("Exact text for fill or type, or option text for fill on a select. Type inserts into the focused editor without element_id, snapshot_id, or system clipboard access."), false),
        ("value", ToolSchema.String("Option value or visible label for select_option."), false),
        ("key", ToolSchema.String("Key or shortcut combo, e.g. Enter, Tab, Ctrl+A, Ctrl+C, Ctrl+Shift+Z, Alt+ArrowLeft, F5."), false),
        ("modifiers", ToolSchema.Array("Optional modifier keys: Ctrl | Shift | Alt | Meta.", ToolSchema.String("Modifier name.")), false),
        ("button", ToolSchema.String("Mouse button for click: left | right | middle."), false),
        ("click_count", ToolSchema.Integer("Click count (1 or 2)."), false),
        ("x", ToolSchema.Integer("Viewport CSS x coordinate for screenshot-based click/hover/scroll/drag start."), false),
        ("y", ToolSchema.Integer("Viewport CSS y coordinate for screenshot-based click/hover/scroll/drag start."), false),
        ("to_x", ToolSchema.Integer("Destination CSS x coordinate for drag."), false),
        ("to_y", ToolSchema.Integer("Destination CSS y coordinate for drag."), false),
        ("steps", ToolSchema.Integer("Interpolation steps for drag (default 10)."), false),
        ("delta_y", ToolSchema.Integer("Vertical scroll distance in CSS pixels, default 600."), false),
        ("script", ToolSchema.String("JavaScript expression or async function body to execute in the page context for evaluate."), false),
        ("level", ToolSchema.String("Console log filter level: verbose | info | warning | error."), false),
        ("filter", ToolSchema.String("Substring filter for console messages or network URLs."), false),
        ("status_filter", ToolSchema.String("Network status filter: all | error."), false),
        ("clear", ToolSchema.Boolean("Clear console or network logs after reading."), false),
        ("limit", ToolSchema.Integer("Maximum number of console/network entries to return (default 50)."), false),
        ("permission", ToolSchema.String("Permission to request via Desktop approval dialog: camera | microphone | media | geolocation | notifications | clipboard-read."), false),
        ("reason", ToolSchema.String("Human-readable reason shown in the Desktop approval dialog for request_permission or download."), false),
        ("filename", ToolSchema.String("Suggested filename for download."), false));

    public static string Scope(string workspace, string sessionId)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (OperatingSystem.IsWindows()) root = root.ToUpperInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(root + "\0" + sessionId)));
    }

    public override async Task<ToolResult> ExecuteAsync(JsonObject args, ToolContext context, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(context.SessionId)) return Fail("The browser requires a conversation.");
        if (!context.NetworkEnabled) return Fail("Network access is disabled for this conversation.");
        if (!IsAvailable) return Fail("Open or reconnect SeekClaw Desktop to use the conversation browser.");
        var mode = context.Mode;
        var actionName = args["action"]?.GetValue<string>();
        if (args.ContainsKey("presentation") && (actionName != "open" || args["presentation"] is not JsonValue presentation ||
            !presentation.TryGetValue<string>(out var host) || host is not ("panel" or "window")))
            return Fail("presentation is only supported for open and must be panel or window.");
        if (args.ContainsKey("auto_close") && (args["auto_close"] is not JsonValue autoCloseValue ||
            !autoCloseValue.TryGetValue<bool>(out _)))
            return Fail("auto_close must be a boolean.");
        if (mode.IsReadOnly() && actionName is "click" or "right_click" or "double_click" or "drag" or "fill" or "type" or "select_option" or "press" or "evaluate" or "download")
            return Fail("Interactive browser actions are disabled in plan/read-only mode.");
        var scope = Scope((context.SessionWorkspace ?? context.Workspace).Root, context.SessionId);
        JsonObject result;
        try
        {
            result = await bridge.ExecuteAsync(scope, context.SessionId, args, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return Fail(ex.Message);
        }
        if (result["error"]?.GetValue<string>() is { } error) return Fail(error);
        IReadOnlyList<ChatImageAttachment>? images = null;
        if (result.Remove("image", out var image) && image is JsonObject data)
        {
            var base64 = data["data"]?.GetValue<string>() ?? "";
            if (base64.Length > 12 * 1024 * 1024) return Fail("Browser screenshot exceeds the size limit.");
            var bytes = Convert.FromBase64String(base64);
            images = [new ChatImageAttachment(Guid.NewGuid().ToString("N"), "browser.png", "image/png", base64, bytes.Length)];
        }
        // Keep snapshot IDs and JSON framing intact when applying the tool output budget.
        var budget = Math.Max(1024, context.MaxOutputChars);
        if (result["text"]?.GetValue<string>() is { } text && text.Length > budget / 2)
            result["text"] = text[..(budget / 2)];
        if (result["value"] is JsonValue val && val.TryGetValue<string>(out var valStr) && valStr.Length > budget / 2)
            result["value"] = valStr[..(budget / 2)];
        if (result["elements"] is JsonArray elements)
            while (elements.Count > 0 && result.ToJsonString().Length > budget) elements.RemoveAt(elements.Count - 1);
        if (result["logs"] is JsonArray logs)
            while (logs.Count > 1 && result.ToJsonString().Length > budget) logs.RemoveAt(0);
        if (result["requests"] is JsonArray requests)
            while (requests.Count > 1 && result.ToJsonString().Length > budget) requests.RemoveAt(0);
        return ToolResult.Ok(result.ToJsonString(), images, "Conversation browser", mutated: false);
    }

    private static ToolResult Fail(string message) => ToolResult.Fail($"{message} {UiToolRouting.NoBrowserFallback}");
}
