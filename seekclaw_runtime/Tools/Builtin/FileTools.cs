using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Tools.Builtin;

public abstract class BuiltinTool(IPromptProvider prompts) : ITool
{
    public abstract string Name { get; }
    public abstract JsonObject ParameterSchema { get; }
    public virtual bool Mutating => false;
    // Virtual (not interface defaults): the interface map is fixed at this base
    // class, so derived tools must override these to be visible to ITool callers.
    public virtual bool RequiresWorkspace => true;
    public virtual bool RequiresNetwork => false;
    public virtual bool RequiresVision => false;
    public virtual string StatusLabel => "Working";

    /// <summary>Tool descriptions live in prompts/tool/&lt;name&gt;.txt (hot-reloadable).</summary>
    protected virtual string DescriptionKey => $"tool/{Name}";
    protected virtual string DefaultDescription => $"The {Name} tool.";
    public virtual string Description => prompts.TryGet(DescriptionKey) ?? DefaultDescription;

    /// <summary>How long a mutating tool waits for the central file write lock before failing.</summary>
    protected static readonly TimeSpan FileWriteLockTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Runs a mutating tool body under the central file write lock when a coordinator is
    /// present (daemon / concurrent turns). The mutation itself re-reads the file inside
    /// the lock, so edits always apply to the latest on-disk content. Without a
    /// coordinator (single-turn CLI) the body runs directly.
    /// </summary>
    protected static async Task<ToolResult> WithFileWriteLockAsync(
        ToolContext context,
        string path,
        Func<CancellationToken, Task<ToolResult>> mutation,
        CancellationToken ct)
    {
        var coordinator = context.Coordinator;
        if (coordinator is null)
            return await mutation(ct).ConfigureAwait(false);

        var relative = Path.GetRelativePath(context.Workspace.Root, path);
        var acquired = await coordinator.TryAcquireAsync(
            context.Workspace.Root, path, context.Owner, FileWriteLockTimeout, ct).ConfigureAwait(false);
        if (!acquired)
        {
            var holder = coordinator.GetOwner(context.Workspace.Root, path);
            return ToolResult.Fail(
                $"Write lock timeout: {relative} is being edited by another task" +
                (holder is null ? "" : $" ({holder})") +
                ". Wait for it to finish, re-read the latest file content, then retry.");
        }
        try
        {
            return await mutation(ct).ConfigureAwait(false);
        }
        finally
        {
            coordinator.Release(context.Workspace.Root, path, context.Owner);
        }
    }

    public abstract Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct);

    protected static string? GetString(JsonObject args, string name)
    {
        if (args[name] is not JsonValue val) return null;
        if (val.TryGetValue<string>(out var s)) return s;
        if (val.TryGetValue<bool>(out var b)) return b ? "true" : "false";
        if (val.TryGetValue<decimal>(out var d)) return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return null;
    }

    protected static int? GetInt(JsonObject args, string name)
    {
        if (args[name] is not JsonValue val) return null;
        if (val.TryGetValue<int>(out var i)) return i;
        if (val.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)Math.Clamp(d, int.MinValue, int.MaxValue);
        if (val.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed)) return parsed;
        return null;
    }

    protected static bool GetBool(JsonObject args, string name)
    {
        if (args[name] is not JsonValue val) return false;
        if (val.TryGetValue<bool>(out var b)) return b;
        if (val.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed)) return parsed;
        return false;
    }
}

internal static class ImageFileSupport
{
    public const long MaxImageBytes = 10L * 1024 * 1024;
    private static readonly Dictionary<string, string> NativeMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".jpe"] = "image/jpeg",
        [".jfif"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
    };
    private static readonly HashSet<string> ConvertibleImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bmp", ".dib", ".tif", ".tiff", ".ico", ".wmf", ".emf", ".avif", ".heic", ".heif",
    };

    public static string? NativeMediaTypeFor(string path) => NativeMediaTypes.GetValueOrDefault(Path.GetExtension(path));

    public static bool IsImagePath(string path)
    {
        var extension = Path.GetExtension(path);
        return NativeMediaTypes.ContainsKey(extension) || ConvertibleImageExtensions.Contains(extension);
    }

    public static string? DetectImageMediaType(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 8 && header[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return "image/png";
        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            return "image/jpeg";
        if (header.Length >= 6 && (header[..6].SequenceEqual("GIF87a"u8) || header[..6].SequenceEqual("GIF89a"u8)))
            return "image/gif";
        if (header.Length >= 12 && header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        if (header.Length >= 18 && header[0] == (byte)'B' && header[1] == (byte)'M'
            && header[6] == 0 && header[7] == 0 && header[8] == 0 && header[9] == 0
            && BitConverter.ToInt32(header[14..18]) is 12 or 40 or 52 or 56 or 108 or 124)
            return "image/bmp";
        if (header.Length >= 4 && ((header[0] == (byte)'I' && header[1] == (byte)'I' && header[2] == 0x2A && header[3] == 0)
            || (header[0] == (byte)'M' && header[1] == (byte)'M' && header[2] == 0 && header[3] == 0x2A)))
            return "image/tiff";
        if (header.Length >= 6 && header[0] == 0 && header[1] == 0 && header[2] == 1 && header[3] == 0)
            return "image/x-icon";
        if (header.Length >= 12 && header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p')
        {
            var brand = System.Text.Encoding.ASCII.GetString(header[8..12]);
            if (brand is "avif" or "avis") return "image/avif";
            if (brand is "heic" or "heix" or "hevc" or "hevx" or "mif1" or "msf1") return "image/heic";
        }
        return null;
    }

    public static async Task<ToolResult> FromImageBytesAsync(
        string filePath, string displayPath, byte[] bytes, CancellationToken ct)
    {
        if (bytes.Length == 0)
            return ToolResult.Fail($"Image file is empty: {displayPath}");
        if (bytes.Length > MaxImageBytes)
            return ToolResult.Fail($"Image {displayPath} is too large to attach ({bytes.Length} bytes; maximum {MaxImageBytes / 1024 / 1024} MB).");

        var detected = DetectImageMediaType(bytes);
        var mediaType = detected switch
        {
            "image/png" or "image/jpeg" or "image/gif" or "image/webp" => detected,
            null => NativeMediaTypeFor(filePath),
            _ => null,
        };
        if (mediaType is not null)
            return FromBytes(filePath, displayPath, mediaType, bytes);

        var converted = await ConvertToPngAsync(bytes, filePath, ct).ConfigureAwait(false);
        if (converted is not null)
            return FromBytes(filePath, displayPath, "image/png", converted);
        return ToolResult.Fail($"Unable to decode image {displayPath} ({detected ?? NativeMediaTypeFor(filePath) ?? "unknown format"}). "
            + "PNG, JPEG, WebP, and GIF are attached directly; other common raster formats (BMP, TIFF, ICO, AVIF, HEIC) are converted to PNG when a decoder is available.");
    }

    private static ToolResult FromBytes(string filePath, string displayPath, string mediaType, byte[] bytes)
    {
        var name = Path.GetFileName(displayPath);
        if (string.IsNullOrWhiteSpace(name)) name = "image";
        var attachment = new ChatImageAttachment(
            Guid.NewGuid().ToString("N"), name, mediaType, Convert.ToBase64String(bytes), bytes.Length);
        var output = $"Read image {displayPath} ({mediaType}, {bytes.Length} bytes). "
            + "The image is attached to this tool result for direct visual inspection.";
        return ToolResult.Ok(output, [attachment], $"Read image {displayPath}") with { FilePath = filePath };
    }

    private static async Task<byte[]?> ConvertToPngAsync(byte[] bytes, string sourcePath, CancellationToken ct)
    {
        var extension = Path.GetExtension(sourcePath);
        if (string.IsNullOrEmpty(extension) || extension.Length > 10) extension = ".img";
        var input = Path.Combine(Path.GetTempPath(), $"seekclaw-image-{Guid.NewGuid():N}{extension}");
        var output = Path.Combine(Path.GetTempPath(), $"seekclaw-image-{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllBytesAsync(input, bytes, ct).ConfigureAwait(false);
            if (await ConvertToPngFileAsync(input, output, ct).ConfigureAwait(false)
                && File.Exists(output) && new FileInfo(output).Length is > 8 and <= MaxImageBytes)
            {
                var converted = await File.ReadAllBytesAsync(output, ct).ConfigureAwait(false);
                if (converted.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
                    return converted;
            }
            return null;
        }
        finally
        {
            try { if (File.Exists(input)) File.Delete(input); } catch { }
            try { if (File.Exists(output)) File.Delete(output); } catch { }
        }
    }

    private static async Task<bool> ConvertToPngFileAsync(string input, string output, CancellationToken ct)
    {
        var env = new Dictionary<string, string>
        {
            ["SEEKCLAW_IMAGE_INPUT"] = input,
            ["SEEKCLAW_IMAGE_OUTPUT"] = output,
        };
        if (OperatingSystem.IsWindows())
        {
            const string gdiScript = """
                $ErrorActionPreference = 'Stop'
                Add-Type -AssemblyName System.Drawing
                $image = [System.Drawing.Image]::FromFile($env:SEEKCLAW_IMAGE_INPUT)
                try { $image.Save($env:SEEKCLAW_IMAGE_OUTPUT, [System.Drawing.Imaging.ImageFormat]::Png) } finally { $image.Dispose() }
                """;
            if (await RunProcessAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", gdiScript], env, ct).ConfigureAwait(false))
                return File.Exists(output) && new FileInfo(output).Length > 0;
            const string wpfScript = """
                $ErrorActionPreference = 'Stop'
                Add-Type -AssemblyName PresentationCore
                $stream = [System.IO.File]::OpenRead($env:SEEKCLAW_IMAGE_INPUT)
                try {
                    $decoder = [System.Windows.Media.Imaging.BitmapDecoder]::Create($stream, [System.Windows.Media.Imaging.BitmapCreateOptions]::None, [System.Windows.Media.Imaging.BitmapCacheOption]::OnLoad)
                    $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
                    $encoder.Frames.Add($decoder.Frames[0])
                    $out = [System.IO.File]::Create($env:SEEKCLAW_IMAGE_OUTPUT)
                    try { $encoder.Save($out) } finally { $out.Dispose() }
                } finally { $stream.Dispose() }
                """;
            return await RunProcessAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", wpfScript], env, ct).ConfigureAwait(false)
                && File.Exists(output) && new FileInfo(output).Length > 0;
        }
        if (OperatingSystem.IsMacOS())
            return await RunProcessAsync("sips", ["-s", "format", "png", input, "--out", output], null, ct).ConfigureAwait(false)
                && File.Exists(output) && new FileInfo(output).Length > 0;

        foreach (var (tool, args) in new (string, string[])[]
        {
            ("magick", [input, $"png:{output}"]),
            ("convert", [input, output]),
            ("ffmpeg", ["-y", "-loglevel", "error", "-i", input, "-frames:v", "1", output]),
        })
        {
            if (await RunProcessAsync(tool, args, null, ct).ConfigureAwait(false)
                && File.Exists(output) && new FileInfo(output).Length > 0)
                return true;
        }
        return false;
    }

    private static async Task<bool> RunProcessAsync(
        string fileName, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var argument in arguments) psi.ArgumentList.Add(argument);
            if (environment is not null)
                foreach (var (key, value) in environment) psi.Environment[key] = value;
            using var process = Process.Start(psi);
            if (process is null) return false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                ct.ThrowIfCancellationRequested();
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }
}

public sealed class ReadFileTool(IPromptProvider prompts) : BuiltinTool(prompts)
{
    public override string Name => "read_file";
    public override string StatusLabel => "Reading files";

    public override JsonObject ParameterSchema => ToolSchema.Object(
        ("path", ToolSchema.String("File path (absolute, or relative to the workspace root). Image files are attached for visual inspection; formats not natively accepted are converted to PNG automatically."), true),
        ("offset", ToolSchema.Integer("1-based line number to start reading from"), false),
        ("limit", ToolSchema.Integer("Maximum number of lines to read"), false));

    public override async Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct)
    {
        var rawPath = GetString(arguments, "path") ?? "";
        var offset = Math.Max(1, GetInt(arguments, "offset") ?? 1);
        var limit = Math.Max(1, GetInt(arguments, "limit") ?? 2000);
        if (context.Workspace.SshTarget is { } sshTarget)
            return await SeekClaw.Runtime.Ssh.SshRemoteToolExecutor.ReadFileAsync(sshTarget, rawPath, offset, limit, context, ct);

        var path = context.ResolvePath(rawPath);
        if (!File.Exists(path))
            return ToolResult.Fail($"File not found: {path}");

        var imageCandidate = ImageFileSupport.IsImagePath(path);
        if (!imageCandidate)
        {
            await using var probe = File.OpenRead(path);
            var header = new byte[16];
            var read = await probe.ReadAsync(header.AsMemory(0, header.Length), ct).ConfigureAwait(false);
            imageCandidate = ImageFileSupport.DetectImageMediaType(header.AsSpan(0, read)) is not null;
        }
        if (imageCandidate)
        {
            var relativeImage = Path.GetRelativePath(context.Workspace.Root, path);
            var length = new FileInfo(path).Length;
            if (length > ImageFileSupport.MaxImageBytes)
                return ToolResult.Fail($"Image {relativeImage} is too large to attach ({length} bytes; maximum {ImageFileSupport.MaxImageBytes / 1024 / 1024} MB).");
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            return await ImageFileSupport.FromImageBytesAsync(path, relativeImage, bytes, ct).ConfigureAwait(false);
        }

        var lines = File.ReadLines(path).Skip(offset - 1).Take(limit).ToList();
        var sb = new StringBuilder();

        // Send file content in chunks with progress events
        const int chunkSize = 50; // lines per chunk
        var chunks = (lines.Count + chunkSize - 1) / chunkSize;

        for (var chunk = 0; chunk < chunks; chunk++)
        {
            var start = chunk * chunkSize;
            var end = Math.Min(start + chunkSize, lines.Count);

            var chunkSb = new StringBuilder();
            for (var i = start; i < end; i++)
            {
                var line = lines[i].Length > 2000 ? lines[i][..2000] + "…" : lines[i];
                chunkSb.Append(offset + i).Append('\t').AppendLine(line);
            }

            sb.Append(chunkSb);

            // Send progress event for UI display
            if (chunks > 1)
                context.Events.Publish(new ToolCallProgressEvent(
                    context.CallId,
                    $"[{end}/{lines.Count}] Reading…\n{chunkSb}"));
            else if (chunks == 1)
                context.Events.Publish(new ToolCallProgressEvent(context.CallId, chunkSb.ToString()));
        }

        var output = sb.Length == 0 ? "(empty file)" : context.Truncate(sb.ToString(), "file");
        var relative = Path.GetRelativePath(context.Workspace.Root, path);
        return ToolResult.Ok(output, $"Read {lines.Count} lines from {relative}") with { FilePath = path };
    }
}

public sealed class WriteFileTool(IPromptProvider prompts) : BuiltinTool(prompts)
{
    public override string Name => "write_file";
    public override bool Mutating => true;
    public override string StatusLabel => "Editing";

    public override JsonObject ParameterSchema => ToolSchema.Object(
        ("path", ToolSchema.String("File path to create or overwrite"), true),
        ("content", ToolSchema.String("Full new file content"), true));

    public override Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct)
    {
        var rawPath = GetString(arguments, "path") ?? "";
        var content = GetString(arguments, "content") ?? "";
        if (context.Workspace.SshTarget is { } sshTarget)
            return SeekClaw.Runtime.Ssh.SshRemoteToolExecutor.WriteFileAsync(sshTarget, rawPath, content, context, ct);

        var path = context.ResolveWritePath(rawPath);
        if (Directory.Exists(path))
            return Task.FromResult(ToolResult.Fail($"Cannot write to '{path}' because it is a directory."));
        return WithFileWriteLockAsync(context, path,
            token => WriteCoreAsync(context.ResolveWritePath(rawPath, path), content, context, token), ct);
    }

    private static async Task<ToolResult> WriteCoreAsync(
        string path, string content, ToolContext context, CancellationToken ct)
    {
        var existed = File.Exists(path);
        var oldFile = existed
            ? await TextFileIO.ReadAsync(path, ct).ConfigureAwait(false)
            : DecodedTextFile.EmptyUtf8;
        var oldText = oldFile.Text;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await TextFileIO.WriteAtomicAsync(path, content, oldFile.Encoding, oldFile.Preamble, ct)
            .ConfigureAwait(false);

        var relative = Path.GetRelativePath(context.Workspace.Root, path);
        var lineCount = content.Count(c => c == '\n') + 1;
        var diff = DiffUtil.Unified(oldText, content, relative);
        if (diff.Length > 0)
            context.Events.Publish(new FileDiffEvent(context.CallId, relative, diff));

        return ToolResult.Ok(
            existed ? $"Overwrote {relative}" : $"Created {relative}",
            $"{(existed ? "Updated" : "Created")} {relative} ({lineCount} lines)") with
        {
            Diff = diff, FilePath = path,
            Widgets = SeekClaw.Runtime.Presentation.ArtifactWidget.ShouldAutoPreview(
                    path, context.Workspace.Root, context.Workspace.WorkingDirectory)
                ? [SeekClaw.Runtime.Presentation.ArtifactWidget.FromFile(path, executionRoot: context.Workspace.WorkingDirectory)] : null,
        };
    }
}

public sealed class EditFileTool(IPromptProvider prompts) : BuiltinTool(prompts)
{
    public override string Name => "edit_file";
    public override bool Mutating => true;
    public override string StatusLabel => "Editing";

    public override JsonObject ParameterSchema => ToolSchema.Object(
        ("path", ToolSchema.String("File path to edit"), true),
        ("old_string", ToolSchema.String("Exact text to replace (must match uniquely unless replace_all)"), true),
        ("new_string", ToolSchema.String("Replacement text"), true),
        ("replace_all", ToolSchema.Boolean("Replace every occurrence instead of requiring a unique match"), false));

    public override Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct)
    {
        var rawPath = GetString(arguments, "path") ?? "";
        var oldString = GetString(arguments, "old_string") ?? "";
        var newString = GetString(arguments, "new_string") ?? "";
        if (oldString.Length == 0)
            return Task.FromResult(ToolResult.Fail("old_string must not be empty."));
        if (oldString == newString)
            return Task.FromResult(ToolResult.Fail("old_string and new_string are identical."));

        var replaceAll = GetBool(arguments, "replace_all");
        if (context.Workspace.SshTarget is { } sshTarget)
            return SeekClaw.Runtime.Ssh.SshRemoteToolExecutor.EditFileAsync(sshTarget, rawPath, oldString, newString, replaceAll, context, ct);

        var path = context.ResolveWritePath(rawPath);
        return WithFileWriteLockAsync(context, path,
            token => EditCoreAsync(context.ResolveWritePath(rawPath, path), oldString, newString, replaceAll, context, token), ct);
    }

    private static async Task<ToolResult> EditCoreAsync(
        string path, string oldString, string newString, bool replaceAll, ToolContext context, CancellationToken ct)
    {
        if (!File.Exists(path))
            return ToolResult.Fail($"File not found: {path}");

        var file = await TextFileIO.ReadAsync(path, ct).ConfigureAwait(false);
        var text = file.Text;
        var newline = TextFileIO.DetectDominantNewline(text);
        var normalizedText = TextFileIO.NormalizeNewlines(text);
        var normalizedOld = TextFileIO.NormalizeNewlines(oldString);
        var normalizedNew = TextFileIO.NormalizeNewlines(newString);
        var occurrences = CountOccurrences(normalizedText, normalizedOld);
        if (occurrences == 0)
            return ToolResult.Fail($"old_string not found in {path}. Read the file again — the content may have changed.");

        if (occurrences > 1 && !replaceAll)
            return ToolResult.Fail(
                $"old_string matches {occurrences} locations in {path}. Provide more surrounding context to make it unique, or set replace_all.");

        var updatedNormalized = replaceAll
            ? normalizedText.Replace(normalizedOld, normalizedNew, StringComparison.Ordinal)
            : ReplaceFirst(normalizedText, normalizedOld, normalizedNew);
        var updated = TextFileIO.RestoreNewlines(updatedNormalized, newline);
        await TextFileIO.WriteAtomicAsync(path, updated, file.Encoding, file.Preamble, ct)
            .ConfigureAwait(false);

        var relative = Path.GetRelativePath(context.Workspace.Root, path);
        var diff = DiffUtil.Unified(text, updated, relative);
        if (diff.Length > 0)
            context.Events.Publish(new FileDiffEvent(context.CallId, relative, diff));

        var summary = replaceAll && occurrences > 1
            ? $"Replaced {occurrences} occurrences in {relative}"
            : $"Edited {relative}";
        return ToolResult.Ok(summary, summary) with
        {
            Diff = diff, FilePath = path,
            Widgets = SeekClaw.Runtime.Presentation.ArtifactWidget.ShouldAutoPreview(
                    path, context.Workspace.Root, context.Workspace.WorkingDirectory)
                ? [SeekClaw.Runtime.Presentation.ArtifactWidget.FromFile(path, executionRoot: context.Workspace.WorkingDirectory)] : null,
        };
    }

    internal static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    internal static string ReplaceFirst(string text, string oldValue, string newValue)
    {
        var index = text.IndexOf(oldValue, StringComparison.Ordinal);
        return index < 0 ? text : text[..index] + newValue + text[(index + oldValue.Length)..];
    }
}

internal sealed record DecodedTextFile(string Text, Encoding Encoding, byte[] Preamble)
{
    public static DecodedTextFile EmptyUtf8 { get; } = new("", new UTF8Encoding(false), []);
}

/// <summary>
/// Encoding-preserving text I/O for mutating file tools. Writes go to a sibling
/// temporary file and are atomically renamed over the destination, so a crash or
/// cancellation cannot leave a half-written source file.
/// </summary>
internal static class TextFileIO
{
    public static async Task<DecodedTextFile> ReadAsync(string path, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var (encoding, preambleLength) = DetectEncoding(bytes);
        var text = encoding.GetString(bytes, preambleLength, bytes.Length - preambleLength);
        return new DecodedTextFile(text, encoding, bytes[..preambleLength]);
    }

    public static async Task WriteAtomicAsync(
        string path, string text, Encoding encoding, byte[] preamble, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(path)
                        ?? throw new IOException($"Cannot determine the parent directory of '{path}'.");
        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(
            directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(tempPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            }))
            {
                if (preamble.Length > 0)
                    await stream.WriteAsync(preamble, ct).ConfigureAwait(false);

                var body = encoding.GetBytes(text);
                await stream.WriteAsync(body, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            if (!OperatingSystem.IsWindows() && File.Exists(path))
            {
                try { File.SetUnixFileMode(tempPath, File.GetUnixFileMode(path)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
            }

            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static string DetectDominantNewline(string text)
    {
        var crlf = 0;
        var bareLf = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '\n') continue;
            if (index > 0 && text[index - 1] == '\r') crlf++;
            else bareLf++;
        }
        return crlf > bareLf ? "\r\n" : "\n";
    }

    public static string NormalizeNewlines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    public static string RestoreNewlines(string text, string newline) =>
        newline == "\n" ? text : text.Replace("\n", newline, StringComparison.Ordinal);

    private static (Encoding Encoding, int PreambleLength) DetectEncoding(byte[] bytes)
    {
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
            return (new UTF32Encoding(bigEndian: false, byteOrderMark: true), 4);
        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
            return (new UTF32Encoding(bigEndian: true, byteOrderMark: true), 4);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return (new UnicodeEncoding(bigEndian: false, byteOrderMark: true), 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return (new UnicodeEncoding(bigEndian: true, byteOrderMark: true), 2);
        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 0);
    }
}
