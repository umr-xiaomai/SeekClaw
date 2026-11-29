using System.Globalization;
using System.Text.RegularExpressions;
using SeekClaw.Cli.Ui;

namespace SeekClaw.Cli.Tests;

/// <summary>Cell model for the renderer's VT subset. Native resize/reflow is exercised separately with ConPTY.</summary>
internal sealed class TerminalTestScreen(TerminalSize size) : StringWriter
{
    private static readonly Regex OutputToken = new(
        @"\x1b\[[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1bM|\r|\n|[^\x1b\r\n]+");
    private string?[][] _grid = CreateGrid(size);
    private int _row, _column, _scrollTop;
    private int _scrollBottom = size.Height - 1;
    public TerminalSize Size { get; private set; } = size;
    public string LastFrame { get; private set; } = "";
    public (int Row, int Column) Cursor => (_row, _column);
    public List<string> Scrollback { get; } = [];
    public string[] Viewport => _grid.Select(RowText).ToArray();
    public string Transcript => string.Join('\n', Scrollback.Concat(Viewport));

    public override void Flush()
    {
        LastFrame = GetStringBuilder().ToString();
        foreach (Match token in OutputToken.Matches(LastFrame))
        {
            var text = token.Value;
            if (text == "\r") _column = 0;
            else if (text == "\n") Index();
            else if (text == "\x1bM") ReverseIndex();
            else if (text.StartsWith("\x1b[", StringComparison.Ordinal)) ApplyCsi(text);
            else if (!text.StartsWith('\x1b')) Draw(text);
        }
        GetStringBuilder().Clear();
    }

    public void Resize(TerminalSize size)
    {
        var previous = _grid;
        _grid = CreateGrid(size);
        for (var row = 0; row < Math.Min(size.Height, Size.Height); row++)
            Array.Copy(previous[row], _grid[row], Math.Min(size.Width, Size.Width));
        Size = size;
        _scrollTop = 0;
        _scrollBottom = size.Height - 1;
        Move(_row, _column);
    }

    private void ApplyCsi(string sequence)
    {
        var fields = sequence[2..^1].Split(';');
        int Value(int index, int fallback = 1) =>
            index < fields.Length && int.TryParse(fields[index], out var value) ? value : fallback;
        switch (sequence[^1])
        {
            case 'H': Move(Value(0) - 1, Value(1) - 1); break;
            case 'A': Move(_row - Value(0), _column); break;
            case 'B': Move(_row + Value(0), _column); break;
            case 'C': Move(_row, _column + Value(0)); break;
            case 'D': Move(_row, _column - Value(0)); break;
            case 'K' when Value(0, 0) == 2: Array.Clear(_grid[_row]); break;
            case 'K' when _column < Size.Width: Array.Clear(_grid[_row], _column, Size.Width - _column); break;
            case 'K': break;
            case 'J' when Value(0, 0) == 3: Scrollback.Clear(); break;
            case 'J' when Value(0, 0) == 2: _grid = CreateGrid(Size); break;
            case 'r':
                _scrollTop = Value(0) - 1;
                _scrollBottom = Value(1, Size.Height) - 1;
                Move(0, 0);
                break;
            case 'm' or 'h' or 'l': break;
            default: throw new InvalidOperationException($"Unhandled VT command {sequence[1..]}");
        }
    }

    private void Draw(string text)
    {
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var grapheme = elements.GetTextElement();
            var width = TextWidth.OfElement(grapheme);
            if (width <= 0) continue;
            if (_column + width > Size.Width)
            {
                _column = 0;
                Index();
            }
            _grid[_row][_column++] = grapheme;
            for (var i = 1; i < width; i++) _grid[_row][_column++] = "";
        }
    }

    private void ReverseIndex()
    {
        if (_row != _scrollTop)
        {
            Move(_row - 1, _column);
            return;
        }
        Array.Copy(_grid, _scrollTop, _grid, _scrollTop + 1, _scrollBottom - _scrollTop);
        _grid[_scrollTop] = new string?[Size.Width];
    }

    private void Index()
    {
        if (_row != _scrollBottom)
        {
            Move(_row + 1, _column);
            return;
        }
        if (_scrollTop == 0) Scrollback.Add(RowText(_grid[0]));
        Array.Copy(_grid, _scrollTop + 1, _grid, _scrollTop, _scrollBottom - _scrollTop);
        _grid[_scrollBottom] = new string?[Size.Width];
    }

    private void Move(int row, int column) =>
        (_row, _column) = (Math.Clamp(row, 0, Size.Height - 1), Math.Clamp(column, 0, Size.Width - 1));
    private static string RowText(string?[] row) => string.Concat(row.Select(cell => cell ?? " ")).TrimEnd();
    private static string?[][] CreateGrid(TerminalSize size) =>
        Enumerable.Range(0, size.Height).Select(_ => new string?[size.Width]).ToArray();
}
