using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Tools;

namespace SeekClaw.Runtime.ComputerUse;

/// <summary>Serializes access to a physical desktop driver and owns only observation geometry, never image bytes.</summary>
internal sealed class ComputerUseSession(IComputerDriver driver)
{
    private static readonly ConditionalWeakTable<IComputerDriver, ComputerUseSession> Sessions = new();
    private readonly SemaphoreSlim _gate = new(1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<ObservationOwner, Observation?> _observations = new();
    private readonly object _lifecycle = new();
    private Task? _close;

    internal static ComputerUseSession For(IComputerDriver driver) => Sessions.GetValue(driver, d => new(d));

    internal async Task<ToolResult> ExecuteAsync(Func<CancellationToken, Task<ToolResult>> execute, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            return await execute(linked.Token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal Task CloseAsync()
    {
        lock (_lifecycle) return _close ??= CloseCoreAsync();
    }

    private async Task CloseCoreAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _observations.Clear();
            await driver.DisposeAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal static ObservationOwner? GetOwner(ToolContext context) =>
        string.IsNullOrWhiteSpace(context.SessionId) ? null : new(
            (context.SessionWorkspace ?? context.Workspace).Root,
            context.SessionId,
            context.SubAgentDepth > 0 ? context.Owner : null);

    internal (bool Known, Observation? Frame) GetObservation(ObservationOwner? owner) =>
        owner is { } key && _observations.TryGetValue(key, out var frame) ? (true, frame) : (false, null);

    internal void InvalidateObservation(ObservationOwner? owner)
    {
        if (owner is { } key && _observations.ContainsKey(key)) _observations[key] = null;
    }

    internal void InvalidateOtherObservations(ObservationOwner? owner)
    {
        foreach (var key in _observations.Keys)
        {
            if (key != owner) _observations[key] = null;
        }
    }

    internal async Task<(ScreenCapture? Capture, Observation? Frame, string? Error)> CaptureAsync(
        ObservationOwner? owner, CancellationToken ct)
    {
        InvalidateObservation(owner);
        ct.ThrowIfCancellationRequested();
        var screen = driver.ScreenCapture;
        var windows = driver.WindowManager;
        var geometry = screen.SupportsLiveCaptureGeometry ? screen.GetLiveCaptureGeometry() : null;
        var target = windows.SupportsForegroundIdentity
            ? await windows.GetActiveWindowIdentityAsync(ct).ConfigureAwait(false) : null;
        var capture = await driver.CaptureScreenAsync(0, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (capture is null || capture.Bytes.Length == 0 || capture.Width <= 0 || capture.Height <= 0)
            return (null, null, "The driver did not return a screenshot.");

        if (screen.SupportsLiveCaptureGeometry && (geometry != screen.GetLiveCaptureGeometry() || (geometry is not null
                && (geometry.PhysicalWidth != capture.EffectivePhysicalWidth || geometry.PhysicalHeight != capture.EffectivePhysicalHeight
                    || geometry.OriginX != capture.OriginX || geometry.OriginY != capture.OriginY))))
            return (null, null, "The screen geometry changed during capture. Take another screenshot.");
        if (windows.SupportsForegroundIdentity && !string.Equals(target,
                await windows.GetActiveWindowIdentityAsync(ct).ConfigureAwait(false), StringComparison.Ordinal))
            return (null, null, "The foreground window changed during capture. Take another screenshot.");
        ct.ThrowIfCancellationRequested();

        var frame = new Observation(owner is null ? null : Guid.NewGuid().ToString("N"), capture.Width, capture.Height,
            capture.EffectivePhysicalWidth, capture.EffectivePhysicalHeight, capture.OriginX, capture.OriginY,
            screen.SupportsLiveCaptureGeometry, geometry, windows.SupportsForegroundIdentity, target);
        if (owner is { } key)
        {
            // Bound retained geometry over the lifetime of a runtime with many conversations.
            _observations.Remove(key);
            if (_observations.Count == 64) _observations.Remove(_observations.Keys.First());
            _observations.Add(key, frame);
        }
        return (capture, frame, null);
    }

    internal async Task<string?> ValidateAsync(Observation frame, CancellationToken ct)
    {
        if (frame.SupportsLiveGeometry && (frame.LiveGeometry is null || frame.LiveGeometry != driver.ScreenCapture.GetLiveCaptureGeometry()))
            return "The screen geometry changed or is unavailable. Take another screenshot before sending input.";
        if (frame.SupportsForeground && (frame.ForegroundIdentity is null || !string.Equals(frame.ForegroundIdentity,
                await driver.WindowManager.GetActiveWindowIdentityAsync(ct).ConfigureAwait(false), StringComparison.Ordinal)))
            return "The foreground window changed or is unavailable. Take another screenshot before sending input.";
        return null;
    }

    internal readonly record struct ObservationOwner(string WorkspaceRoot, string SessionId, string? SubAgentOwner);

    internal sealed record Observation(string? Id, int ImageWidth, int ImageHeight, int ScreenWidth,
        int ScreenHeight, int OriginX, int OriginY, bool SupportsLiveGeometry, ScreenMetrics? LiveGeometry,
        bool SupportsForeground, string? ForegroundIdentity)
    {
        internal string Describe() => $"Screenshot {ImageWidth}x{ImageHeight} pixels maps to screen rectangle " +
            $"({OriginX}, {OriginY}, {ScreenWidth}x{ScreenHeight})." +
            (Id is null ? "" : $" Pass observation_id '{Id}' with screenshot-relative coordinates.") +
            (SupportsForeground
                ? (ForegroundIdentity is null ? " The foreground target is unavailable. Screenshot-bound input is blocked." : "")
                : " This driver cannot verify foreground changes.") +
            (SupportsLiveGeometry
                ? (LiveGeometry is null ? " Live screen geometry is unavailable. Screenshot-bound input is blocked." : "")
                : " This driver cannot verify live screen geometry changes.");

        internal JsonObject ToJson() => new()
        {
            ["observation_id"] = Id,
            ["image_width"] = ImageWidth, ["image_height"] = ImageHeight,
            ["screen_width"] = ScreenWidth, ["screen_height"] = ScreenHeight,
            ["screen_origin_x"] = OriginX, ["screen_origin_y"] = OriginY,
            ["foreground_binding"] = BindingStatus(SupportsForeground, ForegroundIdentity is not null),
            ["geometry_binding"] = BindingStatus(SupportsLiveGeometry, LiveGeometry is not null)
        };

        private static string BindingStatus(bool supported, bool bound) =>
            supported ? (bound ? "bound" : "unavailable") : "unsupported";

        internal bool TryMap(int x, int y, out (int X, int Y) point)
        {
            point = default;
            if (x < 0 || x >= ImageWidth || y < 0 || y >= ImageHeight) return false;
            var screenX = OriginX + (long)x * ScreenWidth / ImageWidth;
            var screenY = OriginY + (long)y * ScreenHeight / ImageHeight;
            if (screenX is < int.MinValue or > int.MaxValue || screenY is < int.MinValue or > int.MaxValue)
                return false;
            point = ((int)screenX, (int)screenY);
            return true;
        }
    }
}
