// Adapted from OpenAI Codex custom_terminal.rs and insert_history.rs.
// Copyright 2025 OpenAI. See ../ThirdPartyNotices.txt.
using System.Globalization;
using System.Text;

namespace SeekClaw.Cli.Ui;

/// <summary>Owns the inline viewport, its drawn rows, and insertion into native terminal history.</summary>
public sealed class LiveRegion
{
    private readonly TextWriter _output;
    private readonly Func<int?>? _readCursorRow;
    private readonly bool _fullScreenScroll;
    private string[] _rows = [];
    private TerminalSize _size;
    private int _top;
    private int _cursorRow;
    private int _cursorColumn;
    private CliPalette? _palette;

    public LiveRegion(TextWriter output) : this(output, null, null, fullScreenScroll: true) { }

    internal LiveRegion(TextWriter output, int? initialCursorRow, Func<int?>? readCursorRow, bool fullScreenScroll)
    {
        _output = output;
        _readCursorRow = readCursorRow;
        _fullScreenScroll = fullScreenScroll;
        _top = _cursorRow = initialCursorRow ?? 0;
    }

    internal static LiveRegion ForConsole() => new(Console.Out, TerminalSize.ReadCursorRow(),
        OperatingSystem.IsWindows() ? TerminalSize.ReadCursorRow : null,
        fullScreenScroll: OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("WT_SESSION") is not null);

    public void Update(IReadOnlyList<string>? scrollback, IReadOnlyList<string> live, int cursorRowsBelow = 0, int cursorColumn = 0) =>
        Update(scrollback, live, TerminalSize.Read(), cursorRowsBelow, cursorColumn);

    internal static int MaxLiveRows(TerminalSize size) => Math.Max(1, size.Height - 1);

    internal void Update(IReadOnlyList<string>? scrollback, IReadOnlyList<string> live, TerminalSize size,
        int cursorRowsBelow = 0, int cursorColumn = 0, CliPalette? palette = null, string? control = null)
    {
        var rowCount = Math.Min(live.Count, MaxLiveRows(size));
        var cursorIndex = Math.Clamp(live.Count - 1 - cursorRowsBelow, 0, Math.Max(0, live.Count - 1));
        var firstRow = Math.Min(cursorIndex, live.Count - rowCount);
        var lines = new string[rowCount];
        var width = Math.Max(0, size.Width - 1);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = Ansi.KeepStyles(live[firstRow + i]).Replace('\r', ' ').Replace('\n', ' ').Replace("\t", "    ");
            // Reserving the rightmost cell keeps every update on its addressed physical row.
            lines[i] = Ansi.TruncateVisible(line, width);
        }

        // tui.rs draws queued history and the next inline frame as one synchronized update.
        var frame = new StringBuilder();
        if (_size != size) Resize(frame, size);
        var oldTop = _top;
        var oldRows = _rows.AsSpan();
        var history = scrollback is { Count: > 0 }
            ? scrollback.SelectMany(row => Ansi.WrapHistoryRows(row, Math.Max(1, width))).ToArray()
            : [];

        // Promote a prefix only when its cells are already correct. History ownership comes
        // from the commit queue regardless of whether these cells need to be written again.
        var promoted = 0;
        if (palette == _palette)
            while (promoted < history.Length && promoted < oldRows.Length && oldRows[promoted] == history[promoted])
                promoted++;
        oldRows = oldRows[promoted..];
        oldTop += promoted;
        var pending = history.AsSpan(promoted);
        var occupied = Math.Max(1, lines.Length);
        var scrollBy = Math.Max(0, oldTop + pending.Length + occupied - size.Height);
        var top = oldTop + pending.Length - scrollBy;
        var bottom = size.Height - 1;

        if (pending.IsEmpty && scrollBy > 0)
        {
            // Grow inline at the bottom, moving the previous buffer along with the
            // terminal. The rows pushed into scrollback are all above the live area.
            ScrollScreen(frame, bottom, scrollBy);
            oldTop -= scrollBy;
        }
        else if (pending.Length > 0 && scrollBy <= oldTop && oldRows.Length > 0 &&
            top + oldRows.Length <= size.Height)
        {
            // Move the old viewport as in insert_history.rs's Standard path. On
            // ConPTY the scroll that archives rows must cover the full screen, so
            // do it first while all rows crossing the top edge are still history.
            ScrollScreen(frame, bottom, scrollBy);
            oldTop -= scrollBy;
            ShiftViewportDown(frame, oldTop, top, bottom);
            for (var i = 0; i < pending.Length; i++)
            {
                Move(frame, oldTop + i);
                Paint(frame, pending[i], palette);
            }
            oldTop = top;
        }
        else if (!_fullScreenScroll && pending.Length > 0 && oldRows.Length == lines.Length &&
            lines.Length > 0 && top >= 2)
        {
            // The standard Codex path moves the composer into available space, then scrolls
            // the region above it. Rows in the composer remain valid for the diff below.
            ShiftViewportDown(frame, oldTop, top, bottom);
            SetScrollRegion(frame, 0, top - 1);
            Move(frame, Math.Max(0, oldTop - 1));
            foreach (var row in pending)
            {
                frame.Append("\r\n");
                Paint(frame, row, palette);
            }
            frame.Append("\x1b[r");
            oldTop = top;
        }
        else
        {
            if (scrollBy > 0)
            {
                // Windows Terminal may drop scrollback when a partial DEC region scrolls.
                // Clear mutable rows before scrolling the full screen. Only history will
                // cross the top edge. The following diff redraws the invalidated viewport.
                ClearRows(frame, oldTop, oldTop + oldRows.Length, size.Height);
                oldRows = [];
            }
            var rowIndex = oldTop;
            foreach (var row in pending)
            {
                if (rowIndex >= size.Height)
                {
                    Move(frame, bottom);
                    frame.Append("\r\n");
                }
                else Move(frame, rowIndex++);
                Paint(frame, row, palette);
            }
            if (scrollBy > 0)
            {
                var historyScroll = Math.Max(0, oldTop + pending.Length - size.Height);
                ScrollScreen(frame, bottom, scrollBy - historyScroll);
            }
            // The pending rows now own every old cell before the new viewport top.
            if (top > oldTop && oldRows.Length > 0)
            {
                var replaced = Math.Min(top - oldTop, oldRows.Length);
                oldRows = oldRows[replaced..];
                oldTop += replaced;
            }
        }

        if (oldRows.Length > 0)
        {
            ClearRows(frame, oldTop, Math.Min(top, oldTop + oldRows.Length), size.Height);
            ClearRows(frame, Math.Max(oldTop, top + lines.Length), oldTop + oldRows.Length, size.Height);
        }
        for (var i = 0; i < lines.Length; i++)
        {
            var row = top + i;
            var oldIndex = row - oldTop;
            if (palette == _palette && oldIndex >= 0 && oldIndex < oldRows.Length)
            {
                var previous = oldRows[oldIndex];
                if (previous != lines[i])
                    TerminalFrameDiff.DrawRow(frame, row, previous, lines[i], palette);
                continue;
            }
            Move(frame, row);
            Paint(frame, lines[i], palette);
        }

        var cursorRow = top + Math.Max(0, cursorIndex - firstRow);
        cursorColumn = Math.Clamp(cursorColumn, 0, width);
        if (frame.Length > 0 || cursorRow != _cursorRow || cursorColumn != _cursorColumn)
            Move(frame, cursorRow, cursorColumn);
        frame.Append(control);
        Write(frame);
        _rows = lines;
        _top = top;
        _cursorRow = cursorRow;
        _cursorColumn = cursorColumn;
        _size = size;
        _palette = palette;
    }

    public void Clear()
    {
        if (_rows.Length > 0) Update(null, [], _size, palette: _palette);
    }

    private void Resize(StringBuilder frame, TerminalSize size)
    {
        if (_size != default && _rows.Length > 0)
        {
            // Follow an externally moved cursor on resize (Codex pending_viewport_area).
            // Windows exposes its position without consuming input from the editor. Account
            // for previously drawn wide rows that ConPTY may have reflowed before the draw.
            var cursorIndex = Math.Clamp(_cursorRow - _top, 0, _rows.Length - 1);
            var measured = _readCursorRow?.Invoke();
            var cursorOffset = cursorIndex;
            var oldHeight = _rows.Length;
            if (measured is not null && size.Width < _size.Width)
            {
                cursorOffset = 0;
                oldHeight = 0;
                for (var i = 0; i < _rows.Length; i++)
                {
                    if (i == cursorIndex)
                        cursorOffset = oldHeight + WrappedRows(_rows[i], size.Width, _cursorColumn) - 1;
                    oldHeight += WrappedRows(_rows[i], size.Width, int.MaxValue);
                }
            }
            var actual = measured ?? Math.Min(_cursorRow, size.Height - 1);
            _top = Math.Clamp(actual - cursorOffset, 0, size.Height - 1);
            ClearRows(frame, _top, _top + oldHeight, size.Height);
            _rows = [];
        }
        else
        {
            _top = Math.Clamp(_readCursorRow?.Invoke() ?? _top, 0, size.Height - 1);
        }
    }

    private static int WrappedRows(string line, int width, int columnsRemaining)
    {
        var rows = 1;
        var column = 0;
        var elements = StringInfo.GetTextElementEnumerator(Ansi.StripStyles(line));
        while (elements.MoveNext())
        {
            var cells = Math.Min(width, TextWidth.OfElement(elements.GetTextElement()));
            if (cells > columnsRemaining) break;
            if (column + cells > width)
            {
                rows++;
                column = 0;
            }
            column += cells;
            columnsRemaining -= cells;
        }
        return rows;
    }

    private static void ShiftViewportDown(StringBuilder frame, int from, int to, int bottom)
    {
        if (to <= from) return;
        SetScrollRegion(frame, from, bottom);
        Move(frame, from);
        for (var i = from; i < to; i++) frame.Append("\x1bM");
        frame.Append("\x1b[r");
    }

    private static void ScrollScreen(StringBuilder frame, int bottom, int rows)
    {
        if (rows == 0) return;
        Move(frame, bottom);
        for (var i = 0; i < rows; i++) frame.Append("\r\n");
    }

    private static void Paint(StringBuilder frame, string row, CliPalette? palette) =>
        frame.Append("\x1b[2K").Append(palette?.PaintRow(row) ?? row);

    private static void ClearRows(StringBuilder frame, int from, int to, int height)
    {
        for (var row = from; row < Math.Min(to, height); row++)
        {
            Move(frame, row);
            frame.Append("\x1b[2K");
        }
    }

    internal static void Move(StringBuilder frame, int row, int column = 0) =>
        frame.Append("\x1b[").Append(row + 1).Append(';').Append(column + 1).Append('H');

    private static void SetScrollRegion(StringBuilder frame, int first, int last) =>
        frame.Append("\x1b[").Append(first + 1).Append(';').Append(last + 1).Append('r');

    private void Write(StringBuilder frame)
    {
        if (frame.Length == 0) return;
        _output.Write(frame.Insert(0, "\x1b[?2026h").Append("\x1b[?2026l").ToString());
        _output.Flush();
    }
}
