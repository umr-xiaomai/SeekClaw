using SeekClaw.Runtime.ComputerUse;
using SeekClaw.Runtime.ComputerUse.Drivers.Windows;
using static SeekClaw.Runtime.ComputerUse.Drivers.Windows.WindowsDriver.Win32;

namespace SeekClaw.Tests;

public sealed class WindowsDragTests
{
    private static readonly DesktopDragRequest Drag = new((-200, 140), (-10, 210), "app", ScreenMetrics.Default);

    [Fact]
    public async Task HoldsButtonAcrossInterpolatedPhysicalMotionAndReleasesAtDestination()
    {
        var fixture = new DragFixture();

        var result = await fixture.ExecuteAsync();

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { (MOUSEEVENTF_LEFTDOWN, Drag.Start), (MOUSEEVENTF_LEFTUP, Drag.Destination) }, fixture.Input);
        Assert.Equal(Drag.Start, fixture.Moves[0]);
        Assert.All(fixture.Moves.Skip(1), point => Assert.InRange(point.X, Drag.Start.X + 1, Drag.Destination.X));
        Assert.True(fixture.Moves.Count > 2);
    }

    [Theory]
    [InlineData("foreground")]
    [InlineData("geometry")]
    [InlineData("other-window")]
    [InlineData("monitor-gap")]
    [InlineData("button-already-held")]
    [InlineData("changed-after-positioning")]
    [InlineData("press-rejected")]
    public async Task RefusesAnUnverifiedPress(string reason)
    {
        var fixture = new DragFixture();
        switch (reason)
        {
            case "foreground": fixture.Foreground = "new app"; break;
            case "geometry": fixture.Geometry = ScreenMetrics.Default with { OriginX = 50 }; break;
            case "other-window": fixture.HitTest = point => new("control", point == Drag.Destination ? "other" : "app"); break;
            case "monitor-gap": fixture.OnMonitor = point => point.X is < -150 or > -50; break;
            case "button-already-held": fixture.LeftButtonHeld = true; break;
            case "changed-after-positioning": fixture.OnMove = _ => { fixture.Foreground = "new app"; return true; }; break;
            case "press-rejected": fixture.OnSend = _ => false; break;
        }

        Assert.False((await fixture.ExecuteAsync()).Success);
        if (reason == "press-rejected") Assert.Equal(MOUSEEVENTF_LEFTDOWN, Assert.Single(fixture.Input).Flag);
        else Assert.Empty(fixture.Input);
    }

    [Theory]
    [InlineData("cursor")]
    [InlineData("foreground")]
    [InlineData("movement-failed")]
    [InlineData("exception")]
    [InlineData("cancellation")]
    [InlineData("release-rejected")]
    public async Task CleansUpAcceptedPressOnEveryExit(string reason)
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new DragFixture();
        fixture.OnSend = flag =>
        {
            if (flag == MOUSEEVENTF_LEFTUP) return reason != "release-rejected";
            switch (reason)
            {
                case "cursor": fixture.Cursor = (-100, 35); break;
                case "foreground": fixture.Foreground = "new app"; break;
                case "movement-failed": fixture.OnMove = _ => false; break;
                case "exception": fixture.OnMove = _ => throw new InvalidOperationException("simulated motion failure"); break;
                case "cancellation": cancellation.Cancel(); break;
            }
            return true;
        };

        if (reason == "exception") await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.ExecuteAsync());
        else if (reason == "cancellation") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.ExecuteAsync(cancellation.Token));
        else Assert.False((await fixture.ExecuteAsync()).Success);

        uint[] expected = reason == "release-rejected"
            ? [MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP, MOUSEEVENTF_LEFTUP]
            : [MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP];
        Assert.Equal(expected, fixture.Input.Select(item => item.Flag));
    }

    private sealed class DragFixture
    {
        public (int X, int Y) Cursor { get; set; }
        public string Foreground { get; set; } = "app";
        public bool LeftButtonHeld { get; set; }
        public ScreenMetrics Geometry { get; set; } = ScreenMetrics.Default;
        public Func<(int X, int Y), WindowsDriver.DragHit?> HitTest { get; set; } = point =>
            new(point == Drag.Destination ? "destination control" : "source control", "app");
        public Func<(int X, int Y), bool> OnMonitor { get; set; } = _ => true;
        public Func<(int X, int Y), bool> OnMove { get; set; } = _ => true;
        public Func<uint, bool> OnSend { get; set; } = _ => true;
        public List<(uint Flag, (int X, int Y) Point)> Input { get; } = [];
        public List<(int X, int Y)> Moves { get; } = [];

        public Task<ActionResult> ExecuteAsync(CancellationToken ct = default) => WindowsDriver.DragWithinWindowAsync(
            Drag, ct, () => Cursor, () => Foreground, HitTest, OnMonitor, point =>
            {
                if (!OnMove(point)) return false;
                Moves.Add(point);
                Cursor = point;
                return true;
            }, () => LeftButtonHeld, flag =>
            {
                Input.Add((flag, Cursor));
                return OnSend(flag);
            }, () => Geometry);
    }
}
