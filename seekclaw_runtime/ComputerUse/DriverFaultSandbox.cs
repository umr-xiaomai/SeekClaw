namespace SeekClaw.Runtime.ComputerUse;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SeekClaw.Runtime.ComputerUse.Abstractions;

/// <summary>
/// Isolates managed driver failures and requests cooperative cancellation on deadline.
/// Repeated failures trip a circuit breaker.
/// </summary>
public sealed class DriverFaultSandbox : IComputerDriver, IScreenCapture, IInputController, IWindowManager, IAccessibilityProvider
{
    private readonly IComputerDriver _inner;
    private readonly int _maxConsecutiveFailures;
    private readonly TimeSpan? _inputTimeoutOverride;
    private readonly SemaphoreSlim _inputGate = new(1);

    public DriverFaultSandbox(IComputerDriver inner, int maxConsecutiveFailures = 5)
        : this(inner, maxConsecutiveFailures, null) { }

    internal DriverFaultSandbox(IComputerDriver inner, int maxConsecutiveFailures, TimeSpan? inputTimeoutOverride)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _maxConsecutiveFailures = Math.Max(1, maxConsecutiveFailures);
        _inputTimeoutOverride = inputTimeoutOverride;
    }

    private int _consecutiveFailures;
    private int _totalFailures;
    private bool _isCircuitTripped;

    public string PlatformName => _inner.PlatformName;
    public int ConsecutiveFailures => _consecutiveFailures;
    public int TotalFailures => _totalFailures;
    public bool IsCircuitTripped => _isCircuitTripped;

    public IScreenCapture ScreenCapture => this;
    public IInputController InputController => this;
    public IWindowManager WindowManager => this;
    public IAccessibilityProvider AccessibilityProvider => this;

    public DriverCapabilities GetCapabilities()
    {
        try
        {
            return _inner.GetCapabilities();
        }
        catch (Exception ex)
        {
            RecordFailure();
            return new DriverCapabilities(
                CanCapture: false,
                CanInspectUiTree: false,
                CanClick: false,
                CanType: false,
                CanScroll: false,
                IsNonIntrusive: true,
                PlatformName: _inner.PlatformName,
                DriverDescription: $"Sandboxed driver (error reading capabilities: {ex.Message})");
        }
    }

    public bool SupportsLiveCaptureGeometry => _inner.ScreenCapture.SupportsLiveCaptureGeometry;
    public ScreenMetrics? GetLiveCaptureGeometry()
    {
        if (_isCircuitTripped) return null;
        try { return _inner.ScreenCapture.GetLiveCaptureGeometry(); }
        catch (Exception)
        {
            RecordFailure();
            return null;
        }
    }

    public ScreenMetrics GetScreenMetrics()
    {
        try
        {
            return _inner.ScreenCapture.GetScreenMetrics();
        }
        catch
        {
            return ScreenMetrics.Default;
        }
    }

    public ScreenCapture? LastCapture
    {
        get
        {
            try
            {
                return _inner.ScreenCapture.LastCapture;
            }
            catch
            {
                return null;
            }
        }
    }

    public async Task<ScreenCapture?> CaptureScreenAsync(int monitorIndex, CancellationToken ct)
    {
        if (_isCircuitTripped) return null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            var result = await _inner.ScreenCapture.CaptureScreenAsync(monitorIndex, timeoutCts.Token).ConfigureAwait(false);
            timeoutCts.Token.ThrowIfCancellationRequested();
            RecordSuccess();
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            RecordFailure();
            return null;
        }
    }

    public async Task<UiHierarchyResult> GetVisualElementsAsync(CancellationToken ct)
    {
        if (_isCircuitTripped)
        {
            return UiHierarchyResult.Failed("Driver circuit breaker is open due to repeated failures.");
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            var result = await _inner.AccessibilityProvider.GetVisualElementsAsync(timeoutCts.Token).ConfigureAwait(false);
            timeoutCts.Token.ThrowIfCancellationRequested();
            if (result.Success)
            {
                RecordSuccess();
            }
            else
            {
                RecordFailure();
            }
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordFailure();
            return UiHierarchyResult.Failed($"Driver sandbox captured inspection exception: {ex.Message}");
        }
    }

    public Task<ActionResult> ClickAsync(int x, int y, MouseButton button, int clickCount, CancellationToken ct) =>
        RunInputAsync("click", TimeSpan.FromSeconds(10), token => _inner.InputController.ClickAsync(x, y, button, clickCount, token), ct);

    public Task<ActionResult> DragAsync(DesktopDragRequest drag, CancellationToken ct) =>
        RunInputAsync("drag", TimeSpan.FromSeconds(10), token => _inner.InputController.DragAsync(drag, token), ct);

    public Task<ActionResult> MoveMouseAsync(int x, int y, CancellationToken ct) =>
        RunInputAsync("move", TimeSpan.FromSeconds(5), token => _inner.InputController.MoveMouseAsync(x, y, token), ct);

    public Task<ActionResult> TypeTextAsync(string text, CancellationToken ct) =>
        RunInputAsync("type", TimeSpan.FromSeconds(15), token => _inner.InputController.TypeTextAsync(text, token), ct);

    public Task<ActionResult> SendKeyAsync(string keyCombo, CancellationToken ct) =>
        RunInputAsync("key", TimeSpan.FromSeconds(10), token => _inner.InputController.SendKeyAsync(keyCombo, token), ct);

    public Task<ActionResult> ScrollAsync(int x, int y, int deltaX, int deltaY, CancellationToken ct) =>
        RunInputAsync("scroll", TimeSpan.FromSeconds(10), token => _inner.InputController.ScrollAsync(x, y, deltaX, deltaY, token), ct);

    private async Task<ActionResult> RunInputAsync(string action, TimeSpan timeout,
        Func<CancellationToken, Task<ActionResult>> execute, CancellationToken ct)
    {
        await _inputGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_isCircuitTripped) return ActionResult.Failed("Driver circuit breaker is open.", action);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(_inputTimeoutOverride ?? timeout);
            // Keep holding the gate until the driver really returns, including cancellation cleanup.
            var result = await execute(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            if (result.Success) RecordSuccess(); else RecordFailure();
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            RecordFailure();
            return ActionResult.Failed($"Desktop driver canceled '{action}' before completing it.", action);
        }
        catch (Exception ex)
        {
            RecordFailure();
            return ActionResult.Failed($"'{action}' failed due to driver exception: {ex.Message}", action);
        }
        finally { _inputGate.Release(); }
    }

    public bool SupportsForegroundIdentity => _inner.WindowManager.SupportsForegroundIdentity;

    public async Task<string?> GetActiveWindowIdentityAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_isCircuitTripped) return null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var identity = await _inner.WindowManager.GetActiveWindowIdentityAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return identity;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            RecordFailure();
            return null;
        }
    }

    public async Task<string?> GetActiveWindowTitleAsync(CancellationToken ct)
    {
        if (_isCircuitTripped) return null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            var result = await _inner.WindowManager.GetActiveWindowTitleAsync(timeoutCts.Token).ConfigureAwait(false);
            timeoutCts.Token.ThrowIfCancellationRequested();
            RecordSuccess();
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            RecordFailure();
            return null;
        }
    }

    public async Task<IReadOnlyList<WindowInfo>> ListWindowsAsync(CancellationToken ct)
    {
        if (_isCircuitTripped) return Array.Empty<WindowInfo>();

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            var result = await _inner.WindowManager.ListWindowsAsync(timeoutCts.Token).ConfigureAwait(false);
            timeoutCts.Token.ThrowIfCancellationRequested();
            RecordSuccess();
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            RecordFailure();
            return Array.Empty<WindowInfo>();
        }
    }

    public async Task<bool> FocusWindowAsync(string titleOrId, CancellationToken ct)
    {
        var result = await RunInputAsync("focus_window", TimeSpan.FromSeconds(5), async token =>
            await _inner.WindowManager.FocusWindowAsync(titleOrId, token).ConfigureAwait(false)
                ? ActionResult.Ok("Window focused.")
                : ActionResult.Failed("Window could not be focused."), ct).ConfigureAwait(false);
        return result.Success;
    }

    public void ResetCircuit()
    {
        _consecutiveFailures = 0;
        _isCircuitTripped = false;
    }

    private void RecordSuccess()
    {
        _consecutiveFailures = 0;
    }

    private void RecordFailure()
    {
        _consecutiveFailures++;
        _totalFailures++;
        if (_consecutiveFailures >= _maxConsecutiveFailures)
        {
            _isCircuitTripped = true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Silently absorb disposal failures in sandbox
        }
    }
}
