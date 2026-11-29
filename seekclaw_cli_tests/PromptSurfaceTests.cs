using SeekClaw.Cli.Ui;

namespace SeekClaw.Cli.Tests;

public sealed class PromptSurfaceTests
{
    [Fact]
    public void SubmittedMultilinePrompt_WrapsAtCommitWidthWithIndentAndIsTakenOnce()
    {
        var history = new TerminalHistory();
        history.AddPrompt("甲乙丙丁戊己\r\nsecond line", 8, CliPalette.Default);

        var rows = history.TakePending();
        var text = rows.Select(Ansi.StripStyles).Select(row => row.TrimEnd());

        Assert.Equal(["", "› 甲乙丙丁", "  戊己", "  second l", "  ine", ""], text);
        Assert.All(rows, row => Assert.InRange(Ansi.VisibleLength(row), 0, 10));
        Assert.Empty(history.TakePending());
    }
}
