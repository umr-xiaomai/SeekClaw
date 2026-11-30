using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SeekClaw.Runtime.Tools;

namespace SeekClaw.Runtime.Acp;

public static partial class AcpExecutable
{
    /// <summary>Resolves an explicitly selected binary or directory, or discovers the official CLI.</summary>
    public static string? Resolve(string? configuredPath)
    {
        var executableName = OperatingSystem.IsWindows() ? "agy.exe" : "agy";
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var path = configuredPath.Trim();
            if (!Path.IsPathFullyQualified(path)) return null;
            return ResolveFile(Directory.Exists(path) ? Path.Combine(path, executableName) : path);
        }

        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var directory = entry.Trim().Trim('"');
            if (Path.IsPathFullyQualified(directory) && ResolveFile(Path.Combine(directory, executableName)) is { } found)
                return found;
        }

        var baseDirectory = Environment.GetFolderPath(OperatingSystem.IsWindows()
            ? Environment.SpecialFolder.LocalApplicationData : Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(baseDirectory) ? null : ResolveFile(OperatingSystem.IsWindows()
            ? Path.Combine(baseDirectory, "agy", "bin", executableName)
            : Path.Combine(baseDirectory, ".local", "bin", executableName));
    }

    internal static string? ResolveFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) return null;
        return OperatingSystem.IsWindows()
            ? string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetFullPath(path) : null
            : (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0
                ? Path.GetFullPath(path) : null;
    }

    public static async Task<string?> ProbeVersionAsync(string executable, string workspaceDirectory, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var process = StartProcess(executable, workspaceDirectory, out var job, "--version");
            using (job)
            {
                try
                {
                    process.StandardInput.Close();
                    var version = ReadVersionAsync(process.StandardOutput, timeout.Token);
                    var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                    await Task.WhenAll(version, stderr, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
                    return process.ExitCode == 0 ? await version.ConfigureAwait(false) : null;
                }
                finally
                {
                    job.Terminate(process);
                    using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await process.WaitForExitAsync(wait.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is AcpException or IOException) { return null; }
    }

    private static async Task<string?> ReadVersionAsync(StreamReader reader, CancellationToken ct)
    {
        var buffer = new char[1024];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                var match = VersionPattern().Match(new string(buffer, 0, length).Trim());
                return match.Success ? match.Groups[1].Value : null;
            }
            length += read;
        }
        // Drain unexpected output without collecting it.
        while (await reader.ReadAsync(buffer, ct).ConfigureAwait(false) != 0) { }
        return null;
    }

    [GeneratedRegex(@"^(?:(?:agy|Antigravity(?: CLI)?)[ \t]+)?v?([0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}(?:[-+][A-Za-z0-9.-]{1,64})?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    internal static Process StartProcess(string executable, string workspaceDirectory, out ProcessJobScope job, params string[] arguments)
    {
        job = new ProcessJobScope();
        try
        {
            var path = ResolveFile(executable) ?? throw new AcpException(AcpError.Unavailable, "Antigravity CLI executable is unavailable.");
            if (!Path.IsPathFullyQualified(workspaceDirectory) || !Directory.Exists(workspaceDirectory))
                throw new AcpException(AcpError.Unavailable, "The ACP workspace directory is unavailable.");
            var start = new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetFullPath(workspaceDirectory),
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false)
            };
            var setsid = OperatingSystem.IsWindows() ? null : new[] { "/usr/bin/setsid", "/bin/setsid" }.FirstOrDefault(File.Exists);
            if (setsid is not null)
            {
                start.FileName = setsid;
                start.ArgumentList.Add(path);
            }
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            var process = Process.Start(start) ?? throw new AcpException(AcpError.Unavailable, "Antigravity CLI could not start.");
            job.AssignProcess(process, setsid is not null);
            return process;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            job.Dispose();
            throw new AcpException(AcpError.Unavailable, "Antigravity CLI could not start in the selected workspace.");
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }
}
