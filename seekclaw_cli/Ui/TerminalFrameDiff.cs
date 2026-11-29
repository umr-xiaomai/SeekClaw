// Adapted from OpenAI Codex custom_terminal.rs (diff_buffers and draw).
// Copyright 2025 OpenAI. See ../ThirdPartyNotices.txt.
using System.Globalization;
using System.Text;

namespace SeekClaw.Cli.Ui;

/// <summary>Compares the last and next styled cells of an inline row.</summary>
internal static class TerminalFrameDiff
{
    private readonly record struct Decoration(string Sgr, string? Link);
    private readonly record struct Cell(string Text, int Width, Decoration Style);

    internal static void DrawRow(StringBuilder frame, int row, string previous, string current, CliPalette? palette)
    {
        var oldCells = ReadCells(previous);
        var newCells = ReadCells(current);
        var dirty = new StringBuilder();
        var runStart = -1;
        var style = default(Decoration);

        // As in diff_buffers, compare each glyph at its physical column. A wide
        // glyph owns its continuation columns. Clear only an obsolete row tail.
        for (var column = 0; column < newCells.Count; column++)
        {
            var cell = newCells[column];
            if (cell.Width == 0) continue;
            if (column < oldCells.Count && cell == oldCells[column])
            {
                FlushRun();
                continue;
            }
            if (runStart >= 0 && cell.Style != style) FlushRun();
            if (runStart < 0)
            {
                runStart = column;
                style = cell.Style;
            }
            dirty.Append(cell.Text);
        }
        FlushRun();

        if (oldCells.Count > newCells.Count)
        {
            LiveRegion.Move(frame, row, newCells.Count);
            frame.Append(Ansi.Reset).Append(palette?.Surface).Append("\x1b[K").Append(Ansi.Reset);
        }

        void FlushRun()
        {
            if (runStart < 0) return;
            LiveRegion.Move(frame, row, runStart);
            if (style.Link is not null) frame.Append(style.Link);
            var text = style.Sgr + dirty;
            frame.Append(palette?.StyleRow(text) ?? text);
            if (style.Link is not null) frame.Append(MarkdownLinks.Close);
            frame.Append(Ansi.Reset);
            dirty.Clear();
            runStart = -1;
        }
    }

    private static List<Cell> ReadCells(string row)
    {
        var plain = Ansi.StripStyles(row);
        var decorations = Ansi.DecorationSequences().EnumerateMatches(row);
        var hasDecoration = decorations.MoveNext();
        var style = new Decoration("", null);
        var removed = 0;
        var cells = new List<Cell>(plain.Length);

        for (var start = 0; start < plain.Length;)
        {
            while (hasDecoration && decorations.Current.Index - removed <= start)
            {
                var match = decorations.Current;
                var escape = row.Substring(match.Index, match.Length);
                if (escape.StartsWith(MarkdownLinks.OpenPrefix, StringComparison.Ordinal))
                    style = style with { Link = escape == MarkdownLinks.Close ? null : escape };
                else
                    style = style with { Sgr = escape is Ansi.Reset or "\x1b[m" ? "" : style.Sgr + escape };
                removed += match.Length;
                hasDecoration = decorations.MoveNext();
            }

            var length = StringInfo.GetNextTextElementLength(plain.AsSpan(start));
            var grapheme = plain.Substring(start, length);
            start += length;
            var width = TextWidth.OfElement(grapheme);
            if (width <= 0) continue;
            cells.Add(new Cell(grapheme, width, style));
            for (var continuation = 1; continuation < width; continuation++) cells.Add(default);
        }
        return cells;
    }
}
