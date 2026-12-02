using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Skills;
using SeekClaw.Runtime.Workspaces;
using Xunit;

namespace SeekClaw.Tests;

public sealed class SkillImportTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("seekclaw-skill-tests-").FullName;
    private string Installed => Path.Combine(_root, "installed");
    private string Downloads => Path.Combine(_root, "downloads");
    private WorkspaceInfo Workspace => new() { Root = _root, ProjectKinds = [] };
    private ConfigStore Config => new(Path.Combine(_root, "config.json"), Path.Combine(_root, "state.json"));
    private SkillManager Manager(ConfigStore? config = null) => new(config ?? Config, new PromptRegistry(), Installed);

    [Fact]
    public async Task StreamedArchiveInstallsAllFormatsAndPreservesDisabledState()
    {
        var config = Config;
        config.State.DisabledSkills["alpha"] = "";
        var manager = Manager(config);
        var archive = MakeArchive(zip =>
        {
            AddEntry(zip, "alpha/skill.yml", "name: alpha\n");
            AddEntry(zip, "alpha/prompt.txt", "new alpha");
            AddEntry(zip, "alpha/references/details.txt", "supporting file");
            AddEntry(zip, "beta/SKILL.md", "---\nname: beta\n---\n# Beta");
            AddEntry(zip, "gamma.md", "# Gamma");
            AddEntry(zip, "README.md", "# Bundle docs");
        });
        WriteInput("alpha.md", "old alpha");
        await manager.ImportGlobalAsync(Path.Combine(_root, "alpha.md"), Workspace);

        using var client = TestClient(new StreamContent(new MemoryStream(await File.ReadAllBytesAsync(archive))));
        var skills = await SkillImportDownload.WithFileAsync("https://example.test/bundle", _ => "bundle.zip",
            path => manager.ImportGlobalAsync(path, Workspace, overwrite: true), default, client, Downloads);

        Assert.Equal(new[] { "alpha", "beta", "gamma" }, skills.Select(skill => skill.Name));
        Assert.False(skills[0].Enabled);
        Assert.Equal("new alpha", File.ReadAllText(skills[0].PromptFile));
        Assert.Equal("supporting file", File.ReadAllText(Path.Combine(skills[0].Directory, "references", "details.txt")));
        Assert.Equal("# Gamma", File.ReadAllText(skills[2].PromptFile));
        AssertNoStaging();
        Assert.Empty(Directory.EnumerateFileSystemEntries(Downloads));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IncompleteDownloadCleansPartialFileAndNeverStartsInstall(bool cancel)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var userCancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var body = new InterruptedBody(cancel);
        using var client = TestClient(new StreamContent(body));
        var enteredImport = false;
        var download = SkillImportDownload.WithFileAsync("https://example.test/bundle", _ => "bundle.zip",
            _ => { enteredImport = true; return Task.FromResult(0); }, userCancellation.Token, client, Downloads);

        await body.WaitingForNextRead.Task.WaitAsync(deadline.Token);
        Assert.Single(Directory.EnumerateFiles(Downloads, "*.zip", SearchOption.AllDirectories));
        if (cancel)
        {
            userCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        }
        else
        {
            body.FailRead.TrySetResult();
            await Assert.ThrowsAsync<IOException>(() => download);
        }
        Assert.False(enteredImport);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Downloads));
    }

    [Fact]
    public async Task AlreadyCancelledImportDoesNotCreateInstallationDirectory()
    {
        var file = WriteInput("sample.md", "sample");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Manager().ImportGlobalAsync(
            file, Workspace, cancellationToken: new CancellationToken(canceled: true)));
        Assert.False(Directory.Exists(Installed));
    }

    [Fact]
    public async Task LateBundleConflictKeepsOriginalInstallationAndCleansStaging()
    {
        var manager = Manager();
        await manager.ImportGlobalAsync(WriteInput("alpha.md", "original alpha"), Workspace);
        File.WriteAllText(Path.Combine(Installed, "bad"), "existing non-skill file");
        var archive = MakeArchive(zip =>
        {
            AddEntry(zip, "alpha/prompt.txt", "replacement alpha");
            AddEntry(zip, "fresh/prompt.txt", "new skill");
            AddEntry(zip, "bad.md", "destination is blocked");
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => manager.ImportGlobalAsync(archive, Workspace, overwrite: true));

        Assert.Equal("original alpha", File.ReadAllText(Path.Combine(Installed, "alpha", "prompt.txt")));
        Assert.False(Directory.Exists(Path.Combine(Installed, "fresh")));
        Assert.Equal("existing non-skill file", File.ReadAllText(Path.Combine(Installed, "bad")));
        AssertNoStaging();
    }

    [Fact]
    public async Task FailedReplacementRenameRestoresEarlierSkill()
    {
        if (!OperatingSystem.IsWindows()) return;
        var manager = Manager();
        await manager.ImportGlobalAsync(WriteInput("alpha.md", "original alpha"), Workspace);
        await manager.ImportGlobalAsync(WriteInput("locked.md", "original locked skill"), Workspace);
        var archive = MakeArchive(zip =>
        {
            AddEntry(zip, "alpha/prompt.txt", "replacement alpha");
            AddEntry(zip, "locked.md", "replacement locked skill");
        });
        var lockedPath = Path.Combine(Installed, "locked", "prompt.txt");

        using (File.Open(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => manager.ImportGlobalAsync(archive, Workspace, overwrite: true));
        }

        Assert.Equal("original alpha", File.ReadAllText(Path.Combine(Installed, "alpha", "prompt.txt")));
        Assert.Equal("original locked skill", File.ReadAllText(lockedPath));
        AssertNoStaging();
    }

    [Fact]
    public async Task TraversalEntryCannotEscapeAndExtractionIsCleaned()
    {
        var archive = MakeArchive(zip =>
        {
            AddEntry(zip, "prompt.txt", "valid file extracted first");
            AddEntry(zip, "../../../escaped.txt", "outside destination");
        });

        await Assert.ThrowsAnyAsync<IOException>(() => Manager().ImportGlobalAsync(archive, Workspace));

        Assert.False(File.Exists(Path.Combine(_root, "escaped.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Installed));
    }

    [Fact]
    public async Task TooManyArchiveEntriesAreRejected()
    {
        var archive = MakeArchive(zip =>
        {
            for (var i = 0; i <= SkillManager.MaxArchiveEntries; i++) zip.CreateEntry($"entry-{i}.md");
        });
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Manager().ImportGlobalAsync(archive, Workspace));

        Assert.Contains("entry limit", failure.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Installed));
    }

    [Theory]
    [InlineData(1u, "declared expanded size")]
    [InlineData((uint)SkillManager.MaxExpandedArchiveBytes + 1, "expanded size limit")]
    public async Task InvalidExpandedSizeIsRejected(uint declaredSize, string reason)
    {
        var archive = MakeArchive(zip => AddEntry(zip, "prompt.txt", "actual size exceeds one byte"));
        var bytes = await File.ReadAllBytesAsync(archive);
        var centralEntry = bytes.AsSpan().IndexOf("PK\x01\x02"u8);
        Assert.True(centralEntry > 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(centralEntry + 24), declaredSize);
        await File.WriteAllBytesAsync(archive, bytes);

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Manager().ImportGlobalAsync(archive, Workspace));

        Assert.Contains(reason, failure.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Installed));
    }

    [Fact]
    public async Task ExpandedLimitAppliesAcrossEntries()
    {
        var archive = MakeArchive(zip =>
        {
            AddEntry(zip, "prompt.txt", "first");
            AddEntry(zip, "reference.txt", "second");
        });
        var bytes = await File.ReadAllBytesAsync(archive);
        var firstEntry = bytes.AsSpan().IndexOf("PK\x01\x02"u8);
        var secondEntry = bytes.AsSpan().LastIndexOf("PK\x01\x02"u8);
        Assert.InRange(firstEntry, 1, secondEntry - 1);
        var declaredSize = (uint)(SkillManager.MaxExpandedArchiveBytes / 2 + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(firstEntry + 24), declaredSize);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(secondEntry + 24), declaredSize);
        await File.WriteAllBytesAsync(archive, bytes);

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Manager().ImportGlobalAsync(archive, Workspace));

        Assert.Contains("expanded size limit", failure.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Installed));
    }

    [Fact]
    public async Task OversizedLocalArchiveIsRejectedBeforeParsing()
    {
        var archive = MakeArchive(zip => AddEntry(zip, "prompt.txt", "sample"));
        using (var file = File.OpenWrite(archive))
            file.SetLength(SkillManager.MaxArchiveBytes + 1);

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Manager().ImportGlobalAsync(archive, Workspace));

        Assert.Contains("archive size limit", failure.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Installed));
    }

    [Fact]
    public async Task OversizedDownloadDoesNotOpenBodyOrCreateTempDirectory()
    {
        using var body = new InterruptedBody(cancel: true);
        using var content = new StreamContent(body);
        content.Headers.ContentLength = SkillManager.MaxArchiveBytes + 1;
        using var client = TestClient(content);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => SkillImportDownload.WithFileAsync(
            "https://example.test/bundle", _ => "bundle.zip", _ => Task.FromResult(0), default, client, Downloads));

        Assert.Contains("size limit", failure.Message);
        Assert.Equal(0, body.Reads);
        Assert.False(Directory.Exists(Downloads));
    }

    [Fact]
    public async Task DownloadWithNoContentLengthIsCappedAndCleaned()
    {
        using var body = new InterruptedBody(cancel: true, bytesBeforeInterruption: SkillManager.MaxArchiveBytes + 1);
        using var client = TestClient(new StreamContent(body));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var enteredImport = false;

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => SkillImportDownload.WithFileAsync(
            "https://example.test/bundle", _ => "bundle.zip", _ => { enteredImport = true; return Task.FromResult(0); },
            deadline.Token, client, Downloads));

        Assert.Contains("size limit", failure.Message);
        Assert.False(enteredImport);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Downloads));
    }

    private static HttpClient TestClient(HttpContent content) => new(new TestHandler(content));

    private string WriteInput(string filename, string text)
    {
        var path = Path.Combine(_root, filename);
        File.WriteAllText(path, text);
        return path;
    }

    private string MakeArchive(Action<ZipArchive> entries)
    {
        var path = Path.Combine(_root, "bundle.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        entries(archive);
        return path;
    }

    private static void AddEntry(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(text);
    }

    private void AssertNoStaging() => Assert.DoesNotContain(Directory.EnumerateDirectories(Installed),
        path => Path.GetFileName(path).StartsWith('.'));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class TestHandler(HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    private sealed class InterruptedBody(bool cancel, long bytesBeforeInterruption = 4) : Stream
    {
        private long _bytesRemaining = bytesBeforeInterruption;
        public TaskCompletionSource WaitingForNextRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FailRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (_bytesRemaining > 0)
            {
                var count = (int)Math.Min(_bytesRemaining, buffer.Length);
                buffer.Span[..count].Clear();
                _bytesRemaining -= count;
                return count;
            }
            WaitingForNextRead.TrySetResult();
            if (cancel) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            else await FailRead.Task.WaitAsync(cancellationToken);
            throw new IOException("Connection interrupted.");
        }
    }
}
