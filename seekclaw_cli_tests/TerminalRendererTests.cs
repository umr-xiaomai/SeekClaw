using System.Text.RegularExpressions;
using SeekClaw.Cli.Ui;
using SeekClaw.Runtime.Events;

namespace SeekClaw.Cli.Tests;

public sealed class TerminalRendererTests
{
    [Fact]
    public void SubAgentProgress_IdenticalEventsNeverRepaintOrEnterHistory()
    {
        var bus = new EventBus();
        using var screen = new TerminalTestScreen(new TerminalSize(90, 24));
        using var renderer = new TerminalRenderer(bus, new LiveRegion(screen), () => screen.Size);
        bus.Publish(new TurnStartedEvent("session", "prompt"));
        bus.Publish(new SubAgentStartedEvent("research-id", "researcher", "Find the relevant code"));
        bus.Publish(new SubAgentStartedEvent("review-id", "reviewer", "Review the relevant code"));
        bus.Publish(new SubAgentProgressEvent("review-id", "reviewer", "Thinking"));
        var responding = new SubAgentProgressEvent("research-id", "researcher", "Responding");
        var preparing = new SubAgentProgressEvent("research-id", "researcher", "Preparing tool call", "read_file");
        bus.Publish(responding);
        renderer.Flush();
        Assert.Single(Regex.Matches(screen.Transcript, "researcher\\] Responding"));
        var firstFrame = screen.LastFrame;
        for (var i = 0; i < 40; i++) bus.Publish(responding);
        renderer.Flush();
        Assert.Same(firstFrame, screen.LastFrame); // no terminal write for a duplicate snapshot
        for (var i = 0; i < 12; i++) bus.Publish(preparing);
        renderer.Flush();
        Assert.Single(Regex.Matches(screen.Transcript, "Preparing tool call"));
        Assert.Contains("reviewer] Thinking", screen.Transcript);
        Assert.DoesNotContain("Responding", screen.Transcript);
        Assert.DoesNotContain("\x1b[2K", screen.LastFrame);

        bus.Publish(new SubAgentCompletedEvent("research-id", "researcher", true, "Research completed", TimeSpan.Zero));
        bus.Publish(new SubAgentCompletedEvent("review-id", "reviewer", true, "Review completed", TimeSpan.Zero));
        bus.Publish(new TurnCompletedEvent("session", false, null));
        renderer.Flush();
        Assert.Single(Regex.Matches(screen.Transcript, "Research completed"));
        Assert.Single(Regex.Matches(screen.Transcript, "Review completed"));
        Assert.DoesNotContain("Preparing tool call", screen.Transcript);
        Assert.DoesNotContain("reviewer] Thinking", screen.Transcript);
    }

    [Fact]
    public void LiveRegion_ChangesOnlyTheDirtyCellsInsideAStyledRow()
    {
        using var screen = new TerminalTestScreen(new TerminalSize(80, 12));
        var region = new LiveRegion(screen);
        const string composer = "› editing";
        const string footer = "Edit • model";
        region.Update(null, ["progress: 1 of 9".Style(Ansi.Bold), composer, footer], screen.Size);
        region.Update(null, ["progress: 2 of 9".Style(Ansi.Bold), composer, footer], screen.Size);
        Assert.Equal("progress: 2 of 9", screen.Viewport[0]);
        Assert.DoesNotContain("progress:", screen.LastFrame);
        Assert.DoesNotContain("of 9", screen.LastFrame);
        Assert.DoesNotContain(composer, screen.LastFrame);
        Assert.DoesNotContain(footer, screen.LastFrame);
        Assert.DoesNotContain("\x1b[2K", screen.LastFrame);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(true, 9)]
    [InlineData(false, 2)]
    [InlineData(false, 9)]
    public void LiveRegion_InsertsHistoryInOrderAcrossBothTerminalModes(bool fullScreenScroll, int historyCount)
    {
        using var screen = new TerminalTestScreen(new TerminalSize(60, 7));
        var region = new LiveRegion(screen, 0, () => screen.Cursor.Row, fullScreenScroll);
        string[] composer = ["› editing", "footer"];
        region.Update(["shell history", "previous answer", "previous prompt", "previous tool", "previous result"], composer, screen.Size, 1, 4);
        var history = Enumerable.Range(1, historyCount).Select(i => $"committed {i}").ToArray();
        region.Update(history, composer, screen.Size, 1, 4);

        Assert.Equal(new[] { "shell history", "previous answer", "previous prompt", "previous tool", "previous result" }
            .Concat(history).Concat(composer), screen.Scrollback.Concat(screen.Viewport));
        Assert.Equal((5, 4), screen.Cursor);
        if (historyCount == 2)
        {
            Assert.DoesNotContain("› editing", screen.LastFrame);
            Assert.DoesNotContain("footer", screen.LastFrame);
        }
    }

    [Fact]
    public void LiveRegion_FitsCjkToPhysicalRowsAndUpdatesOnlyTheChangedLine()
    {
        var size = new TerminalSize(20, 12);
        using var screen = new TerminalTestScreen(size);
        var region = new LiveRegion(screen);
        var cjk = new string('你', 18).Style(Ansi.Cyan) + "\x1b[2J";

        region.Update(null, [cjk, "waiting"], size, cursorRowsBelow: 1, cursorColumn: 4);

        Assert.Equal(new string('你', 9) + "…", screen.Viewport[0]);
        Assert.Equal(19, Ansi.VisibleLength(screen.Viewport[0]));
        Assert.DoesNotContain("\x1b[2J", screen.LastFrame);
        Assert.Equal("waiting", screen.Viewport[1]);

        region.Update(null, [cjk, "working"], size, cursorRowsBelow: 1, cursorColumn: 4);

        Assert.DoesNotContain('你', screen.LastFrame);
        Assert.Equal(new string('你', 9) + "…", screen.Viewport[0]);
        Assert.Equal("working", screen.Viewport[1]);
        Assert.Equal((0, 4), screen.Cursor);
    }

    [Fact]
    public void LiveRegion_ChangingHeightKeepsUnchangedRows()
    {
        var output = new StringWriter();
        var region = new LiveRegion(output);
        var size = new TerminalSize(28, 12);
        region.Update(null, ["same prefix", "second"], size);

        output.GetStringBuilder().Clear();
        region.Update(null, ["same prefix", "second", "third"], size);
        Assert.Contains("third", output.ToString());
        Assert.DoesNotContain("same prefix", output.ToString());
        Assert.DoesNotContain("second", output.ToString());

        output.GetStringBuilder().Clear();
        region.Update(null, ["same prefix"], size);
        Assert.DoesNotContain("same prefix", output.ToString());
        Assert.Equal(2, Regex.Matches(output.ToString(), "\\x1b\\[2K").Count);
    }

    [Fact]
    public void LiveRegion_ResizeRemovesTheOldRowsAndLeavesTheCursorOnTheInput()
    {
        using var screen = new TerminalTestScreen(new TerminalSize(50, 20));
        var region = new LiveRegion(screen, 0, () => screen.Cursor.Row, fullScreenScroll: true);
        region.Update(null, ["", new string('你', 20), "old status", "› edit", "old footer"], screen.Size,
            cursorRowsBelow: 1, cursorColumn: 6);

        screen.Resize(new TerminalSize(20, 10));
        region.Update(null, ["new layout", "› edit", "new footer"], screen.Size,
            cursorRowsBelow: 1, cursorColumn: 6);

        Assert.Contains("new layout", screen.Viewport);
        Assert.DoesNotContain('你', screen.Transcript);
        Assert.DoesNotContain("old", screen.Transcript);
        Assert.Equal("› edit", screen.Viewport[screen.Cursor.Row]);
        Assert.Equal(6, screen.Cursor.Column);
        Assert.Equal("new footer", screen.Viewport[screen.Cursor.Row + 1]);
    }

    [Fact]
    public void LiveRegion_AppendsOnlyNewTextAndRepaintsAnExtendedGrapheme()
    {
        var output = new StringWriter();
        var region = new LiveRegion(output);
        var size = new TerminalSize(40, 12);
        var prefix = "• ".Style(Ansi.Dim) + "Answer";
        region.Update(null, [prefix], size);
        output.GetStringBuilder().Clear();

        region.Update(null, [prefix + " e"], size);

        Assert.Contains(" e", output.ToString());
        Assert.DoesNotContain("Answer", output.ToString());
        Assert.DoesNotContain("\x1b[2K", output.ToString());
        output.GetStringBuilder().Clear();

        region.Update(null, [prefix + " e\u0301"], size);
        Assert.Contains("e\u0301", output.ToString());
        Assert.DoesNotContain("Answer", output.ToString());
    }

    [Fact]
    public void LiveRegion_DoesNotSplitEmojiOrCombiningMarks()
    {
        const string text = "👩‍💻e\u0301abcd";
        Assert.Equal("👩‍💻e\u0301…", Ansi.StripStyles(Ansi.TruncateVisible(text.Style(Ansi.Bold), 4)));
    }

    [Fact]
    public void ParallelToolProgress_StaysWithTheToolThatProducedIt()
    {
        var bus = new EventBus();
        using var screen = new TerminalTestScreen(new TerminalSize(80, 24));
        using (var renderer = new TerminalRenderer(bus, new LiveRegion(screen), () => screen.Size))
        {
            bus.Publish(new TurnStartedEvent("session", "hello"));
            bus.Publish(new ToolCallStartedEvent("a", "first tool", ""));
            bus.Publish(new ToolCallProgressEvent("a", "first output"));
            bus.Publish(new ToolCallStartedEvent("b", "second tool", ""));
            bus.Publish(new ToolCallProgressEvent("b", "second output"));
            bus.Publish(new ToolCallCompletedEvent("a", "first tool", true, "first done", TimeSpan.Zero));
            bus.Publish(new ToolCallProgressEvent("b", " continued"));
            bus.Publish(new ToolCallCompletedEvent("b", "second tool", true, "second done", TimeSpan.Zero));
            bus.Publish(new TurnCompletedEvent("session", false, null));
            renderer.Flush();
        }

        var rendered = screen.Transcript;
        Assert.Contains("• Ran first tool\n  └ first output", rendered);
        Assert.Contains("• Ran second tool\n  └ second output continued", rendered);
    }

    [Fact]
    public void TerminalInteraction_LeavesQuietPollsAndInputOutOfScrollback()
    {
        var bus = new EventBus();
        var output = new StringWriter();
        using (var renderer = new TerminalRenderer(bus, output))
        {
            bus.Publish(new TurnStartedEvent("session", "prompt"));
            bus.Publish(new ToolCallStartedEvent("poll", "write_stdin", "session_id: terminal"));
            bus.Publish(new ToolCallCompletedEvent("poll", "write_stdin", true, "Command still running", TimeSpan.Zero)
            {
                Output = """{"status":"running","output":""}""",
            });
            bus.Publish(new ToolCallStartedEvent("input", "command_session", "text: input-marker")
            {
                ArgumentsJson = """{"action":"write","text":"input-marker"}""",
            });
            bus.Publish(new ToolCallCompletedEvent("input", "command_session", true, "Command still running", TimeSpan.Zero)
            {
                Output = """{"status":"running","output":"new terminal output"}""",
            });
            bus.Publish(new TurnCompletedEvent("session", false, null));
        }

        Assert.DoesNotContain("input-marker", output.ToString());
        Assert.DoesNotContain("Command still running", output.ToString());
        Assert.Single(Regex.Matches(output.ToString(), "new terminal output"));
    }

    [Fact]
    public void ConsecutiveReadCalls_FormASingleExplorationGroup()
    {
        var bus = new EventBus();
        using var screen = new TerminalTestScreen(new TerminalSize(80, 24));
        using (var renderer = new TerminalRenderer(bus, new LiveRegion(screen), () => screen.Size))
        {
            bus.Publish(new TurnStartedEvent("session", "prompt"));
            bus.Publish(new ToolCallStartedEvent("a", "read_file", "") { ArgumentsJson = """{"path":"first.cs"}""" });
            bus.Publish(new ToolCallCompletedEvent("a", "read_file", true, "first file contents", TimeSpan.Zero));
            bus.Publish(new ModelInvocationStartedEvent("provider", "model", 2));
            bus.Publish(new ToolCallStartedEvent("b", "read_file", "") { ArgumentsJson = """{"path":"second.cs"}""" });
            bus.Publish(new ToolCallCompletedEvent("b", "read_file", true, "second file contents", TimeSpan.Zero));
            bus.Publish(new AssistantMessageCompletedEvent("Done."));
            bus.Publish(new TurnCompletedEvent("session", false, null));
        }

        var rendered = screen.Transcript;
        Assert.Contains("• Explored\n  └ Read first.cs, second.cs", rendered);
        Assert.DoesNotContain("file contents", rendered);
    }

    [Fact]
    public void CompletedStream_PromotesTheUnchangedPreviewWithoutWritingTheAnswerAgain()
    {
        var bus = new EventBus();
        var output = new StringWriter();
        using (var renderer = new TerminalRenderer(bus, output))
        {
            bus.Publish(new TurnStartedEvent("session", "prompt"));
            bus.Publish(new AssistantTextDeltaEvent("Rendered answer"));
            renderer.Flush();
            Assert.Contains("Rendered answer", output.ToString());

            bus.Publish(new AssistantMessageCompletedEvent("Rendered answer"));
            bus.Publish(new TurnCompletedEvent("session", false, null));
            renderer.Flush();
        }

        Assert.Single(Regex.Matches(output.ToString(), "Rendered answer"));
    }

    [Fact]
    public void CompletedStream_ShowsTheLastTableRowWithoutATrailingNewline()
    {
        const string heading = "| Key | Value |\n| --- | --- |\n";
        const string finalRow = "| alpha | beta |";
        var bus = new EventBus();
        var output = new StringWriter();
        using var renderer = new TerminalRenderer(bus, output);
        bus.Publish(new TurnStartedEvent("session", "prompt"));
        bus.Publish(new AssistantTextDeltaEvent(heading + finalRow));
        renderer.Flush();
        Assert.DoesNotContain("alpha", output.ToString());

        bus.Publish(new AssistantMessageCompletedEvent(heading + finalRow));
        bus.Publish(new TurnCompletedEvent("session", false, null));
        renderer.Flush();
        Assert.Single(Regex.Matches(Ansi.StripStyles(output.ToString()), "alpha +beta"));
    }

    [Fact]
    public void StreamReset_DiscardsTheOldAttemptAndKeepsTheNewAnswer()
    {
        var bus = new EventBus();
        var output = new StringWriter();
        using (var renderer = new TerminalRenderer(bus, output))
        {
            bus.Publish(new TurnStartedEvent("session", "prompt"));
            bus.Publish(new ThinkingDeltaEvent("uncommitted reasoning"));
            bus.Publish(new ThinkingCompletedEvent());
            bus.Publish(new AssistantTextDeltaEvent("discarded draft"));
            renderer.Flush();
            output.GetStringBuilder().Clear();

            bus.Publish(new ProviderRetryEvent("test/model", 1, "response ended", TimeSpan.Zero));
            renderer.Flush();
            Assert.Contains("retry #1", output.ToString());
            Assert.DoesNotContain("discarded draft", output.ToString());

            bus.Publish(new AssistantStreamResetEvent("test/model", 15, 21));
            bus.Publish(new AssistantTextDeltaEvent("replacement"));
            renderer.Flush();
            bus.Publish(new AssistantMessageCompletedEvent("replacement"));
            bus.Publish(new TurnCompletedEvent("session", false, null));
        }

        var rendered = output.ToString();
        Assert.DoesNotContain("discarded draft", rendered);
        Assert.DoesNotContain("uncommitted reasoning", rendered);
        Assert.Single(Regex.Matches(rendered, "replacement"));
    }

    [Fact]
    public void LongStream_CanReviewEarlierPagesAndCommitsEveryRepeatedAndWrappedRowInOrder()
    {
        var bus = new EventBus();
        using var screen = new TerminalTestScreen(new TerminalSize(24, 7));
        using var renderer = new TerminalRenderer(bus, new LiveRegion(screen), () => screen.Size);
        renderer.WriteLine("prior transcript");
        renderer.SetInputFrame(new LineEditorFrame(["› editing", "footer"], 1, 9));
        bus.Publish(new TurnStartedEvent("session", "prompt"));
        const string repeated = "Shared paragraph";
        var head = $"{repeated}\n\n{repeated}\n\n";
        const string middleStart = "流水长句起点";
        var middle = middleStart + string.Concat(Enumerable.Repeat("甲乙丙丁戊己庚辛壬癸", 18));
        bus.Publish(new AssistantTextDeltaEvent(head + middle));
        renderer.Flush();
        var previousHistory = screen.Scrollback.ToArray();
        var previousCursor = screen.Cursor;

        const string ending = "接下来是最后一段";
        bus.Publish(new AssistantTextDeltaEvent(ending));
        renderer.Flush();
        Assert.Contains(ending, JoinAnswerRows(screen.Viewport));
        Assert.Contains("› editing", screen.Viewport);
        Assert.Contains("footer", screen.Viewport);
        Assert.Equal(previousCursor, screen.Cursor);
        Assert.Equal(previousHistory, screen.Scrollback);

        renderer.ScrollStreamPreview(-100);
        renderer.Flush();
        var firstPage = screen.Viewport;
        Assert.Equal(2, firstPage.Count(row => row.EndsWith(repeated, StringComparison.Ordinal)));
        Assert.DoesNotContain(ending, JoinAnswerRows(firstPage));
        Assert.Equal(previousCursor, screen.Cursor);

        renderer.ScrollStreamPreview(1);
        renderer.Flush();
        Assert.Contains(middleStart, JoinAnswerRows(screen.Viewport));
        Assert.Equal(previousHistory, screen.Scrollback);
        renderer.ScrollStreamPreview(0);
        renderer.Flush();
        Assert.Contains(ending, JoinAnswerRows(screen.Viewport));

        renderer.ScrollStreamPreview(-100);
        renderer.Flush();
        bus.Publish(new AssistantMessageCompletedEvent(head + middle + ending));
        bus.Publish(new TurnCompletedEvent("session", false, null));
        renderer.Flush();
        Assert.Equal(2, Regex.Matches(screen.Transcript, repeated).Count);
        var rows = screen.Scrollback.Concat(screen.Viewport).ToArray();
        var prior = Array.IndexOf(rows, "prior transcript");
        Assert.True(prior >= 0);
        Assert.Equal(repeated + repeated + middle + ending,
            JoinAnswerRows(rows.Skip(prior + 1).TakeWhile(row => row != "› editing")));
        Assert.Contains(screen.Scrollback, row => row.Contains("流水长句起点", StringComparison.Ordinal));
        Assert.DoesNotContain("› editing", screen.Scrollback);
        Assert.DoesNotContain("footer", screen.Scrollback);
        Assert.Equal("› editing", screen.Viewport[screen.Cursor.Row]);
    }

    [Fact]
    public void StreamRetry_AndResizePreserveCommittedHistoryAndDiscardOnlyTheFailedAttempt()
    {
        var bus = new EventBus();
        using var screen = new TerminalTestScreen(new TerminalSize(38, 8));
        using var renderer = new TerminalRenderer(bus, new LiveRegion(screen), () => screen.Size);
        renderer.SubmitInput("old prompt");
        bus.Publish(new TurnStartedEvent("prior", "old prompt"));
        bus.Publish(new AssistantMessageCompletedEvent("old answer"));
        bus.Publish(new TurnCompletedEvent("prior", false, null));
        renderer.Flush();
        foreach (var row in Enumerable.Range(1, 8)) renderer.WriteLine($"old notice {row}");
        renderer.Flush();
        Assert.Contains(screen.Scrollback, row => row.Contains("old answer", StringComparison.Ordinal));
        var committed = screen.Scrollback.ToArray();

        renderer.SetInputFrame(new LineEditorFrame(["› editing", "footer"], 1, 9));
        bus.Publish(new TurnStartedEvent("session", "new prompt"));
        var abandoned = "abandoned head\n\n" + string.Concat(Enumerable.Repeat("abandoned line\n\n", 12));
        bus.Publish(new AssistantTextDeltaEvent(abandoned));
        renderer.Flush();
        Assert.Contains("abandoned line", string.Join('\n', screen.Viewport));
        Assert.DoesNotContain(screen.Scrollback, row => row.Contains("abandoned", StringComparison.Ordinal));
        renderer.ScrollStreamPreview(-100);
        renderer.Flush();
        Assert.Contains(screen.Viewport, row => row.EndsWith("abandoned head", StringComparison.Ordinal));
        Assert.Equal("› editing", screen.Viewport[screen.Cursor.Row]);

        bus.Publish(new ProviderRetryEvent("test/model", 1, "response ended", TimeSpan.Zero));
        renderer.Flush();
        Assert.DoesNotContain("abandoned", screen.Transcript);
        Assert.Contains("retry #1", string.Join('\n', screen.Viewport));
        bus.Publish(new AssistantStreamResetEvent("test/model", 15, 21));
        const string replacement = "replacement ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        bus.Publish(new AssistantTextDeltaEvent(replacement));
        renderer.Flush();
        Assert.Single(screen.Viewport, row => row.Contains("ABCDEFG", StringComparison.Ordinal));

        screen.Resize(new TerminalSize(16, 8));
        renderer.RequestResize();
        renderer.Flush();
        Assert.Contains("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", JoinAnswerRows(screen.Viewport));
        Assert.DoesNotContain(screen.Viewport, row => row.Contains("ABCDEFGHIJKLMN", StringComparison.Ordinal));
        Assert.Equal("› editing", screen.Viewport[screen.Cursor.Row]);
        Assert.Equal(9, screen.Cursor.Column);
        Assert.Equal(committed, screen.Scrollback.Take(committed.Length));

        bus.Publish(new AssistantMessageCompletedEvent(replacement));
        bus.Publish(new TurnCompletedEvent("session", false, null));
        renderer.Flush();
        Assert.Single(Regex.Matches(screen.Transcript, "old prompt"));
        Assert.Single(Regex.Matches(screen.Transcript, "old answer"));
        Assert.Single(Regex.Matches(screen.Transcript, "replacement"));
        Assert.DoesNotContain("abandoned", screen.Transcript);
        Assert.Single(Regex.Matches(screen.Transcript, "retry #1"));
        Assert.True(screen.Transcript.IndexOf("retry #1", StringComparison.Ordinal) <
                    screen.Transcript.IndexOf("replacement", StringComparison.Ordinal));
        Assert.DoesNotContain("› editing", screen.Scrollback);
    }

    private static string JoinAnswerRows(IEnumerable<string> rows) =>
        string.Concat(rows.Select(row => row.TrimStart(' ', '•', '›').TrimStart()));

    [Fact]
    public void LiveRegion_PromotesOnlyTheMatchingPrefixAndLeavesUnchangedInputAlone()
    {
        var output = new StringWriter();
        var region = new LiveRegion(output);
        var size = new TerminalSize(40, 12);
        region.Update(null, ["first answer row", "tail", "› composer"], size);
        output.GetStringBuilder().Clear();

        region.Update(["first answer row"], ["tail", "› composer"], size);

        Assert.Equal("", output.ToString());
    }

    [Fact]
    public void CompletedTurn_RendersOnlyTheTurnBoundaryDivider()
    {
        var bus = new EventBus();
        var output = new StringWriter();

        using (var renderer = new TerminalRenderer(bus, output, showTurnDividers: true))
        {
            bus.Publish(new TurnStartedEvent("session", "hello"));
            bus.Publish(new ThinkingDeltaEvent("A short thought."));
            bus.Publish(new ThinkingCompletedEvent());
            bus.Publish(new AssistantMessageCompletedEvent("Hello."));
            bus.Publish(new TurnCompletedEvent("session", false, null));
            renderer.Flush();
        }

        var rendered = output.ToString();
        Assert.DoesNotContain("═══", rendered);
        Assert.DoesNotContain("A short thought.", rendered);
        Assert.Single(Regex.Matches(rendered, "─{20,}").Cast<Match>());
    }
}
