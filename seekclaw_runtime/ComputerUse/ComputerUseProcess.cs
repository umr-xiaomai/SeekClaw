using System.Diagnostics;

namespace SeekClaw.Runtime.ComputerUse;

internal static class ComputerUseProcess
{
    internal static Process? Start(ProcessStartInfo startInfo, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Process.Start(startInfo);
    }

    internal static async Task WaitForExitAsync(Process process, CancellationToken ct)
    {
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<string> ReadOutputAsync(Process process, CancellationToken ct)
    {
        // Start draining before waiting so a verbose child cannot block on its output pipe.
        var output = process.StandardOutput.ReadToEndAsync(ct);
        await Task.WhenAll(output, WaitForExitAsync(process, ct)).ConfigureAwait(false);
        return await output.ConfigureAwait(false);
    }

    internal static async Task<bool> RunAsync(ProcessStartInfo startInfo, CancellationToken ct)
    {
        using var process = Start(startInfo, ct);
        if (process is null) return false;

        await Task.WhenAll(WaitForExitAsync(process, ct),
            process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct)).ConfigureAwait(false);
        return process.ExitCode == 0;
    }
}
