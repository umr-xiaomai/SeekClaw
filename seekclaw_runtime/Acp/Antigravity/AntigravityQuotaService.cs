using System.ComponentModel;

namespace SeekClaw.Runtime.Acp.Antigravity;

internal sealed class AntigravityQuotaService
{
    private static readonly TimeSpan SuccessTtl = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan FailureTtl = TimeSpan.FromSeconds(10);
    private static readonly Version MinimumUsageVersion = new(1, 5, 20);
    private readonly object _sync = new();
    private readonly TimeProvider _clock;
    private readonly Func<string, string, Task<AcpQuotaSnapshot>> _probe;
    private CacheEntry? _cache;

    private sealed record CacheEntry(string Executable, string Workspace, Task<CachedSnapshot> Read);
    private sealed record CachedSnapshot(AcpQuotaSnapshot Snapshot, long Timestamp);

    public AntigravityQuotaService() : this(ProbeAsync, TimeProvider.System) { }

    internal AntigravityQuotaService(Func<string, string, Task<AcpQuotaSnapshot>> probe, TimeProvider clock)
    {
        _probe = probe;
        _clock = clock;
    }

    public async Task<AcpQuotaSnapshot> GetAsync(string executable, string workspaceDirectory, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Task<CachedSnapshot> read;
        lock (_sync)
        {
            if (_cache is not { } current || current.Executable != executable || current.Workspace != workspaceDirectory ||
                HasExpired(current.Read))
            {
                current = new(executable, workspaceDirectory, ReadAsync(executable, workspaceDirectory));
                _cache = current;
            }
            read = current.Read;
        }
        // Closing one panel must not cancel a refresh shared by other callers.
        return (await read.WaitAsync(ct).ConfigureAwait(false)).Snapshot;
    }

    private bool HasExpired(Task<CachedSnapshot> read)
    {
        if (!read.IsCompleted) return false;
        if (!read.IsCompletedSuccessfully) return true;
        var result = read.Result;
        var ttl = result.Snapshot.Groups.Count > 0 ? SuccessTtl : FailureTtl;
        return _clock.GetElapsedTime(result.Timestamp) >= ttl;
    }

    private async Task<CachedSnapshot> ReadAsync(string executable, string workspaceDirectory)
    {
        var snapshot = await _probe(executable, workspaceDirectory).ConfigureAwait(false);
        return new(snapshot, _clock.GetTimestamp());
    }

    private static async Task<AcpQuotaSnapshot> ProbeAsync(string executable, string workspaceDirectory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            if (AcpExecutable.ResolveFile(executable) is null || !Path.IsPathFullyQualified(workspaceDirectory) ||
                !Directory.Exists(workspaceDirectory)) return new([], "Antigravity CLI or its workspace is unavailable.");

            // Only send /usage to a release family known to handle it as a built-in print command.
            var reportedVersion = await AcpExecutable.ProbeVersionAsync(executable, workspaceDirectory, timeout.Token)
                .ConfigureAwait(false);
            if (!Version.TryParse(reportedVersion, out var version) || version.Major != MinimumUsageVersion.Major ||
                version < MinimumUsageVersion) return new([], "This Antigravity CLI version does not support quota lookup.");

            using var process = AcpExecutable.StartProcess(executable, workspaceDirectory, out var job,
                "--print", "/usage", "--disable-slash-commands=false", "--output-format", "json",
                "--print-timeout", "8s", "--log-file", OperatingSystem.IsWindows() ? "NUL" : "/dev/null");
            using (job)
            {
                try
                {
                    process.StandardInput.Close();
                    var output = ReadOutputAsync(process.StandardOutput, timeout.Token);
                    var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                    await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
                    if (process.ExitCode != 0) return new([], "Antigravity CLI could not report quota.");
                    var snapshot = await output.ConfigureAwait(false);
                    return snapshot ?? new([], "Antigravity CLI returned no supported quota data.");
                }
                finally
                {
                    job.Terminate(process);
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return new([], "Antigravity quota lookup timed out.");
        }
        catch (Exception ex) when (ex is AcpException or IOException or Win32Exception or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException)
        {
            return new([], "Antigravity quota is unavailable.");
        }
    }

    private static async Task<AcpQuotaSnapshot?> ReadOutputAsync(StreamReader reader, CancellationToken ct)
    {
        var buffer = new char[AntigravityQuotaParser.MaxOutputChars + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (count == 0) return AntigravityQuotaParser.Parse(new string(buffer, 0, length));
            length += count;
        }
        return null;
    }
}
