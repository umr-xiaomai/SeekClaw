using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CliWrap;
using CliWrap.Buffered;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Verification;

public sealed record VerifyResult(bool Success, string Command, string Output);

public interface IVerifier
{
    /// <summary>Returns the build/check command for this workspace, or null when none applies.</summary>
    string? ResolveCommand(WorkspaceInfo workspace);

    Task<VerifyResult> VerifyAsync(WorkspaceInfo workspace, CancellationToken ct);
}

/// <summary>
/// Runs the project's build/check command after the agent edits files, so failures
/// feed straight back into the repair loop.
/// </summary>
public sealed class BuildVerifier : IVerifier
{
    private const int MaximumDotnetTargets = 32;
    private const int MaximumSearchDepth = 4;

    public string? ResolveCommand(WorkspaceInfo workspace) =>
        ResolveCommands(workspace) is { Count: > 0 } commands ? string.Join(" && ", commands) : null;

    private static IReadOnlyList<string> ResolveCommands(WorkspaceInfo workspace)
    {
        if (workspace.IsSsh) return [];
        if (!string.IsNullOrWhiteSpace(workspace.Config?.VerifyCommand))
            return [workspace.Config.VerifyCommand];

        foreach (var kind in workspace.ProjectKinds)
        {
            switch (kind)
            {
                case "dotnet": return ResolveDotnetCommands(workspace.Root);
                case "rust": return ["cargo check --quiet"];
                case "go": return ["go build ./..."];
                case "node":
                    var packageJson = Path.Combine(workspace.Root, "package.json");
                    try
                    {
                        if (File.Exists(packageJson)
                            && JsonNode.Parse(File.ReadAllText(packageJson)) is JsonObject pkg
                            && pkg["scripts"] is JsonObject scripts
                            && scripts["build"] is not null)
                            return ["npm run build"];
                    }
                    catch (Exception ex) when (ex is IOException or JsonException) { }
                    break;
            }
        }
        return [];
    }

    /// <summary>
    /// A root-level solution or project keeps the generic command. Repositories that only keep
    /// projects in child directories get explicit targets instead of a bare `dotnet build`
    /// that fails with MSB1003 before compiling anything.
    /// </summary>
    private static IReadOnlyList<string> ResolveDotnetCommands(string root)
    {
        if (!Directory.Exists(root)) return [];
        var rootSolutions = SafeEnumerateFiles(root, "*.slnx")
            .Concat(SafeEnumerateFiles(root, "*.sln"))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (rootSolutions.Count == 1 && SafeEnumerateFiles(root, "*.csproj").Count() == 0)
            return ["dotnet build --nologo -v q"];
        if (rootSolutions.Count > 0)
            return rootSolutions.Select(path => BuildTargetCommand(Path.GetFileName(path))).ToList();

        var rootProjects = SafeEnumerateFiles(root, "*.csproj")
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (rootProjects.Count == 1) return ["dotnet build --nologo -v q"];
        if (rootProjects.Count > 1)
            return rootProjects.Select(path => BuildTargetCommand(Path.GetFileName(path))).ToList();

        var targets = new List<string>();
        foreach (var directory in SafeEnumerateDirectories(root))
            CollectDotnetTargets(directory, root, targets, depth: 1);
        targets = targets.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Take(MaximumDotnetTargets)
            .ToList();
        return targets.Select(BuildTargetCommand).ToList();
    }

    private static void CollectDotnetTargets(DirectoryInfo directory, string root, List<string> targets, int depth)
    {
        if (depth > MaximumSearchDepth || targets.Count >= MaximumDotnetTargets || IsExcludedDirectory(directory.Name))
            return;
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return;

        var solutions = SafeEnumerateFiles(directory.FullName, "*.slnx")
            .Concat(SafeEnumerateFiles(directory.FullName, "*.sln"))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (solutions.Count > 0)
        {
            targets.AddRange(solutions.Select(path => RelativePath(root, path)));
            return;
        }

        var projects = SafeEnumerateFiles(directory.FullName, "*.csproj")
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        targets.AddRange(projects.Select(path => RelativePath(root, path)));

        try
        {
            foreach (var child in directory.EnumerateDirectories().OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
                CollectDotnetTargets(child, root, targets, depth + 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsExcludedDirectory(string name) =>
        name.StartsWith('.')
        || name.Equals("bin", StringComparison.OrdinalIgnoreCase)
        || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
        || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
        || name.Equals("packages", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> SafeEnumerateFiles(string directory, string pattern)
    {
        try { return Directory.EnumerateFiles(directory, pattern).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<DirectoryInfo> SafeEnumerateDirectories(string root)
    {
        try { return new DirectoryInfo(root).EnumerateDirectories().ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string RelativePath(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string BuildTargetCommand(string relativePath) =>
        $"dotnet build \"{relativePath}\" --nologo -v q";

    public async Task<VerifyResult> VerifyAsync(WorkspaceInfo workspace, CancellationToken ct)
    {
        var commands = ResolveCommands(workspace);
        if (commands.Count == 0)
            return new VerifyResult(true, "", "No verification command applies to this workspace.");
        var displayCommand = commands.Count == 1 ? commands[0] : string.Join(" && ", commands);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(10));

        try
        {
            var combined = new StringBuilder();
            foreach (var command in commands)
            {
                var (shell, args) = ResolveShell(command);
                var launch = Cli.Wrap(shell)
                    .WithArguments(args)
                    .WithWorkingDirectory(workspace.Root)
                    .WithValidation(CommandResultValidation.None);
                if (VendoredPowerShell.IsRequired)
                    launch = launch.WithEnvironmentVariables(env =>
                    {
                        foreach (var (name, value) in VendoredPowerShell.ChildEnvironment)
                            env.Set(name, value);
                    });
                var result = await launch.ExecuteBufferedAsync(cts.Token).ConfigureAwait(false);

                var output = new StringBuilder(result.StandardOutput);
                if (result.StandardError.Length > 0) output.AppendLine().Append(result.StandardError);
                var text = output.ToString().Trim();
                if (commands.Count > 1)
                {
                    if (combined.Length > 0) combined.AppendLine();
                    combined.Append("--- ").Append(command).AppendLine(" ---");
                    combined.Append(text);
                }
                else
                {
                    combined.Append(text);
                }
                var combinedText = combined.ToString();
                if (combinedText.Length > 8000) combinedText = combinedText[^8000..];
                if (result.ExitCode != 0)
                    return new VerifyResult(false, displayCommand, combinedText);
            }
            var finalText = combined.ToString();
            if (finalText.Length > 8000) finalText = finalText[^8000..];
            return new VerifyResult(true, displayCommand, finalText);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new VerifyResult(false, displayCommand, "Verification timed out after 10 minutes.");
        }
        catch (FileNotFoundException ex) when (VendoredPowerShell.IsRequired)
        {
            return new VerifyResult(false, displayCommand, ex.Message);
        }
    }

    private static (string Shell, string[] Args) ResolveShell(string command)
    {
        if (!OperatingSystem.IsWindows())
            return ("/bin/bash", ["-c", command]);
        if (VendoredPowerShell.IsRequired)
            return VendoredPowerShell.ResolveCommand(command);

        var pwsh = FindOnPath("pwsh.exe") ?? FindOnPath("powershell.exe");
        if (pwsh is not null) return (pwsh, ["-NoProfile", "-NonInteractive", "-Command", command]);

        var bash = FindOnPath("bash.exe");
        if (bash is not null)
            return ("bash", ["-c", command]);

        return ("cmd.exe", ["/d", "/s", "/c", command]);
    }

    private static string? FindOnPath(string fileName) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(dir => Path.Combine(dir.Trim(), fileName))
        .FirstOrDefault(File.Exists);
}
