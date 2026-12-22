using SeekClaw.Runtime.Tools;

namespace SeekClaw.Runtime.Prompts;

internal static class UiToolRouting
{
    internal const string NoBrowserFallback =
        "If the conversation browser is unavailable, denied, or fails, recover using browser or report the blocker. Do not substitute computer, computer_inspect, capture_screen, shell, or OS input for the conversation browser, including for screenshots or verification.";

    internal const string DesktopOnly =
        "Use for a separate desktop task the user explicitly authorized. It observes or controls the host desktop and shares the live session with the user. Never use it to operate or verify the conversation browser, including when browser is unavailable.";

    internal static bool IsBrowser(string name) => name.Equals("browser", StringComparison.OrdinalIgnoreCase);

    internal static string AppendInstructions(string prompt, IReadOnlyList<ITool> tools)
    {
        var browser = tools.Any(tool => IsBrowser(tool.Name));
        var desktop = tools.Any(tool => tool.Name is "computer" or "computer_inspect" or "capture_screen");
        if (!browser && !desktop) return prompt;

        var route = browser
            ? "browser operates conversation-browser navigation, tabs, forms, and screenshot verification."
            : "The conversation browser is unavailable to this request. Report the blocker for tasks that need it.";
        var desktopRoute = desktop
            ? " Use native desktop tools only for a separate, explicitly authorized host desktop task. Native Windows pointer input can move the user's system cursor and requires a visible, accessible target."
            : "";
        return $"{prompt}\n\n# Browser and desktop tools\n{route} {NoBrowserFallback}{desktopRoute}";
    }
}
