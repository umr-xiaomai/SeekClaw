using System.Text.RegularExpressions;
using SeekClaw.Cli.Ui;
using SeekClaw.Runtime.Events;

namespace SeekClaw.Cli.Tests;

public sealed class TerminalCompactionRecoveryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoveryRetractsDraftAndPreservesCommittedTools(bool resumes)
    {
        var bus = new EventBus();
        using var screen = new TerminalTestScreen(new TerminalSize(100, 24));
        using var renderer = new TerminalRenderer(bus, new LiveRegion(screen), () => screen.Size);
        bus.Publish(new TurnStartedEvent("session", "prompt"));
        bus.Publish(new ToolCallStartedEvent("tool-call", "edit_file", "path=sample.txt"));
        bus.Publish(new ToolCallCompletedEvent("tool-call", "edit_file", true, "saved sample", TimeSpan.Zero));
        bus.Publish(new AssistantTextDeltaEvent("Speculative answer that failed"));
        renderer.Flush();
        Assert.Contains("Speculative answer", string.Join('\n', screen.Viewport));

        bus.Publish(new AssistantStreamResetEvent("test/model", 30, 0, ContextCompactionRetry: true));
        bus.Publish(new StatusEvent("Compacting context"));
        bus.Publish(new StatusEvent("Context budget", "Protected history is above the compaction target."));
        bus.Publish(new StatusEvent("Thinking"));
        renderer.Flush();
        Assert.DoesNotContain("Speculative answer", screen.Transcript);
        Assert.Contains("Compacting context and retrying", string.Join('\n', screen.Viewport));

        if (resumes)
        {
            bus.Publish(new AssistantTextDeltaEvent("Recovered answer"));
            renderer.Flush();
            Assert.Contains("Recovered answer", string.Join('\n', screen.Viewport));
            Assert.DoesNotContain("Compacting context and retrying", string.Join('\n', screen.Viewport));
        }
        bus.Publish(new TurnCompletedEvent("session", false, null));
        renderer.Flush();
        Assert.DoesNotContain("Compacting context and retrying", screen.Transcript);
        Assert.Single(Regex.Matches(screen.Transcript, "saved sample"));
        Assert.Single(Regex.Matches(screen.Transcript, "Protected history is above the compaction target"));
        Assert.Equal(resumes ? 1 : 0, Regex.Matches(screen.Transcript, "Recovered answer").Count);
    }
}
