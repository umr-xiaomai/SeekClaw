namespace SeekClaw.Runtime.ComputerUse.Abstractions;

using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Single-responsibility contract for display and window capture (Perception).
/// </summary>
public interface IScreenCapture
{
    Task<ScreenCapture?> CaptureScreenAsync(int monitorIndex, CancellationToken ct);
    // Optional live metrics for validating that an observed desktop has not changed.
    bool SupportsLiveCaptureGeometry => false;
    ScreenMetrics? GetLiveCaptureGeometry() => null;
    ScreenMetrics GetScreenMetrics() => ScreenMetrics.Default;
    ScreenCapture? LastCapture => null;
}
