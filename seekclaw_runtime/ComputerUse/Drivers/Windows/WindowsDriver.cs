using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using SeekClaw.Runtime.ComputerUse.Abstractions;

namespace SeekClaw.Runtime.ComputerUse.Drivers.Windows;

/// <summary>
/// Native Windows driver utilizing Win32 APIs, GDI+, and Window enumeration.
/// Provides low-overhead screen capture, high-fidelity input injection, and structural UI inspection.
/// </summary>
public sealed class WindowsDriver : IComputerDriver, IScreenCapture, IInputController, IWindowManager, IAccessibilityProvider
{
    public string PlatformName => "WindowsNative";

    public IScreenCapture ScreenCapture => this;
    public IInputController InputController => this;
    public IWindowManager WindowManager => this;
    public IAccessibilityProvider AccessibilityProvider => this;

    public DriverCapabilities GetCapabilities() => new(
        CanCapture: true,
        CanInspectUiTree: true,
        CanClick: true,
        CanType: true,
        CanScroll: true,
        IsNonIntrusive: false,
        PlatformName: PlatformName,
        DriverDescription: "Windows native Win32 input injection, GDI+ capture, and control-tree inspection")
    { CanDrag = OperatingSystem.IsWindows() };

    private static bool _dpiAwarenessInitialized;
    private static readonly object _dpiLock = new();
    private ScreenCapture? _lastCapture;

    public ScreenCapture? LastCapture => _lastCapture;

    static WindowsDriver()
    {
        EnsureDpiAwareness();
    }

    public static void EnsureDpiAwareness()
    {
        if (_dpiAwarenessInitialized || !OperatingSystem.IsWindows()) return;
        lock (_dpiLock)
        {
            if (_dpiAwarenessInitialized) return;
            try
            {
                // Try PerMonitorV2 (Windows 10 1703+)
                if (!Win32.SetProcessDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                {
                    // Fallback to PerMonitorV1 (Windows 8.1+)
                    if (!Win32.SetProcessDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE))
                    {
                        // Fallback to system DPI aware (Windows Vista+)
                        Win32.SetProcessDPIAware();
                    }
                }
            }
            catch
            {
                try { Win32.SetProcessDPIAware(); } catch { }
            }
            finally
            {
                _dpiAwarenessInitialized = true;
            }
        }
    }

    // Window rectangles and GDI capture should use the same physical coordinate space even
    // when the hosting process already selected a different DPI mode.
    private readonly struct DesktopDpiScope(IntPtr previousContext) : IDisposable
    {
        public static DesktopDpiScope Enter()
        {
            try
            {
                var previous = Win32.SetThreadDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
                if (previous == IntPtr.Zero)
                    previous = Win32.SetThreadDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE);
                return new(previous);
            }
            catch (EntryPointNotFoundException) { return default; }
        }

        public void Dispose()
        {
            if (previousContext != IntPtr.Zero) Win32.SetThreadDpiAwarenessContext(previousContext);
        }
    }

    public bool SupportsLiveCaptureGeometry => OperatingSystem.IsWindows();
    public ScreenMetrics? GetLiveCaptureGeometry() => ReadScreenMetrics();
    public ScreenMetrics GetScreenMetrics() => ReadScreenMetrics() ?? ScreenMetrics.Default;

    private static ScreenMetrics? ReadScreenMetrics()
    {
        if (!OperatingSystem.IsWindows()) return null;
        EnsureDpiAwareness();
        using var dpi = DesktopDpiScope.Enter();

        var hdc = Win32.GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero) return null;

        try
        {
            var physW = Win32.GetDeviceCaps(hdc, Win32.DESKTOPHORZRES);
            var physH = Win32.GetDeviceCaps(hdc, Win32.DESKTOPVERTRES);
            var logPixelsX = Win32.GetDeviceCaps(hdc, Win32.LOGPIXELSX);

            if (physW <= 0 || physH <= 0)
            {
                physW = Win32.GetSystemMetrics(Win32.SM_CXSCREEN);
                physH = Win32.GetSystemMetrics(Win32.SM_CYSCREEN);
            }

            if (physW <= 0 || physH <= 0) return null;
            var scale = logPixelsX > 0 ? (double)logPixelsX / 96.0 : 1.0;
            if (scale < 0.5 || scale > 5.0) scale = 1.0;

            var logicalW = (int)Math.Round(physW / scale);
            var logicalH = (int)Math.Round(physH / scale);

            return new ScreenMetrics(
                PhysicalWidth: physW,
                PhysicalHeight: physH,
                LogicalWidth: logicalW,
                LogicalHeight: logicalH,
                ScaleFactor: scale,
                OriginX: 0,
                OriginY: 0);
        }
        finally
        {
            Win32.ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    public Task<ScreenCapture?> CaptureScreenAsync(int monitorIndex, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult<ScreenCapture?>(null);

        EnsureDpiAwareness();

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var dpi = DesktopDpiScope.Enter();
            if (ReadScreenMetrics() is not { } metrics) return null;
            var width = metrics.PhysicalWidth;
            var height = metrics.PhysicalHeight;

            if (width <= 0 || height <= 0) return null;

            var hdcScreen = Win32.GetDC(IntPtr.Zero);
            if (hdcScreen == IntPtr.Zero) return null;

            var hdcMem = Win32.CreateCompatibleDC(hdcScreen);
            if (hdcMem == IntPtr.Zero)
            {
                Win32.ReleaseDC(IntPtr.Zero, hdcScreen);
                return null;
            }

            var hBitmap = Win32.CreateCompatibleBitmap(hdcScreen, width, height);
            if (hBitmap == IntPtr.Zero)
            {
                Win32.DeleteDC(hdcMem);
                Win32.ReleaseDC(IntPtr.Zero, hdcScreen);
                return null;
            }

            var hOld = Win32.SelectObject(hdcMem, hBitmap);
            try
            {
                if (!Win32.BitBlt(hdcMem, 0, 0, width, height, hdcScreen, 0, 0, Win32.SRCCOPY))
                {
                    return null;
                }

                var startupInput = Win32.GdiplusStartupInput.Default;
                if (Win32.GdiplusStartup(out var token, ref startupInput, out _) != 0)
                {
                    return null;
                }

                try
                {
                    if (Win32.GdipCreateBitmapFromHBITMAP(hBitmap, IntPtr.Zero, out var pBitmap) != 0 || pBitmap == IntPtr.Zero)
                    {
                        return null;
                    }

                    try
                    {
                        if (Win32.CreateStreamOnHGlobal(IntPtr.Zero, true, out var pStream) != 0 || pStream == IntPtr.Zero)
                        {
                            return null;
                        }

                        try
                        {
                            var encoderGuid = Win32.PngEncoderGuid;
                            if (Win32.GdipSaveImageToStream(pBitmap, pStream, ref encoderGuid, IntPtr.Zero) != 0)
                            {
                                return null;
                            }

                            if (Win32.GetHGlobalFromStream(pStream, out var hGlobal) != 0 || hGlobal == IntPtr.Zero)
                            {
                                return null;
                            }

                            var size = (int)Win32.GlobalSize(hGlobal);
                            if (size <= 0) return null;

                            var ptr = Win32.GlobalLock(hGlobal);
                            if (ptr == IntPtr.Zero) return null;

                            try
                            {
                                var buffer = new byte[size];
                                Marshal.Copy(ptr, buffer, 0, size);
                                var capture = new ScreenCapture(
                                    Bytes: buffer,
                                    Width: width,
                                    Height: height,
                                    Format: "image/png",
                                    PhysicalWidth: metrics.PhysicalWidth,
                                    PhysicalHeight: metrics.PhysicalHeight,
                                    ScaleFactor: metrics.ScaleFactor,
                                    OriginX: metrics.OriginX,
                                    OriginY: metrics.OriginY);
                                ct.ThrowIfCancellationRequested();
                                _lastCapture = capture;
                                return capture;
                            }
                            finally
                            {
                                Win32.GlobalUnlock(hGlobal);
                            }
                        }
                        finally
                        {
                            Marshal.Release(pStream);
                        }
                    }
                    finally
                    {
                        Win32.GdipDisposeImage(pBitmap);
                    }
                }
                finally
                {
                    Win32.GdiplusShutdown(token);
                }
            }
            finally
            {
                Win32.SelectObject(hdcMem, hOld);
                Win32.DeleteObject(hBitmap);
                Win32.DeleteDC(hdcMem);
                Win32.ReleaseDC(IntPtr.Zero, hdcScreen);
            }
        }, ct);
    }

    public Task<UiHierarchyResult> GetVisualElementsAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(UiHierarchyResult.Failed("Only supported on Windows."));

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var dpi = DesktopDpiScope.Enter();
            var fgHwnd = Win32.GetForegroundWindow();
            string? windowTitle = null;
            if (fgHwnd != IntPtr.Zero)
            {
                var sb = new StringBuilder(256);
                Win32.GetWindowText(fgHwnd, sb, sb.Capacity);
                windowTitle = sb.ToString();
            }

            var elements = new List<UiElementInfo>();

            // Inspect foreground window first, plus any top level interactive windows
            if (fgHwnd != IntPtr.Zero && Win32.IsWindowVisible(fgHwnd))
            {
                Win32.GetWindowRect(fgHwnd, out var winRect);
                var winWidth = winRect.Right - winRect.Left;
                var winHeight = winRect.Bottom - winRect.Top;

                var childElements = new List<UiElementInfo>();

                Win32.EnumChildWindows(fgHwnd, (childHwnd, _) =>
                {
                    if (ct.IsCancellationRequested) return false;
                    if (Win32.IsWindowVisible(childHwnd))
                    {
                        Win32.GetWindowRect(childHwnd, out var childRect);
                        var w = childRect.Right - childRect.Left;
                        var h = childRect.Bottom - childRect.Top;
                        if (w > 0 && h > 0)
                        {
                            var textSb = new StringBuilder(128);
                            Win32.GetWindowText(childHwnd, textSb, textSb.Capacity);
                            var text = textSb.ToString().Trim();

                            var classSb = new StringBuilder(64);
                            Win32.GetClassName(childHwnd, classSb, classSb.Capacity);
                            var className = classSb.ToString();

                            childElements.Add(new UiElementInfo(
                                Id: $"0x{childHwnd.ToInt64():X}",
                                Name: text,
                                ControlType: className,
                                X: childRect.Left,
                                Y: childRect.Top,
                                Width: w,
                                Height: h,
                                IsEnabled: Win32.IsWindowEnabled(childHwnd)));
                        }
                    }
                    return true;
                }, IntPtr.Zero);

                elements.Add(new UiElementInfo(
                    Id: $"0x{fgHwnd.ToInt64():X}",
                    Name: windowTitle ?? "Active Window",
                    ControlType: "Window",
                    X: winRect.Left,
                    Y: winRect.Top,
                    Width: winWidth,
                    Height: winHeight,
                    IsEnabled: true,
                    Children: childElements));
            }

            ct.ThrowIfCancellationRequested();
            return UiHierarchyResult.Ok(windowTitle, elements);
        }, ct);
    }

    public Task<ActionResult> ClickAsync(int x, int y, MouseButton button, int clickCount, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(ActionResult.Failed("Click is only supported on Windows in WindowsDriver.", "click"));

        return Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var target = GetPointerWindow(x, y);
            if (target is null || !await SmoothMoveCursorAsync(x, y, ct).ConfigureAwait(false))
                return ActionResult.Failed("Could not position the cursor at a Windows target.", "click");
            await Task.Delay(30, ct).ConfigureAwait(false);

            var (down, up) = button switch
            {
                MouseButton.Right => (Win32.MOUSEEVENTF_RIGHTDOWN, Win32.MOUSEEVENTF_RIGHTUP),
                MouseButton.Middle => (Win32.MOUSEEVENTF_MIDDLEDOWN, Win32.MOUSEEVENTF_MIDDLEUP),
                _ => (Win32.MOUSEEVENTF_LEFTDOWN, Win32.MOUSEEVENTF_LEFTUP)
            };
            for (var i = 0; i < Math.Max(1, clickCount); i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!CursorMatches(x, y, target))
                    return ActionResult.Failed("The cursor or window under it changed before the click.", "click");
                if (SendBatch([MouseInput(down), MouseInput(up)], 1, ct) is { } failure)
                    return ActionResult.Failed(failure, "click");
                if (i < clickCount - 1) await Task.Delay(60, ct).ConfigureAwait(false);
            }

            var description = clickCount == 2 ? "Double clicked" : "Clicked";
            return ActionResult.Ok($"{description} {button} button at ({x}, {y})", "click", x, y);
        }, ct);
    }

    public Task<ActionResult> MoveMouseAsync(int x, int y, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(ActionResult.Failed("MoveMouse is only supported on Windows.", "move"));

        return Task.Run(async () => await SmoothMoveCursorAsync(x, y, ct).ConfigureAwait(false)
            ? ActionResult.Ok($"Mouse moved to ({x}, {y})", "move", x, y)
            : ActionResult.Failed("Windows could not move the cursor to the requested point.", "move"), ct);
    }

    public Task<ActionResult> DragAsync(DesktopDragRequest drag, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(ActionResult.Failed("Drag is only supported on Windows in WindowsDriver.", "drag"));

        return Task.Run(() => DragWithinWindowAsync(drag, ct,
            ReadPhysicalCursor, GetForegroundIdentity, GetDragHit,
            point => Win32.MonitorFromPoint(new Win32.POINT { X = point.X, Y = point.Y }, 0) != IntPtr.Zero,
            point => Win32.SetPhysicalCursorPos(point.X, point.Y),
            () => (Win32.GetAsyncKeyState(Win32.VK_LBUTTON) & 0x8000) != 0,
            flags => Win32.SendInput(1, [MouseInput(flags)], Marshal.SizeOf<Win32.INPUT>()) == 1,
            ReadScreenMetrics), ct);
    }

    private static (int X, int Y)? ReadPhysicalCursor() =>
        Win32.GetPhysicalCursorPos(out var cursor) ? (cursor.X, cursor.Y) : null;

    private static DragHit? GetDragHit((int X, int Y) point)
    {
        var window = Win32.WindowFromPhysicalPoint(new Win32.POINT { X = point.X, Y = point.Y });
        if (window == IntPtr.Zero) return null;
        var hit = GetWindowIdentity(window);
        var root = GetWindowIdentity(Win32.GetAncestor(window, Win32.GA_ROOT));
        return hit is not null && root is not null ? new DragHit(hit, root) : null;
    }

    internal readonly record struct DragHit(string Window, string Root);

    // Use the same state machine with simulated input in tests. Only this adapter touches Win32.
    internal static async Task<ActionResult> DragWithinWindowAsync(DesktopDragRequest drag,
        CancellationToken ct, Func<(int X, int Y)?> readCursor, Func<string?> readForeground,
        Func<(int X, int Y), DragHit?> hitTest, Func<(int X, int Y), bool> onMonitor,
        Func<(int X, int Y), bool> setCursor, Func<bool> leftButtonHeld, Func<uint, bool> sendMouse,
        Func<ScreenMetrics?> readGeometry)
    {
        static ActionResult Fail(string message) => ActionResult.Failed(message, "drag");

        ct.ThrowIfCancellationRequested();
        var start = drag.Start;
        var end = drag.Destination;
        if (start == end) return Fail("Drag start and destination must differ.");
        if (!onMonitor(start) || !onMonitor(end)) return Fail("Both drag endpoints must be on active Windows displays.");

        var foreground = readForeground();
        if ((drag.ForegroundIdentity is not null && drag.ForegroundIdentity != foreground)
            || (drag.Geometry is not null && drag.Geometry != readGeometry()))
            return Fail("The Windows foreground or display geometry changed since the screenshot. Take another screenshot.");
        var source = hitTest(start);
        if (foreground is null || source is null || source.Value.Root != foreground || hitTest(end)?.Root != foreground)
            return Fail("Both drag endpoints must be in the same visible foreground Windows window.");

        var dx = (double)end.X - start.X;
        var dy = (double)end.Y - start.Y;
        var steps = (int)Math.Clamp(Math.Ceiling(Math.Sqrt(dx * dx + dy * dy) / 24), 4, 24);
        var path = new (int X, int Y)[steps];
        for (var i = 0; i < path.Length; i++)
        {
            var fraction = (double)(i + 1) / steps;
            path[i] = ((int)Math.Round(start.X + dx * fraction), (int)Math.Round(start.Y + dy * fraction));
            if (!onMonitor(path[i])) return Fail("The drag path crosses a gap between active displays.");
        }

        ct.ThrowIfCancellationRequested();
        if (leftButtonHeld()) return Fail("The Windows left mouse button is already held.");
        if (!setCursor(start)) return Fail("Could not position the cursor at the drag start.");
        await Task.Delay(30, ct).ConfigureAwait(false);
        if ((drag.Geometry is not null && drag.Geometry != readGeometry())
            || readCursor() != start || readForeground() != foreground || hitTest(start) != source || hitTest(end)?.Root != foreground)
            return Fail("The cursor or Windows target changed before the drag.");
        ct.ThrowIfCancellationRequested();
        if (leftButtonHeld()) return Fail("The Windows left mouse button is already held.");
        if (!sendMouse(Win32.MOUSEEVENTF_LEFTDOWN)) return Fail("Windows rejected the drag press.");

        var released = false;
        string? failure = null;
        try
        {
            var previous = start;
            foreach (var point in path)
            {
                await Task.Delay(15, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (readCursor() != previous || readForeground() != foreground || !onMonitor(point))
                {
                    failure = "The cursor, foreground window, or display changed during the drag.";
                    break;
                }
                if (!setCursor(point) || readCursor() != point)
                {
                    failure = "Windows could not move the held cursor along the drag path.";
                    break;
                }
                previous = point;
            }
            if (failure is null)
            {
                await Task.Delay(20, ct).ConfigureAwait(false);
                if (readCursor() != end || readForeground() != foreground || hitTest(end)?.Root != foreground)
                    failure = "The cursor or Windows drop target changed during the drag.";
            }
        }
        finally
        {
            // Every accepted down gets a token-independent up, including after motion failures and cancellation.
            // Retry one rejected release without moving the cursor or injecting another down.
            released = sendMouse(Win32.MOUSEEVENTF_LEFTUP) || sendMouse(Win32.MOUSEEVENTF_LEFTUP);
        }
        ct.ThrowIfCancellationRequested();
        if (!released) return Fail("Windows rejected the drag release and its cleanup retry.");
        return failure is not null ? Fail(failure)
            : ActionResult.Ok($"Dragged from ({start.X}, {start.Y}) to ({end.X}, {end.Y}).", "drag", end.X, end.Y);
    }

    private static async Task<bool> SmoothMoveCursorAsync(int targetX, int targetY, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Win32.GetPhysicalCursorPos(out var start))
        {
            var dx = (double)targetX - start.X;
            var dy = (double)targetY - start.Y;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance > 4)
            {
                const int stepIntervalMs = 10;
                var durationMs = (int)Math.Clamp(distance * 0.22, 70, 240);
                var totalSteps = durationMs / stepIntervalMs;
                for (var step = 1; step < totalSteps; step++)
                {
                    ct.ThrowIfCancellationRequested();
                    var t = (double)step / totalSteps;
                    if (!Win32.SetPhysicalCursorPos((int)Math.Round(start.X + dx * t), (int)Math.Round(start.Y + dy * t)))
                        return false;
                    await Task.Delay(stepIntervalMs, ct).ConfigureAwait(false);
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        return Win32.SetPhysicalCursorPos(targetX, targetY) && Win32.GetPhysicalCursorPos(out var end)
            && end.X == targetX && end.Y == targetY;
    }

    public Task<ActionResult> TypeTextAsync(string text, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(ActionResult.Failed("TypeText is only supported on Windows.", "type"));

        return Task.Run(async () =>
        {
            var target = GetForegroundIdentity();
            // Keep surrogate pairs together, and stop between characters if the foreground changes.
            foreach (var rune in text.EnumerateRunes())
            {
                ct.ThrowIfCancellationRequested();
                if (target is null || target != GetForegroundIdentity())
                    return ActionResult.Failed("The Windows foreground target is missing or changed while typing.", "type");
                var units = rune.ToString();
                var batch = new Win32.INPUT[units.Length * 2];
                for (var i = 0; i < units.Length; i++)
                {
                    batch[i * 2] = KeyInput(0, units[i], Win32.KEYEVENTF_UNICODE);
                    batch[i * 2 + 1] = KeyInput(0, units[i], Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP);
                }
                // A surrogate pair is one batch of consecutive down/up pairs.
                if (SendBatch(batch, 0, ct, interleavedPairs: true) is { } failure)
                    return ActionResult.Failed(failure, "type");
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
            return ActionResult.Ok($"Typed {text.Length} characters", "type");
        }, ct);
    }

    public Task<ActionResult> SendKeyAsync(string keyCombo, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(ActionResult.Failed("SendKey is only supported on Windows.", "key"));

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var target = GetForegroundIdentity();
            var modifiers = new List<ushort>();
            ushort mainKey = 0;
            foreach (var part in keyCombo.Split('+', StringSplitOptions.TrimEntries))
            {
                var token = part.ToLowerInvariant();
                var modifier = token switch
                {
                    "ctrl" or "control" => Win32.VK_CONTROL,
                    "alt" or "menu" => Win32.VK_MENU,
                    "shift" => Win32.VK_SHIFT,
                    "win" or "super" or "cmd" => Win32.VK_LWIN,
                    _ => (ushort)0
                };
                if (modifier != 0)
                {
                    if (!modifiers.Contains(modifier)) modifiers.Add(modifier);
                    continue;
                }
                var key = ResolveVirtualKey(token);
                if (key == 0 || mainKey != 0)
                    return ActionResult.Failed("Unsupported Windows key combination.", "key");
                mainKey = key;
            }
            if (mainKey != 0) modifiers.Add(mainKey);
            if (target is null || target != GetForegroundIdentity())
                return ActionResult.Failed("The Windows foreground target is missing or changed before the key action.", "key");

            Win32.INPUT[] batch = [.. modifiers.Select(vk => VirtualKeyInput(vk, false)),
                .. Enumerable.Reverse(modifiers).Select(vk => VirtualKeyInput(vk, true))];
            return SendBatch(batch, modifiers.Count, ct) is { } failure
                ? ActionResult.Failed(failure, "key")
                : ActionResult.Ok($"Executed key combination: {keyCombo}", "key", target: keyCombo);
        }, ct);
    }

    public Task<ActionResult> ScrollAsync(int x, int y, int deltaX, int deltaY, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(ActionResult.Failed("Scroll is only supported on Windows.", "scroll"));

        return Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (deltaX == 0 && deltaY == 0)
                return ActionResult.Ok("No scroll delta requested.", "scroll", x, y);
            // The direct driver API historically accepts (-1, -1) to scroll at the cursor.
            if (x == -1 && y == -1)
            {
                if (!Win32.GetPhysicalCursorPos(out var point))
                    return ActionResult.Failed("Could not read the Windows cursor position.", "scroll");
                (x, y) = (point.X, point.Y);
            }
            var target = GetPointerWindow(x, y);
            if (target is null || !await SmoothMoveCursorAsync(x, y, ct).ConfigureAwait(false))
                return ActionResult.Failed("Could not position the cursor at a Windows target.", "scroll");
            await Task.Delay(20, ct).ConfigureAwait(false);
            if (!CursorMatches(x, y, target))
                return ActionResult.Failed("The cursor or window under it changed before scrolling.", "scroll");

            var inputs = new List<Win32.INPUT>(2);
            if (deltaY != 0) inputs.Add(MouseInput(Win32.MOUSEEVENTF_WHEEL, deltaY));
            if (deltaX != 0) inputs.Add(MouseInput(Win32.MOUSEEVENTF_HWHEEL, deltaX));
            return SendBatch(inputs.ToArray(), 0, ct) is { } failure
                ? ActionResult.Failed(failure, "scroll")
                : ActionResult.Ok($"Scrolled deltaX: {deltaX}, deltaY: {deltaY}", "scroll", x, y);
        }, ct);
    }

    private static string? GetPointerWindow(int x, int y) =>
        GetWindowIdentity(Win32.WindowFromPhysicalPoint(new Win32.POINT { X = x, Y = y }));

    private static bool CursorMatches(int x, int y, string window) =>
        Win32.GetPhysicalCursorPos(out var cursor) && cursor.X == x && cursor.Y == y && GetPointerWindow(x, y) == window;

    private static Win32.INPUT MouseInput(uint flags, int data = 0) => new()
    {
        type = Win32.INPUT_MOUSE,
        U = new Win32.InputUnion { mi = new Win32.MOUSEINPUT { dwFlags = flags, mouseData = unchecked((uint)data) } }
    };

    private static Win32.INPUT KeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        type = Win32.INPUT_KEYBOARD,
        U = new Win32.InputUnion { ki = new Win32.KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } }
    };

    private static Win32.INPUT VirtualKeyInput(ushort vk, bool isKeyUp)
    {
        var flags = isKeyUp ? Win32.KEYEVENTF_KEYUP : 0;
        if (vk is Win32.VK_LWIN or Win32.VK_RWIN or Win32.VK_UP or Win32.VK_DOWN or Win32.VK_LEFT or Win32.VK_RIGHT)
            flags |= Win32.KEYEVENTF_EXTENDEDKEY;
        return KeyInput(vk, 0, flags);
    }

    internal static string? SendBatch(Win32.INPUT[] inputs, int pressCount, CancellationToken ct,
        Func<Win32.INPUT[], uint>? send = null, bool interleavedPairs = false)
    {
        ct.ThrowIfCancellationRequested();
        send ??= items => Win32.SendInput((uint)items.Length, items, Marshal.SizeOf<Win32.INPUT>());
        var sent = (int)send(inputs);
        if (sent == inputs.Length) return null;

        // Release only confirmed presses that have no matching release in the accepted prefix.
        // This cleanup must run even if cancellation occurred during the native call.
        Win32.INPUT[] releases = [];
        if (interleavedPairs && sent % 2 == 1 && sent < inputs.Length)
            releases = [inputs[sent]];
        else if (pressCount > 0 && sent > 0 && sent < inputs.Length)
        {
            var firstRelease = Math.Max(sent, inputs.Length - Math.Min(sent, pressCount));
            releases = inputs[firstRelease..];
        }
        var cleanupFailed = releases.Length > 0 && send(releases) != releases.Length;
        return $"Windows accepted {sent} of {inputs.Length} input events." +
            (cleanupFailed ? " Windows also rejected some cleanup releases." : "");
    }

    private static ushort ResolveVirtualKey(string key) => key switch
    {
        "enter" or "return" => Win32.VK_RETURN,
        "escape" or "esc" => Win32.VK_ESCAPE,
        "backspace" or "back" => Win32.VK_BACK,
        "tab" => Win32.VK_TAB,
        "space" => Win32.VK_SPACE,
        "delete" or "del" => Win32.VK_DELETE,
        "up" or "arrowup" => Win32.VK_UP,
        "down" or "arrowdown" => Win32.VK_DOWN,
        "left" or "arrowleft" => Win32.VK_LEFT,
        "right" or "arrowright" => Win32.VK_RIGHT,
        "home" => Win32.VK_HOME,
        "end" => Win32.VK_END,
        "pageup" or "pgup" => Win32.VK_PRIOR,
        "pagedown" or "pgdn" => Win32.VK_NEXT,
        "f1" => Win32.VK_F1,
        "f2" => Win32.VK_F2,
        "f3" => Win32.VK_F3,
        "f4" => Win32.VK_F4,
        "f5" => Win32.VK_F5,
        "f6" => Win32.VK_F6,
        "f7" => Win32.VK_F7,
        "f8" => Win32.VK_F8,
        "f9" => Win32.VK_F9,
        "f10" => Win32.VK_F10,
        "f11" => Win32.VK_F11,
        "f12" => Win32.VK_F12,
        { Length: 1 } single when single[0] >= 'a' && single[0] <= 'z' => (ushort)(single[0] - 'a' + 0x41),
        { Length: 1 } digit when digit[0] >= '0' && digit[0] <= '9' => (ushort)(digit[0] - '0' + 0x30),
        _ => 0
    };

    public bool SupportsForegroundIdentity => OperatingSystem.IsWindows();

    private static string? GetForegroundIdentity() => GetWindowIdentity(Win32.GetForegroundWindow());

    private static string? GetWindowIdentity(IntPtr window)
    {
        using var dpi = DesktopDpiScope.Enter();
        if (window == IntPtr.Zero || Win32.GetWindowThreadProcessId(window, out var processId) == 0
            || !Win32.GetWindowRect(window, out var rect))
            return null;
        // A moved or resized window can make screenshot coordinates stale even if its HWND is unchanged.
        return $"{window.ToInt64():X}:{processId}:{rect.Left},{rect.Top},{rect.Right},{rect.Bottom}";
    }

    public Task<string?> GetActiveWindowIdentityAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(OperatingSystem.IsWindows() ? GetForegroundIdentity() : null);
    }

    public Task<string?> GetActiveWindowTitleAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) return Task.FromResult<string?>(null);
        var hWnd = Win32.GetForegroundWindow();
        if (hWnd == IntPtr.Zero) return Task.FromResult<string?>(null);
        var sb = new StringBuilder(512);
        Win32.GetWindowText(hWnd, sb, sb.Capacity);
        return Task.FromResult<string?>(sb.ToString());
    }

    public Task<IReadOnlyList<WindowInfo>> ListWindowsAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult<IReadOnlyList<WindowInfo>>(Array.Empty<WindowInfo>());

        ct.ThrowIfCancellationRequested();
        using var dpi = DesktopDpiScope.Enter();
        var list = new List<WindowInfo>();
        var activeHwnd = Win32.GetForegroundWindow();

        Win32.EnumWindows((hWnd, lParam) =>
        {
            if (ct.IsCancellationRequested) return false;
            if (Win32.IsWindowVisible(hWnd))
            {
                var sb = new StringBuilder(256);
                Win32.GetWindowText(hWnd, sb, sb.Capacity);
                var title = sb.ToString();
                if (!string.IsNullOrWhiteSpace(title))
                {
                    Win32.GetWindowRect(hWnd, out var rect);
                    var width = rect.Right - rect.Left;
                    var height = rect.Bottom - rect.Top;
                    if (width > 0 && height > 0)
                    {
                        list.Add(new WindowInfo(
                            Id: hWnd.ToString(),
                            Title: title,
                            ProcessName: string.Empty,
                            X: rect.Left,
                            Y: rect.Top,
                            Width: width,
                            Height: height,
                            IsActive: hWnd == activeHwnd));
                    }
                }
            }
            return true;
        }, IntPtr.Zero);

        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<WindowInfo>>(list);
    }

    public Task<bool> FocusWindowAsync(string titleOrId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(titleOrId))
            return Task.FromResult(false);

        if (nint.TryParse(titleOrId, out var parsedHwnd))
        {
            ct.ThrowIfCancellationRequested();
            var res = Win32.SetForegroundWindow(parsedHwnd) && Win32.GetForegroundWindow() == parsedHwnd;
            return Task.FromResult(res);
        }

        IntPtr foundHwnd = IntPtr.Zero;
        Win32.EnumWindows((hWnd, lParam) =>
        {
            if (ct.IsCancellationRequested) return false;
            if (Win32.IsWindowVisible(hWnd))
            {
                var sb = new StringBuilder(256);
                Win32.GetWindowText(hWnd, sb, sb.Capacity);
                var title = sb.ToString();
                if (title.Contains(titleOrId, StringComparison.OrdinalIgnoreCase))
                {
                    foundHwnd = hWnd;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);

        if (foundHwnd != IntPtr.Zero)
        {
            ct.ThrowIfCancellationRequested();
            var res = Win32.SetForegroundWindow(foundHwnd) && Win32.GetForegroundWindow() == foundHwnd;
            return Task.FromResult(res);
        }

        return Task.FromResult(false);
    }

    public ValueTask DisposeAsync()
    {
        _lastCapture = null;
        return ValueTask.CompletedTask;
    }

    internal static class Win32
    {
        public const int SM_CXSCREEN = 0;
        public const int SM_CYSCREEN = 1;
        public const int SRCCOPY = 0x00CC0020;
        public const int DESKTOPVERTRES = 117;
        public const int DESKTOPHORZRES = 118;
        public const int LOGPIXELSX = 88;
        public const int LOGPIXELSY = 90;
        public static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = (IntPtr)(-4);
        public static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE = (IntPtr)(-3);

        public const uint INPUT_MOUSE = 0;
        public const uint INPUT_KEYBOARD = 1;

        public const uint GA_ROOT = 2;
        public const int VK_LBUTTON = 0x01;

        public const uint MOUSEEVENTF_MOVE = 0x0001;
        public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        public const uint MOUSEEVENTF_LEFTUP = 0x0004;
        public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        public const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        public const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        public const uint MOUSEEVENTF_WHEEL = 0x0800;
        public const uint MOUSEEVENTF_HWHEEL = 0x1000;

        public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        public const uint KEYEVENTF_KEYUP = 0x0002;
        public const uint KEYEVENTF_UNICODE = 0x0004;

        public const ushort VK_BACK = 0x08;
        public const ushort VK_TAB = 0x09;
        public const ushort VK_RETURN = 0x0D;
        public const ushort VK_SHIFT = 0x10;
        public const ushort VK_CONTROL = 0x11;
        public const ushort VK_MENU = 0x12;
        public const ushort VK_ESCAPE = 0x1B;
        public const ushort VK_SPACE = 0x20;
        public const ushort VK_PRIOR = 0x21;
        public const ushort VK_NEXT = 0x22;
        public const ushort VK_END = 0x23;
        public const ushort VK_HOME = 0x24;
        public const ushort VK_LEFT = 0x25;
        public const ushort VK_UP = 0x26;
        public const ushort VK_RIGHT = 0x27;
        public const ushort VK_DOWN = 0x28;
        public const ushort VK_DELETE = 0x2E;
        public const ushort VK_LWIN = 0x5B;
        public const ushort VK_RWIN = 0x5C;
        public const ushort VK_F1 = 0x70;
        public const ushort VK_F2 = 0x71;
        public const ushort VK_F3 = 0x72;
        public const ushort VK_F4 = 0x73;
        public const ushort VK_F5 = 0x74;
        public const ushort VK_F6 = 0x75;
        public const ushort VK_F7 = 0x76;
        public const ushort VK_F8 = 0x77;
        public const ushort VK_F9 = 0x78;
        public const ushort VK_F10 = 0x79;
        public const ushort VK_F11 = 0x7A;
        public const ushort VK_F12 = 0x7B;

        public static Guid PngEncoderGuid = new("557cf406-1a04-11d3-9a73-0000f81ef32e");

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct GdiplusStartupInput
        {
            public uint GdiplusVersion;
            public IntPtr DebugEventCallback;
            public bool SuppressBackgroundThread;
            public bool SuppressExternalCodecs;

            public static GdiplusStartupInput Default => new() { GdiplusVersion = 1 };
        }

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        public static extern bool GetPhysicalCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern bool SetPhysicalCursorPos(int x, int y);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPhysicalPoint(POINT point);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(POINT point, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        public static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        public static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        public static extern bool DeleteObject(IntPtr ho);

        [DllImport("gdi32.dll", SetLastError = true, ExactSpelling = true)]
        public static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, int rop);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdiplusStartup(out nuint token, ref GdiplusStartupInput input, out IntPtr output);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdiplusShutdown(nuint token);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipCreateBitmapFromHBITMAP(IntPtr hbm, IntPtr hpal, out IntPtr bitmap);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipDisposeImage(IntPtr image);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipSaveImageToStream(IntPtr image, IntPtr stream, ref Guid clsidEncoder, IntPtr encoderParams);

        [DllImport("ole32.dll", ExactSpelling = true)]
        public static extern int CreateStreamOnHGlobal(IntPtr hGlobal, bool fDeleteOnRelease, out IntPtr ppstm);

        [DllImport("ole32.dll", ExactSpelling = true)]
        public static extern int GetHGlobalFromStream(IntPtr pstm, out IntPtr phglobal);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern nuint GlobalSize(IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr dpiFlag);

        [DllImport("user32.dll")]
        public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("gdi32.dll", ExactSpelling = true)]
        public static extern int GetDeviceCaps(IntPtr hdc, int nIndex);
    }
}
