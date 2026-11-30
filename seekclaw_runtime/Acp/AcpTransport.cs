using System.Diagnostics;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.IO;
using SeekClaw.Runtime.Tools;

namespace SeekClaw.Runtime.Acp;

internal interface IAcpTransport : IAsyncDisposable
{
    // Successful completion confirms worker exit independently of pipe EOF.
    Task? ProcessExited => null;
    ValueTask<string?> ReadAsync(CancellationToken ct);
    Task SendAsync(JsonObject message, CancellationToken ct);
}

internal sealed class AcpStdioTransport : IAcpTransport
{
    private static readonly TimeSpan ProcessExitTimeout = TimeSpan.FromSeconds(5);
    private readonly Process _process;
    private readonly ProcessJobScope _job;
    private readonly StreamWriter _input;
    private readonly StreamReader _output;
    private readonly StreamReader _error;
    private readonly BoundedLineReader _reader;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _monitoring = new();

    internal AcpStdioTransport(Process process, ProcessJobScope job)
    {
        _process = process;
        _job = job;
        _input = process.StandardInput;
        _output = process.StandardOutput;
        _error = process.StandardError;
        _reader = new BoundedLineReader(_output, ProtocolText.MaximumMessageChars);
        // Direct stream reads keep WaitForExitAsync independent of stdout/stderr EOF.
        ProcessExited = process.WaitForExitAsync(_monitoring.Token);
        _ = DrainStderrAsync(_error.BaseStream, _monitoring.Token);
    }

    public Task ProcessExited { get; }

    public ValueTask<string?> ReadAsync(CancellationToken ct) => _reader.ReadLineAsync(ct);

    public async Task SendAsync(JsonObject message, CancellationToken ct)
    {
        var line = message.ToJsonString();
        if (line.Length > ProtocolText.MaximumMessageChars)
            throw new AcpException(AcpError.Protocol, "The outgoing ACP message exceeds the protocol size limit.");
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _input.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await _input.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    private static async Task DrainStderrAsync(Stream stream, CancellationToken ct)
    {
        try { await stream.CopyToAsync(Stream.Null, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _job.Terminate(_process);
            await ProcessExited.WaitAsync(ProcessExitTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new AcpException(AcpError.Unavailable, "Antigravity CLI did not exit after termination. Check the process before switching backends.");
        }
        finally
        {
            _job.Dispose();
            // A descendant may still own a handle. Pipe I/O and stream closure are best effort
            // once process termination has been handled, and must not delay the caller.
            _ = Task.Run(ClosePipes);
        }
    }

    private void ClosePipes()
    {
        using (_monitoring)
        {
            _monitoring.Cancel();
            _process.Dispose();
            ClosePipe(_output);
            ClosePipe(_error);
            // Close the underlying pipe without flushing the StreamWriter's buffered input.
            ClosePipe(_input.BaseStream);
        }
    }

    private static void ClosePipe(IDisposable pipe)
    {
        try { pipe.Dispose(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    }
}
