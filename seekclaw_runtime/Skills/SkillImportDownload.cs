using System.Buffers;
using SeekClaw.Runtime.Configuration;

namespace SeekClaw.Runtime.Skills;

internal static class SkillImportDownload
{
    private static readonly HttpClient Client = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(30);

    internal static bool IsUrl(string source) => source.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    internal static async Task<T> WithFileAsync<T>(string url, Func<HttpResponseMessage, string> getFileName,
        Func<string, Task<T>> import, CancellationToken cancellationToken,
        HttpClient? client = null, string? temporaryRoot = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? temporaryDirectory = null;
        try
        {
            var path = await DownloadAsync().ConfigureAwait(false);
            return await import(path).ConfigureAwait(false);
        }
        finally
        {
            if (temporaryDirectory is not null) SkillManager.DeleteImportDirectory(temporaryDirectory);
        }

        async Task<string> DownloadAsync()
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(DownloadTimeout);
            try
            {
                using var response = await (client ?? Client)
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > SkillManager.MaxArchiveBytes)
                    throw DownloadTooLarge();

                var fileName = SkillManager.SanitizeSkillName(getFileName(response));
                temporaryDirectory = Directory.CreateDirectory(Path.Combine(temporaryRoot ?? SeekClawPaths.GetTemporaryDirectory(),
                    $"seekclaw-import-{Guid.NewGuid():N}")).FullName;
                var path = Path.Combine(temporaryDirectory, fileName);
                await using var source = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    long remaining = SkillManager.MaxArchiveBytes;
                    int count;
                    while ((count = await source.ReadAsync(buffer.AsMemory(), deadline.Token).ConfigureAwait(false)) != 0)
                    {
                        if (count > remaining) throw DownloadTooLarge();
                        remaining -= count;
                        await target.WriteAsync(buffer.AsMemory(0, count), deadline.Token).ConfigureAwait(false);
                    }
                    return path;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"Skill download exceeded {DownloadTimeout.TotalSeconds} seconds.", ex);
            }
        }
    }

    private static HttpRequestException DownloadTooLarge() => new("Skill download exceeds the 64 MiB size limit.");
}
