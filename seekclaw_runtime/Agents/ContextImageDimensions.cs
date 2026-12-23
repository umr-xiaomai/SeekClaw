using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Agents;

internal readonly record struct ContextImageDimensions(int Width, int Height);

/// <summary>Reads and caches dimensions from bounded inline-image headers.</summary>
internal static class ContextImageDimensionCache
{
    private const int MaxHeaderBytes = 96 * 1024;
    private const int MaxEncodedHeaderChars = (MaxHeaderBytes / 3) * 4;
    internal const int Capacity = 128;

    private static readonly object Gate = new();
    private static readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> Entries = [];
    private static readonly LinkedList<CacheEntry> Lru = [];

    private readonly record struct CacheKey(ulong First, ulong Second, ulong Third, ulong Fourth);
    private readonly record struct CacheEntry(CacheKey Key, ContextImageDimensions? Dimensions);

    internal static int CachedCount
    {
        get
        {
            lock (Gate) return Entries.Count;
        }
    }

    public static bool TryGet(ChatImageAttachment image, out int width, out int height)
    {
        width = 0;
        height = 0;
        var payload = GetBase64Payload(image.Data);
        if (payload.IsEmpty) return false;

        var key = CreateKey(payload);
        if (TryGetCached(key, out var cached))
            return Copy(cached, out width, out height);

        var parsed = Parse(payload);
        return Copy(Cache(key, parsed), out width, out height);
    }

    private static bool Copy(ContextImageDimensions? dimensions, out int width, out int height)
    {
        if (dimensions is not { } value)
        {
            width = 0;
            height = 0;
            return false;
        }

        width = value.Width;
        height = value.Height;
        return true;
    }

    private static bool TryGetCached(CacheKey key, out ContextImageDimensions? dimensions)
    {
        lock (Gate)
        {
            if (Entries.TryGetValue(key, out var node))
            {
                Promote(node);
                dimensions = node.Value.Dimensions;
                return true;
            }
        }

        dimensions = null;
        return false;
    }

    private static ContextImageDimensions? Cache(CacheKey key, ContextImageDimensions? dimensions)
    {
        lock (Gate)
        {
            if (Entries.TryGetValue(key, out var existing))
            {
                Promote(existing);
                return existing.Value.Dimensions;
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, dimensions));
            Lru.AddFirst(node);
            Entries.Add(key, node);
            while (Lru.Count > Capacity)
            {
                var last = Lru.Last!;
                Lru.RemoveLast();
                Entries.Remove(last.Value.Key);
            }
            return dimensions;
        }
    }

    private static void Promote(LinkedListNode<CacheEntry> node)
    {
        if (ReferenceEquals(node, Lru.First)) return;
        Lru.Remove(node);
        Lru.AddFirst(node);
    }

    private static ReadOnlySpan<char> GetBase64Payload(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return default;
        var span = data.AsSpan().Trim();
        if (span.StartsWith("data:".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            var comma = span.IndexOf(',');
            if (comma < 0) return default;
            if (span[..comma].IndexOf(";base64".AsSpan(), StringComparison.OrdinalIgnoreCase) < 0)
                return default;
            span = span[(comma + 1)..];
        }
        return span.Trim();
    }

    private static CacheKey CreateKey(ReadOnlySpan<char> payload)
    {
        var bounded = payload.Length <= MaxEncodedHeaderChars
            ? payload
            : payload[..MaxEncodedHeaderChars];
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(MemoryMarshal.AsBytes(bounded), digest);
        return new(
            BinaryPrimitives.ReadUInt64LittleEndian(digest),
            BinaryPrimitives.ReadUInt64LittleEndian(digest[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(digest[16..]),
            BinaryPrimitives.ReadUInt64LittleEndian(digest[24..]));
    }

    private static ContextImageDimensions? Parse(ReadOnlySpan<char> payload)
    {
        var sourceLength = Math.Min(payload.Length, MaxEncodedHeaderChars);
        var truncated = payload.Length > MaxEncodedHeaderChars;
        var chars = ArrayPool<char>.Shared.Rent(sourceLength);
        var bytes = ArrayPool<byte>.Shared.Rent(MaxHeaderBytes);
        try
        {
            var count = 0;
            for (var index = 0; index < sourceLength; index++)
            {
                var value = payload[index];
                if (char.IsWhiteSpace(value)) continue;
                chars[count++] = value;
            }
            if (truncated) count -= count % 4;
            if (count == 0 || (count & 3) != 0) return null;
            if (!Convert.TryFromBase64Chars(chars.AsSpan(0, count), bytes.AsSpan(0, MaxHeaderBytes),
                    out var written) || written == 0) return null;
            return ParseHeader(bytes.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private static ContextImageDimensions? ParseHeader(ReadOnlySpan<byte> header)
    {
        if (TryReadPng(header, out var width, out var height)
            || TryReadGif(header, out width, out height)
            || TryReadJpeg(header, out width, out height)
            || TryReadWebP(header, out width, out height))
            return new(width, height);
        return null;
    }

    private static bool TryReadPng(ReadOnlySpan<byte> header, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (header.Length < 24
            || !header[..8].SequenceEqual(PngSignature)
            || BinaryPrimitives.ReadUInt32BigEndian(header.Slice(8, 4)) != 13
            || !header.Slice(12, 4).SequenceEqual("IHDR"u8))
            return false;

        var rawWidth = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(16, 4));
        var rawHeight = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(20, 4));
        if (rawWidth == 0 || rawHeight == 0 || rawWidth > int.MaxValue || rawHeight > int.MaxValue)
            return false;
        width = (int)rawWidth;
        height = (int)rawHeight;
        return true;
    }

    private static bool TryReadGif(ReadOnlySpan<byte> header, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (header.Length < 10
            || !(header[..6].SequenceEqual("GIF87a"u8) || header[..6].SequenceEqual("GIF89a"u8)))
            return false;

        width = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(6, 2));
        height = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(8, 2));
        return width > 0 && height > 0;
    }

    private static bool TryReadJpeg(ReadOnlySpan<byte> header, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (header.Length < 4 || header[0] != 0xFF || header[1] != 0xD8) return false;

        var offset = 2;
        while (offset < header.Length)
        {
            if (header[offset++] != 0xFF) return false;
            while (offset < header.Length && header[offset] == 0xFF) offset++;
            if (offset >= header.Length) return false;
            var marker = header[offset++];
            if (marker is 0x00 or 0xD9 or 0xDA) return false;
            if (marker == 0x01 || marker is >= 0xD0 and <= 0xD7) continue;
            if (marker == 0xD8 || offset + 2 > header.Length) return false;

            var length = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(offset, 2));
            if (length < 2) return false;
            var end = offset + length;
            if (end > header.Length) return false;
            if (IsJpegStartOfFrame(marker))
            {
                if (length < 7) return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(offset + 3, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(offset + 5, 2));
                return width > 0 && height > 0;
            }
            offset = end;
        }
        return false;
    }

    private static bool IsJpegStartOfFrame(byte marker) =>
        marker is 0xC0 or 0xC1 or 0xC2 or 0xC3
            or 0xC5 or 0xC6 or 0xC7
            or 0xC9 or 0xCA or 0xCB
            or 0xCD or 0xCE or 0xCF;

    private static bool TryReadWebP(ReadOnlySpan<byte> header, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (header.Length < 20
            || !header[..4].SequenceEqual("RIFF"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4)) < 4
            || !header.Slice(8, 4).SequenceEqual("WEBP"u8))
            return false;

        var offset = 12;
        while (offset + 8 <= header.Length)
        {
            var chunk = header.Slice(offset, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(offset + 4, 4));
            if (size > int.MaxValue) return false;
            var data = offset + 8;
            var chunkSize = (int)size;

            if (chunk.SequenceEqual("VP8X"u8))
            {
                if (chunkSize < 10 || header.Length - data < 10) return false;
                width = 1 + ReadUInt24LittleEndian(header.Slice(data + 4, 3));
                height = 1 + ReadUInt24LittleEndian(header.Slice(data + 7, 3));
                return true;
            }
            if (chunk.SequenceEqual("VP8L"u8))
            {
                if (chunkSize < 5 || header.Length - data < 5 || header[data] != 0x2F) return false;
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(data + 1, 4));
                width = (int)(bits & 0x3FFF) + 1;
                height = (int)((bits >> 14) & 0x3FFF) + 1;
                return true;
            }
            if (chunk.SequenceEqual("VP8 "u8))
            {
                if (chunkSize < 10 || header.Length - data < 10) return false;
                if (header[data + 3] != 0x9D || header[data + 4] != 0x01 || header[data + 5] != 0x2A)
                    return false;
                width = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(data + 6, 2)) & 0x3FFF;
                height = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(data + 8, 2)) & 0x3FFF;
                return width > 0 && height > 0;
            }

            var end = (long)data + chunkSize;
            if (end > header.Length) return false;
            offset = (int)end + (chunkSize & 1);
            if (offset > header.Length) return false;
        }
        return false;
    }

    private static int ReadUInt24LittleEndian(ReadOnlySpan<byte> value) =>
        value[0] | (value[1] << 8) | (value[2] << 16);

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
}
