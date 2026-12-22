using System.Text;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Tools.Builtin;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class ToolSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "seekclaw-tool-safety-tests", Guid.NewGuid().ToString("N"));
    private readonly string _outside = Path.Combine(
        Path.GetTempPath(), "seekclaw-tool-safety-outside", Guid.NewGuid().ToString("N"));

    public ToolSafetyTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        try { if (Directory.Exists(_outside)) Directory.Delete(_outside, recursive: true); } catch { }
    }

    [Fact]
    public void ResolvePath_RejectsTraversalAndAbsolutePathsOutsideWorkspace()
    {
        var context = Context(_root);

        Assert.Throws<UnauthorizedAccessException>(() => context.ResolvePath("../escape.txt"));
        Assert.Throws<UnauthorizedAccessException>(
            () => context.ResolvePath(Path.Combine(_outside, "escape.txt")));
    }

    [Fact]
    public void ResolvePath_RejectsSymlinkedDirectoryOutsideWorkspace()
    {
        var link = Path.Combine(_root, "outside-link");
        try
        {
            Directory.CreateSymbolicLink(link, _outside);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return; // Windows may require developer mode / elevation to create symlinks.
        }

        var context = Context(_root);
        Assert.Throws<UnauthorizedAccessException>(() => context.ResolvePath("outside-link/escape.txt"));
    }

    [Fact]
    public async Task AdditionalWorkspaceFolders_AreReadableWritableAndSupportWorkingDirectories()
    {
        var extra = Path.Combine(_root, "extra-folder");
        Directory.CreateDirectory(extra);
        var extraFile = Path.Combine(extra, "note.txt");
        await File.WriteAllTextAsync(extraFile, "inside extra workspace");
        var workspace = new WorkspaceInfo
        {
            Root = _root,
            ProjectKinds = [],
            WorkspaceFolders = [extra],
            Config = new WorkspaceConfig { Mode = "edit" },
        };
        var context = new ToolContext
        {
            Workspace = workspace,
            Events = new EventBus(),
            Agent = new AgentConfig(),
            ApprovalMode = SeekClaw.Runtime.Agents.AgentMode.Edit,
        };

        Assert.Equal(Path.GetFullPath(extraFile), context.ResolvePath(extraFile));
        Assert.Equal(Path.GetFullPath(extra), context.ResolveWorkspaceDirectory(extra));
        var read = await new ReadFileTool(new NullPrompts()).ExecuteAsync(new JsonObject { ["path"] = extraFile }, context, CancellationToken.None);
        Assert.True(read.Success, read.Output);
        Assert.Contains("inside extra workspace", read.Output);
        var write = await new WriteFileTool(new NullPrompts()).ExecuteAsync(new JsonObject
        {
            ["path"] = Path.Combine(extra, "created.txt"),
            ["content"] = "created in extra workspace",
        }, context, CancellationToken.None);
        Assert.True(write.Success, write.Output);
        Assert.Equal("created in extra workspace", await File.ReadAllTextAsync(Path.Combine(extra, "created.txt")));
        Assert.Throws<UnauthorizedAccessException>(() => context.ResolvePath(Path.Combine(_outside, "escape.txt")));

        var fullContext = new ToolContext
        {
            Workspace = workspace, Events = new EventBus(), Agent = new AgentConfig(),
            ApprovalMode = SeekClaw.Runtime.Agents.AgentMode.Full,
        };
        Assert.Equal(Path.GetFullPath(Path.Combine(extra, "..", "other.txt")),
            fullContext.ResolvePath(Path.Combine(extra, "..", "other.txt")));
        Assert.Equal(Path.GetFullPath(extra), fullContext.ResolveWorkspaceDirectory(extra));
    }

    [Theory]
    [InlineData("screen.png", "image/png")]
    [InlineData("photo.JPG", "image/jpeg")]
    [InlineData("shot.jpeg", "image/jpeg")]
    [InlineData("preview.webp", "image/webp")]
    [InlineData("anim.gif", "image/gif")]
    public async Task ReadFile_AttachesSupportedImagesForVisualInspection(string fileName, string mediaType)
    {
        var bytes = mediaType switch
        {
            "image/png" => new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0xDE, 0xAD, 0xBE, 0xEF },
            "image/jpeg" => new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 },
            "image/webp" => [.. "RIFF"u8, 0x10, 0x00, 0x00, 0x00, .. "WEBP"u8, 0x01, 0x02],
            "image/gif" => [.. "GIF89a"u8, 0x01, 0x00, 0x01, 0x00],
            _ => throw new ArgumentOutOfRangeException(nameof(mediaType)),
        };
        var path = Path.Combine(_root, fileName);
        await File.WriteAllBytesAsync(path, bytes);
        var context = Context(_root);

        var result = await new ReadFileTool(new NullPrompts()).ExecuteAsync(
            new JsonObject { ["path"] = fileName }, context, CancellationToken.None);

        Assert.True(result.Success, result.Output);
        var image = Assert.Single(result.Images!);
        Assert.Equal(mediaType, image.MediaType);
        Assert.Equal(fileName, image.Name);
        Assert.Equal(Convert.ToBase64String(bytes), image.Data);
        Assert.Equal(bytes.Length, image.SizeBytes);
        Assert.Equal(path, result.FilePath);
        Assert.Contains("attached", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\uFFFD", result.Output);
    }

    [Fact]
    public async Task ReadFile_ConvertsOtherImagesAndRejectsOversizedAttachments()
    {
        var context = Context(_root);
        var tool = new ReadFileTool(new NullPrompts());
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02 };
        var sniffedPath = Path.Combine(_root, "capture.data");
        await File.WriteAllBytesAsync(sniffedPath, pngBytes);
        var sniffed = await tool.ExecuteAsync(new JsonObject { ["path"] = "capture.data" }, context, CancellationToken.None);
        Assert.True(sniffed.Success, sniffed.Output);
        var sniffedImage = Assert.Single(sniffed.Images!);
        Assert.Equal("image/png", sniffedImage.MediaType);
        Assert.Equal("capture.data", sniffedImage.Name);
        Assert.Equal(Convert.ToBase64String(pngBytes), sniffedImage.Data);

        if (OperatingSystem.IsWindows())
        {
            var bmpPath = Path.Combine(_root, "legacy.bmp");
            await File.WriteAllBytesAsync(bmpPath, OnePixelBmp());
            var bmp = await tool.ExecuteAsync(new JsonObject { ["path"] = "legacy.bmp" }, context, CancellationToken.None);
            Assert.True(bmp.Success, bmp.Output);
            var converted = Assert.Single(bmp.Images!);
            Assert.Equal("image/png", converted.MediaType);
            Assert.Equal("legacy.bmp", converted.Name);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A },
                Convert.FromBase64String(converted.Data)[..8]);
        }

        var broken = Path.Combine(_root, "broken.bmp");
        await File.WriteAllBytesAsync(broken, [0x42, 0x4D, 0x00, 0x00]);
        var failed = await tool.ExecuteAsync(new JsonObject { ["path"] = "broken.bmp" }, context, CancellationToken.None);
        Assert.False(failed.Success);
        Assert.Contains("Unable to decode image", failed.Output);
        Assert.Null(failed.Images);

        var large = Path.Combine(_root, "large.png");
        await using (var stream = File.Create(large)) stream.SetLength(ImageFileSupport.MaxImageBytes + 1);
        var oversized = await tool.ExecuteAsync(new JsonObject { ["path"] = "large.png" }, context, CancellationToken.None);
        Assert.False(oversized.Success);
        Assert.Contains("too large to attach", oversized.Output);
        Assert.Null(oversized.Images);
    }

    private static byte[] OnePixelBmp()
    {
        var bytes = new byte[58];
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        BitConverter.GetBytes(58).CopyTo(bytes, 2);
        BitConverter.GetBytes(54).CopyTo(bytes, 10);
        BitConverter.GetBytes(40).CopyTo(bytes, 14);
        BitConverter.GetBytes(1).CopyTo(bytes, 18);
        BitConverter.GetBytes(1).CopyTo(bytes, 22);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 26);
        BitConverter.GetBytes((short)24).CopyTo(bytes, 28);
        BitConverter.GetBytes(4).CopyTo(bytes, 34);
        bytes[54] = 0xFF;
        return bytes;
    }

    [Fact]
    public async Task EditFile_PreservesUtf16BomAndCrlf()
    {
        var path = Path.Combine(_root, "crlf.txt");
        var encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        await File.WriteAllTextAsync(path, "alpha\r\nbeta\r\ngamma\r\n", encoding);

        var tool = new EditFileTool(new NullPrompts());
        var result = await tool.ExecuteAsync(new JsonObject
        {
            ["path"] = "crlf.txt",
            ["old_string"] = "beta\ngamma",
            ["new_string"] = "BETA\nGAMMA",
        }, Context(_root), CancellationToken.None);

        Assert.True(result.Success, result.Output);
        var bytes = await File.ReadAllBytesAsync(path);
        Assert.Equal([0xFF, 0xFE], bytes[..2]);
        Assert.Equal("alpha\r\nBETA\r\nGAMMA\r\n", encoding.GetString(bytes, 2, bytes.Length - 2));
    }

    [Theory]
    [InlineData("git status", true)]
    [InlineData("git log -n 5", true)]
    [InlineData("git show 060ca71", true)]
    [InlineData("git diff HEAD~1", true)]
    [InlineData("ls -la", true)]
    [InlineData("dir /b", true)]
    [InlineData("cat README.md", true)]
    [InlineData("rg 'function' src/", true)]
    [InlineData("pwd", true)]
    [InlineData("echo hello", true)]
    [InlineData("git log | head -n 10", true)]
    [InlineData("git status 2>&1", true)]
    [InlineData("tasklist /FI \"PID eq 30676\" 2>&1 | tail -3", true)]
    [InlineData("git status --short | grep -v doc | wc -l", true)]
    [InlineData("powershell -NoProfile -Command \"Get-Process -Id 30676 | Select-Object Id | Format-List\"", true)]
    [InlineData("powershell -NoProfile -Command \"Stop-Process -Id 30676\"", false)]
    [InlineData("powershell -NoProfile -Command \"[System.IO.File]::Open('a','Open')\"", false)]
    [InlineData("echo hello > out.txt 2>&1", false)]
    [InlineData("git commit -m 'feat'", false)]
    [InlineData("rm -rf src/", false)]
    [InlineData("echo hello > out.txt", false)]
    [InlineData("dotnet build", false)]
    [InlineData("npm install", false)]
    [InlineData("rm -v temp.txt", false)]
    [InlineData("git -C repo commit -m x", false)]
    public void BashTool_IsReadOnlyCommand_DetectsReadActionsAccurately(string command, bool expectedReadOnly)
    {
        Assert.Equal(expectedReadOnly, BashTool.IsReadOnlyCommand(command));
    }

    [Theory]
    [InlineData("git status --short --branch", false)]
    [InlineData("git add -A", false)]
    [InlineData("git commit -m 'feat'", false)]
    [InlineData("git commit -m \"title\" -m \"body\"", false)]
    [InlineData("git push origin master", false)]
    [InlineData("git fetch origin", false)]
    [InlineData("git tag v1.0.0", false)]
    [InlineData("git branch feature", false)]
    [InlineData("git remote add origin https://example.invalid/repo.git", false)]
    [InlineData("git -C repo commit -m x", false)]
    [InlineData("git -c user.name=test commit -m x", false)]
    [InlineData("git add -A && git commit -m 'feat' && git push origin master", false)]
    [InlineData("powershell -NoProfile -Command \"git commit -m 'feat'\"", false)]
    [InlineData("git checkout main", true)]
    [InlineData("git reset --hard", true)]
    [InlineData("git pull --rebase", true)]
    [InlineData("git merge feature", true)]
    [InlineData("git stash", true)]
    [InlineData("git clean -fd", true)]
    [InlineData("git cherry-pick abc123", true)]
    [InlineData("git add -A && dotnet build", true)]
    [InlineData("dotnet build --nologo -v q", true)]
    [InlineData("rm -rf src", true)]
    [InlineData("echo hello > out.txt", true)]
    public void BashTool_CanChangeWorkspaceFiles_TreatsGitMetadataAsNonMutating(string command, bool expected)
    {
        Assert.Equal(expected, BashTool.CanChangeWorkspaceFiles(command));
    }

    [Fact]
    public void BashTool_IsReadOnlyCommand_RecognizesPowerShellInspectionPipelines()
    {
        const string listing = """Get-ChildItem -Force | Select-Object Mode,Length,Name | Format-Table -AutoSize; Write-Output '--- git ---'; git log --oneline -10; Write-Output '--- counts ---'; (Get-ChildItem -Recurse -File -Include *.cs,*.gd,*.tscn,*.json | Measure-Object).Count""";
        Assert.True(BashTool.IsReadOnlyCommand(listing));
        Assert.False(BashTool.CanChangeWorkspaceFiles(listing));

        const string scriptBlocks = """Write-Output '=== Godot Scripts ==='; Get-ChildItem starloomark_godot/Scripts -Recurse -File -Filter *.cs | ForEach-Object { '{0,6} {1}' -f (Get-Content $_.FullName | Measure-Object -Line).Lines, $_.FullName.Replace((Get-Location).Path + '\','') }; Write-Output '=== Data ==='; Get-ChildItem starloomark_godot/Data, starloomark_webapi/Resources, starloomark_godot/Scenes -Recurse -File | ForEach-Object { '{0,7} {1}' -f $_.Length, $_.FullName.Replace((Get-Location).Path + '\','') }""";
        Assert.True(BashTool.IsReadOnlyCommand(scriptBlocks));
        Assert.False(BashTool.CanChangeWorkspaceFiles(scriptBlocks));

        const string writeCommand = """Get-ChildItem | ForEach-Object { Set-Content $_.FullName 'x' }""";
        const string removeCommand = """Get-ChildItem | ForEach-Object { Remove-Item $_.FullName }""";
        const string deleteMethod = """Get-ChildItem | ForEach-Object { $_.Delete() }""";
        const string assignment = """$target = 'out.txt'; Write-Output $target""";
        const string externalCommand = """Get-ChildItem | ForEach-Object { dotnet build }""";
        const string redirection = """Get-ChildItem | ForEach-Object { Write-Output $_.Name > out.txt }""";
        foreach (var command in new[] { writeCommand, removeCommand, deleteMethod, assignment, externalCommand, redirection })
            Assert.False(BashTool.IsReadOnlyCommand(command), command);
    }

    [Fact]
    public void BashTool_IsReadOnlyCommand_RecognizesWindowsStderrDiscardInPowerShell()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string command = """Get-ChildItem -Force | Select-Object Mode,Length,Name | Format-Table -AutoSize; Write-Output '--- git ---'; git log --oneline -8 2>$null; Write-Output '--- counts ---'; (Get-ChildItem -Recurse -File -Include *.cs,*.gd,*.tscn,*.json | Measure-Object).Count""";
        Assert.True(BashTool.IsReadOnlyCommand(command));
        Assert.False(BashTool.CanChangeWorkspaceFiles(command));
    }

    [Theory]
    [InlineData("findstr /S /N /C:\"Prepare(\" /C:\"Activate(\" /C:\"HoldPending(\" ha_webapi\\*.cs ha_webapi\\Controllers\\*.cs 2>nul | more +0", true)]
    [InlineData("findstr /N pattern file.txt 2> NUL|more", true)]
    [InlineData("findstr /N pattern file.txt 2>nul.log | more", false)]
    [InlineData("findstr /N pattern file.txt 2>logs/nul | more", false)]
    [InlineData("findstr /N pattern file.txt 2>nul > result.txt", false)]
    [InlineData("dotnet build 2>nul", false)]
    public void BashTool_IsReadOnlyCommand_RecognizesWindowsStderrDiscard(string command, bool expectedReadOnlyOnWindows)
    {
        Assert.Equal(OperatingSystem.IsWindows() && expectedReadOnlyOnWindows, BashTool.IsReadOnlyCommand(command));
    }

    [Fact]
    public void PromptVariables_MapApprovalModesAndHonorExplicitOverride()
    {
        Assert.Equal("on-request", PromptVariables.Build(null, null, mode: "manual")["approval_policy"]);
        Assert.Equal("on-request", PromptVariables.Build(null, null, mode: "guardrail")["approval_policy"]);
        Assert.Equal("read_only", PromptVariables.Build(null, null, mode: "manual")["sandbox_mode"]);
        Assert.Equal("workspace_write", PromptVariables.Build(null, null, mode: "guardrail")["sandbox_mode"]);
        Assert.Equal("unrestricted", PromptVariables.Build(null, null, mode: "full")["sandbox_mode"]);
        Assert.Equal("never", PromptVariables.Build(null, null, mode: "auto")["approval_policy"]);
        Assert.Equal("explicit",
            PromptVariables.Build(null, null, mode: "manual", approvalPolicy: "explicit")["approval_policy"]);
    }

    private static ToolContext Context(string root) => new()
    {
        Workspace = new WorkspaceInfo { Root = root, ProjectKinds = [] },
        Events = new EventBus(),
        Agent = new AgentConfig(),
    };

    private sealed class NullPrompts : IPromptProvider
    {
        public string? TryGet(string key) => null;
        public string Get(string key) => "";
        public string Render(string template, IReadOnlyDictionary<string, string> variables) => template;
        public string? GetRendered(string key, IReadOnlyDictionary<string, string> variables) => null;
        public void SetWorkspaceRoot(string? promptsDir) { }
    }
}
