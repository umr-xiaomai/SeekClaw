using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.IO;

namespace SeekClaw.Runtime.Providers;

internal static class LlmJsonBody
{
    // Only used for application/json HTTP bodies, never for embedding in HTML.
    private static readonly SeekClawJsonContext Wire = new(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    internal static byte[] Encode(JsonObject body) => JsonSerializer.SerializeToUtf8Bytes(body, Wire.JsonObject);

    internal static HttpContent Content(JsonObject body) => new ByteArrayContent(Encode(body))
    {
        Headers = { ContentType = new("application/json") { CharSet = "utf-8" } },
    };
}

/// <summary>Caches one HttpClient per provider (proxy / timeout / headers differ per provider).</summary>
public interface ILlmHttpFactory
{
    HttpClient GetClient(ProviderConfig provider);
    HttpClient GetSingleSendClient(ProviderConfig provider) => GetClient(provider);
}

public sealed class LlmHttpFactory : ILlmHttpFactory, IDisposable
{
    private readonly ConcurrentDictionary<string, HttpClient> _clients = new();

    public HttpClient GetClient(ProviderConfig provider) => GetClient(provider, singleSend: false);

    public HttpClient GetSingleSendClient(ProviderConfig provider) => GetClient(provider, singleSend: true);

    private HttpClient GetClient(ProviderConfig provider, bool singleSend)
    {
        var allowRedirect = !singleSend && provider.Headers is not { Count: > 0 } && !OpenCodeRouting.IsActive(provider);
        var key = $"{provider.Id}|{provider.BaseUrl}|{provider.Proxy}|{provider.TimeoutSeconds}|{singleSend}|{allowRedirect}";
        return _clients.GetOrAdd(key, _ =>
        {
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(Math.Clamp(provider.TimeoutSeconds, 1, 30)),
                // Redirects can forward custom credentials and managed OpenCode headers to a different origin.
                AllowAutoRedirect = allowRedirect,
                // Replay on a fresh connection to avoid resending on a stale pooled connection.
                PooledConnectionLifetime = singleSend ? TimeSpan.Zero : TimeSpan.FromMinutes(10),
                AutomaticDecompression = DecompressionMethods.All,
            };
            if (!string.IsNullOrWhiteSpace(provider.Proxy))
            {
                handler.Proxy = new WebProxy(provider.Proxy);
                handler.UseProxy = true;
            }

            // Provider clients apply TimeoutSeconds to both response headers and stream
            // consumption, so a stalled streaming/vision request cannot wait forever.
            return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        });
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values) client.Dispose();
        _clients.Clear();
    }
}

/// <summary>One server-sent event: optional event name + data payload.</summary>
public readonly record struct SseMessage(string? Event, string Data);

internal static class LlmTransportErrors
{
    public static LlmException ReadingResponse(string providerId, Exception error)
    {
        // Buffered HttpContent reads can wrap the actual ResponseEnded failure.
        var cause = error.GetBaseException();
        var detail = ReferenceEquals(cause, error) ? error.Message : $"{error.Message} {cause.Message}";
        return new LlmException(
            $"Response from {providerId} was interrupted while reading: {detail}",
            retryable: error is not InvalidDataException && cause is not InvalidDataException,
            inner: error);
    }
}

public static class SseReader
{
    /// <summary>Parses a text/event-stream response body into discrete messages.</summary>
    public static IAsyncEnumerable<SseMessage> ReadAsync(
        Stream stream, CancellationToken ct) =>
        ReadAsync(stream, Timeout.InfiniteTimeSpan, ct);

    /// <summary>
    /// Parses a text/event-stream response body into discrete messages with a sliding idle timeout watchdog.
    /// As long as transport activity (data, events, or SSE comments/keep-alives) continues within the idle window,
    /// the watchdog timer is reset and the stream continues indefinitely.
    /// </summary>
    public static IAsyncEnumerable<SseMessage> ReadAsync(
        Stream stream, TimeSpan idleTimeout, CancellationToken ct = default) =>
        ReadAsync(stream, idleTimeout, TimeProvider.System, ct);

    internal static async IAsyncEnumerable<SseMessage> ReadAsync(
        Stream stream, TimeSpan idleTimeout, TimeProvider timeProvider, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var hasTimeout = idleTimeout > TimeSpan.Zero && idleTimeout != Timeout.InfiniteTimeSpan;
        using var timedStream = hasTimeout ? new IdleTimeoutReadStream(stream, idleTimeout, timeProvider) : null;
        using var reader = new StreamReader(timedStream ?? stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        var lines = new BoundedLineReader(reader, ProtocolText.MaximumMessageChars);
        string? eventName = null;
        var data = new List<string>();
        var dataChars = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var line = await lines.ReadLineAsync(ct).ConfigureAwait(false);

            if (line is null) break;

            if (line.Length == 0)
            {
                if (data.Count > 0)
                {
                    yield return new SseMessage(eventName, string.Join('\n', data));
                    data.Clear();
                    dataChars = 0;
                }
                eventName = null;
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
                eventName = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var value = line[5..];
                if (value.StartsWith(' ')) value = value[1..];
                dataChars += value.Length + (data.Count == 0 ? 0 : 1);
                if (dataChars > ProtocolText.MaximumMessageChars)
                    throw new InvalidDataException("SSE message exceeds the 16 MiB text limit.");
                data.Add(value);
            }
            // comments (":") and other fields are recognized as transport activity
        }

        if (data.Count > 0)
            yield return new SseMessage(eventName, string.Join('\n', data));
    }
}

public static class LlmUrl
{
    /// <summary>Joins a base URL and path segment tolerating trailing/leading slashes.</summary>
    public static string Join(string baseUrl, string path) =>
        baseUrl.TrimEnd('/') + "/" + path.TrimStart('/');

    /// <summary>Anthropic-style endpoint: appends v1/&lt;path&gt; unless the base already ends in /v1.</summary>
    public static string JoinV1(string baseUrl, string path)
    {
        var trimmed = baseUrl.TrimEnd('/');
        return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{trimmed}/{path}"
            : $"{trimmed}/v1/{path}";
    }
}
