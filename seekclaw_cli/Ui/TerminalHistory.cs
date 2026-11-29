// Adapted from tui.rs::flush_pending_history_lines in OpenAI Codex.
// Copyright 2025 OpenAI. See ../ThirdPartyNotices.txt.
namespace SeekClaw.Cli.Ui;

/// <summary>One-shot queue of committed rows to insert above the viewport at the next draw.</summary>
internal sealed class TerminalHistory
{
    private List<string> _pending = [];

    public void CompleteAssistant(string source, int contentWidth, string? workingDirectory, CliPalette palette) =>
        _pending.AddRange(AssistantCell.Render(source, contentWidth, workingDirectory, palette));

    public void AddPrompt(string source, int contentWidth, CliPalette palette) =>
        _pending.AddRange(PromptSurface.HistoryRows(source, contentWidth, palette));

    public void Add(string row) => _pending.Add(Ansi.KeepStyles(row, allowHyperlinks: false));

    public void AddRange(IEnumerable<string> rows)
    {
        foreach (var row in rows) Add(row);
    }

    public IReadOnlyList<string> TakePending()
    {
        if (_pending.Count == 0) return [];
        // Dequeue before any terminal write. An unsuccessful write can leave a prefix on screen.
        var pending = _pending;
        _pending = [];
        return pending;
    }
}

internal static class AssistantCell
{
    public static IReadOnlyList<string> Render(string source, int width, string? workingDirectory = null, CliPalette? palette = null) =>
        Format(MarkdownAnsi.Render(source, width, workingDirectory, palette));

    public static IReadOnlyList<string> Format(IReadOnlyList<string> body)
    {
        if (body.Count == 0) return [];
        var rows = new string[body.Count + 1];
        rows[0] = "";
        for (var i = 0; i < body.Count; i++)
            rows[i + 1] = (i == 0 ? "• ".Style(Ansi.Dim) : "  ") + body[i];
        return rows;
    }
}
