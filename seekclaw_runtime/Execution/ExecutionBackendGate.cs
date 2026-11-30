using Microsoft.Win32.SafeHandles;
using SeekClaw.Runtime.Configuration;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SeekClaw.Runtime.Execution;

public enum ExecutionBackend { Native, Acp }

public sealed record ExecutionBackendSettings(bool Enabled = false, string? ExecutablePath = null);

public sealed record ExecutionBackendStatus(ExecutionBackendSettings Settings, bool IsSwitching);

public sealed class ExecutionBackendUnavailableException(string message) : InvalidOperationException(message);

/// <summary>Keeps the selected backend admitted until the caller's work has fully stopped.</summary>
public sealed class ExecutionBackendLease : IDisposable, IAsyncDisposable
{
    private readonly SafeFileHandle? _handle;

    internal ExecutionBackendLease(SafeFileHandle? handle, ExecutionBackend backend, ExecutionBackendSettings settings)
    {
        _handle = handle;
        Backend = backend;
        Settings = settings;
    }

    public ExecutionBackend Backend { get; }
    public ExecutionBackendSettings Settings { get; }

    public void Dispose() => _handle?.Dispose();

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Coordinates model work between processes sharing a SeekClaw state root. Admission holds a
/// shared lifetime lock. A switch closes admission before waiting for that lock exclusively.
/// Both locks are backed by OS handles, so process termination releases them automatically.
/// </summary>
public sealed class ExecutionBackendGate
{
    private const string SwitchingMessage = "The execution backend is switching. Try again after the switch completes.";
    private readonly string _stateRoot;
    private readonly string _settingsPath;
    private readonly string _updatePath;
    private readonly string _admissionPath;
    private readonly string _lifetimePath;

    internal static bool AcpAvailable =>
#if SEEKCLAW_ACP
        true;
#else
        false;
#endif

    public static ExecutionBackendGate Shared { get; } = new(SeekClawPaths.Home);

    public ExecutionBackendGate(string stateRoot)
    {
        _stateRoot = Path.GetFullPath(stateRoot);
        _settingsPath = Path.Combine(_stateRoot, "execution-backend.json");
        _updatePath = Path.Combine(_stateRoot, "execution-backend.update.lock");
        _admissionPath = Path.Combine(_stateRoot, "execution-backend.admission.lock");
        _lifetimePath = Path.Combine(_stateRoot, "execution-backend.lifetime.lock");
    }

    /// <summary>Reads the last committed settings. Use a lease to authorize work against them.</summary>
    public ExecutionBackendSettings ReadSettings()
    {
        // A native-only build leaves the saved selection intact for ACP-capable builds.
        if (!AcpAvailable) return new();
        try
        {
            using var stream = File.Open(_settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("enabled", out var enabled)
                || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Invalid execution backend settings: expected a boolean 'enabled'.");

            string? path = null;
            if (root.TryGetProperty("executablePath", out var pathElement) && pathElement.ValueKind != JsonValueKind.Null)
            {
                if (pathElement.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Invalid execution backend settings: expected an executable path string.");
                path = pathElement.GetString();
            }
            return new ExecutionBackendSettings(enabled.GetBoolean(), path);
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid execution backend settings JSON.", ex); }
    }

    public ExecutionBackendStatus ReadStatus()
    {
        if (!AcpAvailable) return new(new(), false);
        using var admission = TryOpenLock(_admissionPath, exclusive: false);
        return new(ReadSettings(), admission is null);
    }

    /// <summary>Admits native work immediately or rejects it. Safe to call within an admitted turn.</summary>
    public ExecutionBackendLease EnterNative(CancellationToken ct = default) => Enter(ExecutionBackend.Native, ct);

    public Task<ExecutionBackendLease> EnterNativeAsync(CancellationToken ct = default) => EnterAsync(ExecutionBackend.Native, ct);
    public Task<ExecutionBackendLease> EnterAcpAsync(CancellationToken ct = default) => EnterAsync(ExecutionBackend.Acp, ct);
    public Task<ExecutionBackendLease> EnterSelectedAsync(CancellationToken ct = default) => EnterAsync(null, ct);

    private Task<ExecutionBackendLease> EnterAsync(ExecutionBackend? expected, CancellationToken ct)
    {
        try { return Task.FromResult(Enter(expected, ct)); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Task.FromCanceled<ExecutionBackendLease>(ct); }
        catch (Exception ex) { return Task.FromException<ExecutionBackendLease>(ex); }
    }

    private ExecutionBackendLease Enter(ExecutionBackend? expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!AcpAvailable)
        {
            if (expected == ExecutionBackend.Acp)
                throw new ExecutionBackendUnavailableException("ACP support is unavailable in this build.");
            return new ExecutionBackendLease(null, ExecutionBackend.Native, new());
        }
        using var admission = TryOpenLock(_admissionPath, exclusive: false)
            ?? throw new ExecutionBackendUnavailableException(SwitchingMessage);
        var settings = ReadSettings();
        var backend = settings.Enabled ? ExecutionBackend.Acp : ExecutionBackend.Native;
        if (expected is { } required && required != backend)
        {
            throw new ExecutionBackendUnavailableException(backend == ExecutionBackend.Acp
                ? "Antigravity ACP is enabled. Disable it in SeekClaw Desktop settings to run native model requests."
                : "Antigravity ACP is disabled in SeekClaw Desktop settings.");
        }
        ct.ThrowIfCancellationRequested();
        var lifetime = TryOpenLock(_lifetimePath, exclusive: false)
            ?? throw new ExecutionBackendUnavailableException(SwitchingMessage);
        return new ExecutionBackendLease(lifetime, backend, settings);
    }

    /// <summary>Validates the candidate, drains existing leases, and publishes it in one file replacement.</summary>
    public Task UpdateAsync(ExecutionBackendSettings settings,
        Func<ExecutionBackendSettings, CancellationToken, Task>? validateAsync = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return UpdateCoreAsync(_ => settings, validateAsync, repairCorruptSettings: true, ct);
    }

    /// <summary>Applies a partial change against the latest settings under the cross-process writer lock.</summary>
    public Task UpdateAsync(Func<ExecutionBackendSettings, ExecutionBackendSettings> update,
        Func<ExecutionBackendSettings, CancellationToken, Task>? validateAsync = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        return UpdateCoreAsync(update, validateAsync, repairCorruptSettings: false, ct);
    }

    private async Task UpdateCoreAsync(Func<ExecutionBackendSettings, ExecutionBackendSettings> update,
        Func<ExecutionBackendSettings, CancellationToken, Task>? validateAsync, bool repairCorruptSettings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!AcpAvailable)
            throw new ExecutionBackendUnavailableException("ACP support is unavailable in this build.");
        using var writer = TryOpenLock(_updatePath, exclusive: true)
            ?? throw new ExecutionBackendUnavailableException("An execution backend settings update is already in progress.");

        ExecutionBackendSettings? current;
        try { current = ReadSettings(); }
        catch (InvalidDataException) when (repairCorruptSettings) { current = null; }
        var settings = update(current ?? new());
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.ExecutablePath is { } path && (string.IsNullOrWhiteSpace(path) || path.Contains('\0')))
            throw new ArgumentException("Enter a valid Antigravity executable path, or leave it unset for automatic detection.", nameof(settings));
        if (validateAsync is not null)
            await validateAsync(settings, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (settings == current) return;

        // An admission only holds this lock for its synchronous settings read and lifetime acquisition.
        using var admission = await WaitForExclusiveLockAsync(_admissionPath, ct).ConfigureAwait(false);
        using var lifetime = await WaitForExclusiveLockAsync(_lifetimePath, ct).ConfigureAwait(false);
        WriteSettings(settings, ct);
    }

    private static async Task<SafeFileHandle> WaitForExclusiveLockAsync(string path, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (TryOpenLock(path, exclusive: true) is { } handle) return handle;
            await Task.Delay(TimeSpan.FromMilliseconds(25), ct).ConfigureAwait(false);
        }
    }

    private void WriteSettings(ExecutionBackendSettings settings, CancellationToken ct)
    {
        var temporary = Path.Combine(_stateRoot, $"execution-backend.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var writer = new Utf8JsonWriter(stream);
                writer.WriteStartObject();
                writer.WriteBoolean("enabled", settings.Enabled);
                writer.WriteString("executablePath", settings.ExecutablePath);
                writer.WriteEndObject();
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, _settingsPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static SafeFileHandle? TryOpenLock(string path, bool exclusive)
    {
        // Lock files are stable rendezvous points. Never unlink or replace them.
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(path, FileMode.OpenOrCreate,
                exclusive ? FileAccess.ReadWrite : FileAccess.Read,
                OperatingSystem.IsWindows() && exclusive ? FileShare.None : FileShare.ReadWrite);
        }
        catch (IOException ex) when (IsLockContention(ex)) { return null; }

        if (OperatingSystem.IsWindows()) return handle;

        // Acquire the lock explicitly on Unix, including when .NET's implicit file locking is disabled.
        const int shared = 1, exclusiveLock = 2, nonBlocking = 4, interrupted = 4;
        var operation = (exclusive ? exclusiveLock : shared) | nonBlocking;
        var acquired = false;
        try
        {
            int error;
            do
            {
                if (Flock(handle, operation) == 0)
                {
                    acquired = true;
                    return handle;
                }
                error = Marshal.GetLastPInvokeError();
            } while (error == interrupted);
            if (IsUnixWouldBlock(error)) return null;
            throw new IOException($"Could not lock execution backend state (errno {error}).");
        }
        finally
        {
            if (!acquired) handle.Dispose();
        }
    }

    private static bool IsLockContention(IOException error)
    {
        var code = error.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? code is 32 or 33 : IsUnixWouldBlock(code);
    }

    private static bool IsUnixWouldBlock(int errno) => errno == (OperatingSystem.IsLinux() ? 11 : 35);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle handle, int operation);
}
