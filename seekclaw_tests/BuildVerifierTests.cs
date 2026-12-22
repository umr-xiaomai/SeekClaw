using SeekClaw.Runtime.Verification;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class BuildVerifierTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("seekclaw-build-verifier-");

    public void Dispose()
    {
        try { _root.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void ResolveCommand_ResolvesNestedDotnetTargetsInsteadOfBareRootBuild()
    {
        WriteFile("StarloomArk.Tests/StarloomArk.Tests.csproj");
        WriteFile("starloomark_godot/StarloomArk.csproj");
        WriteFile("starloomark_webapi/starloomark_webapi.csproj");
        WriteFile("starloomark_webapi/starloomark_webapi.slnx");
        WriteFile("starloomark_webapi.Tests/starloomark_webapi.Tests.csproj");
        var workspace = new WorkspaceInfo { Root = _root.FullName, ProjectKinds = ["dotnet"] };

        Assert.Equal(
            "dotnet build \"StarloomArk.Tests/StarloomArk.Tests.csproj\" --nologo -v q"
            + " && dotnet build \"starloomark_godot/StarloomArk.csproj\" --nologo -v q"
            + " && dotnet build \"starloomark_webapi.Tests/starloomark_webapi.Tests.csproj\" --nologo -v q"
            + " && dotnet build \"starloomark_webapi/starloomark_webapi.slnx\" --nologo -v q",
            new BuildVerifier().ResolveCommand(workspace));
    }

    [Fact]
    public void ResolveCommand_KeepsExistingBareCommandForSingleRootTarget()
    {
        WriteFile("Demo.slnx");
        var workspace = new WorkspaceInfo { Root = _root.FullName, ProjectKinds = ["dotnet"] };
        Assert.Equal("dotnet build --nologo -v q", new BuildVerifier().ResolveCommand(workspace));
    }

    [Fact]
    public void ResolveCommand_ReturnsNullWhenDotnetKindHasNoProjectTargets()
    {
        Directory.CreateDirectory(Path.Combine(_root.FullName, ".git"));
        var workspace = new WorkspaceInfo { Root = _root.FullName, ProjectKinds = ["dotnet"] };
        Assert.Null(new BuildVerifier().ResolveCommand(workspace));
    }

    [Fact]
    public void ResolveCommand_PrefersExplicitConfiguredCommand()
    {
        WriteFile("starloomark_godot/StarloomArk.csproj");
        var workspace = new WorkspaceInfo
        {
            Root = _root.FullName, ProjectKinds = ["dotnet"],
            Config = new SeekClaw.Runtime.Configuration.WorkspaceConfig { VerifyCommand = "custom check" },
        };
        Assert.Equal("custom check", new BuildVerifier().ResolveCommand(workspace));
    }

    private void WriteFile(string relativePath)
    {
        var path = Path.Combine(_root.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }
}
