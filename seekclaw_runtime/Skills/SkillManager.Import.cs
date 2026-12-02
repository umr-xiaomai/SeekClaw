using System.Buffers;
using System.IO.Compression;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Skills;

public sealed partial class SkillManager
{
    internal const long MaxArchiveBytes = 64L * 1024 * 1024;
    internal const long MaxExpandedArchiveBytes = 256L * 1024 * 1024;
    internal const int MaxArchiveEntries = 4096;
    private const string ExtractionPrefix = "seekclaw-skill-import-";
    private static readonly SemaphoreSlim ImportCommitGate = new(1);
    private static readonly uint[] ZipCrc32Table = CreateZipCrc32Table();

    // Compatibility for existing synchronous callers. CLI and daemon use the async API.
    public IReadOnlyList<SkillInfo> ImportGlobal(string path, WorkspaceInfo workspace, bool overwrite = false) =>
        ImportGlobalAsync(path, workspace, overwrite).GetAwaiter().GetResult();

    /// <summary>Downloads and imports a skill using the CLI's legacy fallback filename.</summary>
    public Task<IReadOnlyList<SkillInfo>> ImportGlobalFromUrlAsync(
        string url, WorkspaceInfo workspace, bool overwrite = false, CancellationToken cancellationToken = default) =>
        SkillImportDownload.WithFileAsync(url, _ => $"seekclaw-skill-{Guid.NewGuid():N}.zip",
            path => ImportGlobalAsync(path, workspace, overwrite, cancellationToken), cancellationToken);

    /// <summary>Imports Markdown, a SKILL.md directory, or a ZIP containing one or more skills.</summary>
    public async Task<IReadOnlyList<SkillInfo>> ImportGlobalAsync(
        string path, WorkspaceInfo workspace, bool overwrite = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Skill import file not found.", fullPath);

        var root = Path.GetFullPath(_globalSkillsDir);
        var staging = Directory.CreateDirectory(Path.Combine(root, ".import-" + Guid.NewGuid().ToString("N"))).FullName;
        var pending = new List<PendingSkill>();
        var preserveBackups = false;
        try
        {
            var input = OpenImportFile(fullPath);
            await using (input.ConfigureAwait(false))
            {
                if (!Path.GetExtension(fullPath).Equals(".md", StringComparison.OrdinalIgnoreCase)
                    && await IsZipArchiveAsync(input, cancellationToken).ConfigureAwait(false))
                {
                    var extractionRoot = Path.Combine(staging, ExtractionPrefix + Guid.NewGuid().ToString("N"));
                    await ExtractSkillArchiveAsync(input, extractionRoot, cancellationToken).ConfigureAwait(false);
                    await StageArchiveAsync(extractionRoot, fullPath).ConfigureAwait(false);
                }
                else
                {
                    await StageMarkdownAsync(fullPath).ConfigureAwait(false);
                }
            }

            await ImportCommitGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Once every rename succeeds, the import is committed. Cancellation observed
                // during the rename sequence rolls the entire bundle back.
                foreach (var item in pending)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ValidateDestination(item.Name, item.Destination, overwrite);
                }

                try
                {
                    foreach (var item in pending)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ValidateDestination(item.Name, item.Destination, overwrite);
                        if (Directory.Exists(item.Destination))
                        {
                            Directory.Move(item.Destination, item.Backup);
                            item.BackedUp = true;
                        }
                        Directory.Move(item.Staged, item.Destination);
                        item.Installed = true;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch (Exception failure)
                {
                    var rollbackFailures = new List<Exception>();
                    foreach (var item in pending.AsEnumerable().Reverse())
                    {
                        try
                        {
                            if (item.Installed) Directory.Move(item.Destination, item.Staged);
                            if (item.BackedUp) Directory.Move(item.Backup, item.Destination);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            rollbackFailures.Add(ex);
                        }
                    }
                    if (rollbackFailures.Count > 0)
                    {
                        preserveBackups = true;
                        rollbackFailures.Insert(0, failure);
                        throw new IOException($"Skill import rollback failed. Recovery files were retained in '{staging}'.",
                            new AggregateException(rollbackFailures));
                    }
                    throw;
                }
            }
            finally
            {
                ImportCommitGate.Release();
            }
        }
        finally
        {
            if (!preserveBackups) DeleteImportDirectory(staging);
        }

        return Discover(workspace);

        async Task StageArchiveAsync(string extractionRoot, string archivePath)
        {
            if (LooksLikeSkillDirectory(extractionRoot))
            {
                await StageDirectoryAsync(extractionRoot, Path.GetFileNameWithoutExtension(archivePath)).ConfigureAwait(false);
                return;
            }

            foreach (var directory in Directory.EnumerateDirectories(extractionRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (LooksLikeSkillDirectory(directory))
                    await StageDirectoryAsync(directory, Path.GetFileName(directory)).ConfigureAwait(false);
            }

            foreach (var markdown in Directory.EnumerateFiles(extractionRoot, "*.md"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(markdown);
                if (pending.Count > 0 && (name.Equals("README.md", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("CHANGELOG.md", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("LICENSE.md", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                await StageMarkdownAsync(markdown).ConfigureAwait(false);
            }

            if (pending.Count == 0)
                throw new InvalidDataException("ZIP did not contain any skill.yaml/prompt.txt skill folders or markdown files.");
        }

        async Task StageMarkdownAsync(string markdown)
        {
            var fileName = Path.GetFileName(markdown);
            if (fileName.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                await StageDirectoryAsync(Path.GetDirectoryName(markdown)!, "skill").ConfigureAwait(false);
                return;
            }
            var name = Path.GetFileNameWithoutExtension(markdown);
            var directory = StageSkill(name, GetDestination(name));
            await CopyImportFileAsync(markdown, Path.Combine(directory, "prompt.txt"), cancellationToken).ConfigureAwait(false);
            await WriteManifestAsync(directory, name, $"Imported from {fileName}", cancellationToken).ConfigureAwait(false);
        }

        async Task StageDirectoryAsync(string source, string fallbackName)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifest = LoadManifest(source);
            var name = !string.IsNullOrWhiteSpace(manifest?.Name) && !manifest.Name.StartsWith(ExtractionPrefix, StringComparison.OrdinalIgnoreCase)
                ? manifest.Name : fallbackName;
            var destination = GetDestination(name);
            var relative = Path.GetRelativePath(source, destination);
            if (relative == ".") return;
            if (IsChildPath(relative))
                throw new InvalidDataException("A skill cannot be imported into its own source directory.");

            var targetDirectory = StageSkill(name, destination);
            // The staging directory can lie under a local SKILL.md's parent. Do not
            // recursively copy the skills root's own transaction into the staged skill.
            await CopySkillFilesAsync(source, targetDirectory, staging, cancellationToken).ConfigureAwait(false);
            if (!File.Exists(Path.Combine(targetDirectory, "skill.yaml"))
                && !File.Exists(Path.Combine(targetDirectory, "skill.yml"))
                && !File.Exists(Path.Combine(targetDirectory, "SKILL.md")))
            {
                await WriteManifestAsync(targetDirectory, name, $"Imported skill {name}", cancellationToken).ConfigureAwait(false);
            }
        }

        string GetDestination(string name)
        {
            var destination = Path.GetFullPath(Path.Combine(root, SanitizeSkillName(name)));
            if (!IsChildPath(Path.GetRelativePath(root, destination)))
                throw new InvalidDataException($"Invalid global skill name '{name}'.");
            return destination;
        }

        string StageSkill(string name, string destination)
        {
            ValidateDestination(name, destination, overwrite);
            // Keep the existing last-wins behavior for repeated names when overwriting.
            if (!overwrite && pending.Any(item => Path.GetRelativePath(item.Destination, destination) == "."))
                throw new InvalidDataException($"A global skill named '{name}' already exists.");
            var staged = Directory.CreateDirectory(Path.Combine(staging, $"{pending.Count}.staged")).FullName;
            pending.Add(new PendingSkill(name, destination, staged, Path.Combine(staging, $"{pending.Count}.backup")));
            return staged;
        }

        void ValidateDestination(string name, string destination, bool allowOverwrite)
        {
            WorkspacePathGuard.Resolve(root, destination);
            if (!allowOverwrite && (Directory.Exists(destination) || File.Exists(destination)))
                throw new InvalidDataException($"A global skill named '{name}' already exists.");
            if (File.Exists(destination)) throw new InvalidDataException("The skill destination is a file.");
        }
    }

    private static bool IsChildPath(string relative) => !Path.IsPathRooted(relative)
        && relative is not ("." or "..")
        && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);

    private static async Task<bool> IsZipArchiveAsync(Stream input, CancellationToken ct)
    {
        var signature = new byte[4];
        if (await input.ReadAtLeastAsync(signature, signature.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false) != signature.Length)
            return false;
        input.Position = 0;
        return signature.AsSpan().SequenceEqual("PK\x03\x04"u8)
            || signature.AsSpan().SequenceEqual("PK\x05\x06"u8)
            || signature.AsSpan().SequenceEqual("PK\x07\x08"u8);
    }

    private static async Task ExtractSkillArchiveAsync(FileStream input, string destination, CancellationToken ct)
    {
        if (input.Length > MaxArchiveBytes)
            throw new InvalidDataException("Skill ZIP exceeds the 64 MiB archive size limit.");

        var archive = await ZipArchive.CreateAsync(input, ZipArchiveMode.Read,
            leaveOpen: true, entryNameEncoding: null, cancellationToken: ct).ConfigureAwait(false);
        await using (archive.ConfigureAwait(false))
        {
            var entries = archive.Entries;
            if (entries.Count > MaxArchiveEntries)
                throw new InvalidDataException($"Skill ZIP exceeds the {MaxArchiveEntries} entry limit.");

            long remaining = MaxExpandedArchiveBytes;
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Length < 0 || entry.Length > remaining)
                    throw new InvalidDataException("Skill ZIP exceeds the 256 MiB expanded size limit.");
                remaining -= entry.Length;
            }

            // Validate the output before extraction. .NET 10 can cap deflate output
            // at the declared length, so also check the CRC to catch truncated data.
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var content = await entry.OpenAsync(ct).ConfigureAwait(false);
                    await using var contentLease = content.ConfigureAwait(false);
                    var bytesLeft = entry.Length;
                    var checksum = uint.MaxValue;
                    int count;
                    while ((count = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, bytesLeft + 1)), ct)
                        .ConfigureAwait(false)) != 0)
                    {
                        bytesLeft -= count;
                        if (bytesLeft < 0) break;
                        checksum = AppendZipCrc32(checksum, buffer.AsSpan(0, count));
                    }
                    if (bytesLeft != 0 || ~checksum != entry.Crc32)
                        throw new InvalidDataException("Skill ZIP entry does not match its declared expanded size or CRC-32 checksum.");
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        input.Position = 0;
        await ZipFile.ExtractToDirectoryAsync(input, destination, cancellationToken: ct).ConfigureAwait(false);
    }

    private static uint[] CreateZipCrc32Table()
    {
        const uint polynomial = 0xedb88320; // Reflected CRC-32 polynomial used by ZIP.
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            var value = index;
            for (var bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) == 0 ? 0 : polynomial);
            table[index] = value;
        }
        return table;
    }

    private static uint AppendZipCrc32(uint checksum, ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes)
            checksum = (checksum >> 8) ^ ZipCrc32Table[(byte)(checksum ^ value)];
        return checksum;
    }

    private static async Task CopySkillFilesAsync(string source, string destination, string staging, CancellationToken ct)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            ct.ThrowIfCancellationRequested();
            if (Path.GetRelativePath(staging, entry) == ".") continue;
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Skill imports cannot contain symbolic links or reparse points.");
            var target = Path.Combine(destination, Path.GetFileName(entry));
            if ((attributes & FileAttributes.Directory) != 0)
                await CopySkillFilesAsync(entry, target, staging, ct).ConfigureAwait(false);
            else
            {
                Directory.CreateDirectory(destination);
                await CopyImportFileAsync(entry, target, ct).ConfigureAwait(false);
            }
        }
    }

    private static FileStream OpenImportFile(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read, bufferSize: 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task CopyImportFileAsync(string source, string destination, CancellationToken ct)
    {
        var input = OpenImportFile(source);
        await using var inputLease = input.ConfigureAwait(false);
        var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, bufferSize: 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (output.ConfigureAwait(false))
        {
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
        }
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
        File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
    }

    private static Task WriteManifestAsync(string directory, string name, string description, CancellationToken ct) =>
        File.WriteAllTextAsync(Path.Combine(directory, "skill.yaml"),
            $"name: \"{EscapeYaml(name)}\"\ndescription: \"{EscapeYaml(description)}\"\n", ct);

    internal static void DeleteImportDirectory(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed record PendingSkill(string Name, string Destination, string Staged, string Backup)
    {
        public bool BackedUp { get; set; }
        public bool Installed { get; set; }
    }
}
