using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Presentation;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Coordination;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Goals;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.SubAgents;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Tools;

public sealed class ToolContext
{
    public required WorkspaceInfo Workspace { get; init; }
    public required IEventBus Events { get; init; }
    public required AgentConfig Agent { get; init; }
    /// <summary>Adaptive per-call output budget (characters), derived from the model context window.</summary>
    public int MaxOutputChars { get; init; } = 30_000;
    public string CallId { get; init; } = "";
    public string? ToolBatchId { get; init; }
    public string SessionId { get; init; } = "";
    internal Func<string, bool>? CanReadSession { get; init; }
    internal GoalExecution? GoalExecution { get; init; }
    internal UltraTurn? Ultra { get; init; }
    public string? TurnRequestId { get; init; }
    public Func<string, IReadOnlyList<string>, CancellationToken, Task<string>>? AskUser { get; init; }
    /// <summary>Conversation storage scope, which may differ from its worktree execution directory.</summary>
    public WorkspaceInfo? SessionWorkspace { get; init; }
    /// <summary>Effective network permission, including the conversation's ceiling.</summary>
    public bool NetworkEnabled { get; init; } = true;
    /// <summary>Centralized write-lock coordinator shared by all concurrent turns.</summary>
    public IFileLockCoordinator? Coordinator { get; init; }
    /// <summary>Task identity used when acquiring file write locks.</summary>
    public string Owner { get; init; } = "";
    /// <summary>Sub-agent recursion depth (0 for top-level orchestrator agent).</summary>
    public int SubAgentDepth { get; init; } = 0;
    /// <summary>The concrete provider and model that produced this tool call, after request routing.</summary>
    public ModelInfo? InvokedModel { get; init; }
    /// <summary>The parent turn's internal selection captured before routing or provider request mapping.</summary>
    public ReasoningLevel ReasoningSelection { get; init; } = ReasoningLevel.Auto;
    internal SubAgentTurnBudget? SubAgentBudget { get; init; }
    /// <summary>Approval gate inherited by nested tool executions and sub-agents.</summary>
    public IToolApprovalGate? ApprovalGate { get; init; }
    internal string? ApprovedWritePath { get; init; }
    internal AgentMode? ApprovalMode { get; init; }
    internal AgentMode Mode => ApprovalMode ?? AgentModeExtensions.Parse(Workspace.Config?.Mode ?? Agent.Mode);

    public string ResolvePath(string path) => Mode == AgentMode.Full
        ? WorkspacePathGuard.ResolveUnrestricted(Workspace.WorkingDirectory, path)
        : ResolveWorkspacePath(path);

    private string ResolveWorkspacePath(string path)
    {
        if (!Path.IsPathRooted(path) || Workspace.SshTarget is not null)
            return WorkspacePathGuard.Resolve(Workspace.WorkingDirectory, path);
        try
        {
            foreach (var folder in Workspace.WorkspaceFolders)
            {
                if (string.IsNullOrWhiteSpace(folder) || SeekClaw.Runtime.Ssh.SshPath.IsSshPath(folder)) continue;
                try
                {
                    var root = Path.GetFullPath(folder);
                    if (!Directory.Exists(root)) continue;
                    return WorkspacePathGuard.Resolve(root, Path.GetRelativePath(root, Path.GetFullPath(path)));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or IOException) { }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        return WorkspacePathGuard.Resolve(Workspace.WorkingDirectory, path);
    }

    internal string ResolveWorkspaceDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Workspace.WorkingDirectory;
        return Mode == AgentMode.Full
            ? WorkspacePathGuard.ResolveUnrestricted(Workspace.WorkingDirectory, path)
            : ResolveWorkspacePath(path);
    }

    internal string ResolveWritePath(string path, string? expectedPath = null)
    {
        if (Mode.IsReadOnly()) throw new UnauthorizedAccessException("File writes are disabled in read-only mode.");
        var target = Mode == AgentMode.Manual || ApprovedWritePath is not null
            ? WorkspacePathGuard.ResolveUnrestricted(Workspace.WorkingDirectory, path)
            : ResolvePath(path);
        if ((Mode == AgentMode.Manual || ApprovedWritePath is not null) && !string.Equals(ApprovedWritePath, target, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("This file write does not have approval for its current target.");
        if (expectedPath is not null && !string.Equals(expectedPath, target, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The file write target changed while waiting for its lock.");
        return target;
    }

    public string Truncate(string text, string label = "output")
    {
        if (text.Length <= MaxOutputChars) return text;
        return text[..MaxOutputChars] + $"\n… [{label} truncated: {text.Length - MaxOutputChars} characters omitted]";
    }
}

/// <summary>
/// Resolves tool paths inside a workspace and rejects both lexical traversal and
/// symlink/reparse-point escapes. The returned path is the physical target so file
/// mutations replace the actual file rather than a link that happens to live inside
/// the workspace.
/// </summary>
internal static class WorkspacePathGuard
{
    public static string Resolve(string workspaceRoot, string path)
    {
        var root = Path.GetFullPath(workspaceRoot);
        var target = NormalizePath(root, path);
        EnsureWithin(root, target);
        var physicalRoot = ResolveUnrestricted(root, ".");
        return ResolvePhysicalTarget(root, physicalRoot, target, physicalRoot);
    }

    internal static string ResolveUnrestricted(string workspaceRoot, string path)
    {
        var target = NormalizePath(Path.GetFullPath(workspaceRoot), path);
        var volume = Path.GetPathRoot(target)!;
        return ResolvePhysicalTarget(volume, volume, target);
    }

    private static string NormalizePath(string workspaceRoot, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("path is required.", nameof(path));
        if (OperatingSystem.IsWindows()
            && path.Length >= 2
            && char.IsAsciiLetter(path[0])
            && path[1] == ':'
            && !Path.IsPathFullyQualified(path))
        {
            throw new UnauthorizedAccessException(
                $"Path '{path}' uses a drive-relative reference outside the workspace root '{workspaceRoot}'.");
        }
        var target = Path.GetFullPath(path, workspaceRoot);
        if (OperatingSystem.IsWindows()
            && (target.StartsWith(@"\\?\", StringComparison.Ordinal) || target.StartsWith(@"\\.\", StringComparison.Ordinal)))
            throw new UnauthorizedAccessException("Windows device paths are not supported by file tools.");
        return target;
    }

    private static string ResolvePhysicalTarget(string lexicalRoot, string physicalRoot, string target, string? boundary = null)
    {
        var relative = Path.GetRelativePath(lexicalRoot, target);
        if (relative == ".") return physicalRoot;

        var current = physicalRoot;
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (boundary is not null) EnsureWithin(boundary, current);
            FileSystemInfo? info = Directory.Exists(current)
                ? new DirectoryInfo(current)
                : File.Exists(current) ? new FileInfo(current) : null;
            if (info is null)
            {
                try
                {
                    var attrs = File.GetAttributes(current);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        info = (attrs & FileAttributes.Directory) != 0
                            ? new DirectoryInfo(current)
                            : new FileInfo(current);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            if (info is null) continue;

            var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
            if (resolved is not null)
            {
                current = Path.GetFullPath(resolved.FullName);
                if (boundary is not null) EnsureWithin(boundary, current);
            }
        }

        return Path.GetFullPath(current);
    }

    private static void EnsureWithin(string root, string target)
    {
        var relative = Path.GetRelativePath(root, target);
        if (relative == ".")
            return;
        if (Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                $"Path '{target}' is outside the workspace root '{root}'.");
        }
    }
}

public sealed record ToolResult
{
    public required bool Success { get; init; }
    /// <summary>Full text returned to the model.</summary>
    public required string Output { get; init; }
    /// <summary>One-line summary for the terminal renderer.</summary>
    public string? Summary { get; init; }
    public string? Diff { get; init; }
    public string? FilePath { get; init; }
    /// <summary>Optional multi-modal image attachments produced by the tool (e.g. capture_screen).</summary>
    public IReadOnlyList<ChatImageAttachment>? Images { get; init; }
    public JsonArray? Content { get; init; }
    public JsonNode? StructuredContent { get; init; }
    public JsonObject? Metadata { get; init; }
    public IReadOnlyList<ConversationWidget>? Widgets { get; init; }

    /// <summary>Explicit override for whether this execution mutated workspace files. When null, falls back to ITool.Mutating.</summary>
    public bool? Mutated { get; init; }

    public static ToolResult Ok(string output, string? summary = null, bool? mutated = null) =>
        new() { Success = true, Output = output, Summary = summary, Mutated = mutated };

    public static ToolResult Ok(string output, IReadOnlyList<ChatImageAttachment>? images, string? summary = null, bool? mutated = null) =>
        new() { Success = true, Output = output, Summary = summary, Images = images, Mutated = mutated };

    public static ToolResult Fail(string error, bool? mutated = null) =>
        new() { Success = false, Output = error, Summary = error.Split('\n')[0], Mutated = mutated };
}

public interface ITool
{
    string Name { get; }
    /// <summary>Loaded from prompts/tool/&lt;name&gt;.txt — never hard-coded.</summary>
    string Description { get; }
    JsonObject ParameterSchema { get; }
    /// <summary>True when the tool changes files (triggers the auto build/verify cycle).</summary>
    bool Mutating { get; }
    /// <summary>True when the tool needs a concrete local project directory.</summary>
    bool RequiresWorkspace => true;
    /// <summary>True when the tool needs outbound network access (web search / web fetch).</summary>
    bool RequiresNetwork => false;
    /// <summary>True when the tool requires a vision-capable multi-modal model (e.g. capture_screen).</summary>
    bool RequiresVision => false;
    /// <summary>Status label for the renderer while the tool runs (Reading files, Searching…).</summary>
    string StatusLabel { get; }

    Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct);
}

public interface IToolRegistry
{
    IDisposable Register(ITool tool);
    IDisposable? TryRegister(ITool tool);
    ITool? Resolve(string name);
    IReadOnlyList<ITool> All { get; }
    /// <summary>Filters registered tools in-place so only those satisfying the predicate remain.</summary>
    void RetainOnly(Func<ITool, bool> predicate);
}

public sealed class ToolRegistry : IToolRegistry
{
    private readonly Lock _gate = new();
    private readonly List<ITool> _tools = [];
    private readonly List<Func<ITool, bool>> _filters = [];

    public IReadOnlyList<ITool> All
    {
        get { lock (_gate) return [.. _tools]; }
    }

    public void RetainOnly(Func<ITool, bool> predicate)
    {
        lock (_gate)
        {
            _filters.Add(predicate);
            _tools.RemoveAll(t => !predicate(t));
        }
    }

    public IDisposable Register(ITool tool) => TryRegister(tool)
        ?? throw new InvalidOperationException($"Tool '{tool.Name}' is already registered or not permitted.");

    public IDisposable? TryRegister(ITool tool)
    {
        lock (_gate)
        {
            if (_filters.Any(filter => !filter(tool))
                || _tools.Any(t => t.Name.Equals(tool.Name, StringComparison.OrdinalIgnoreCase))) return null;
            _tools.Add(tool);
            return new Registration(this, tool);
        }
    }

    public ITool? Resolve(string name)
    {
        lock (_gate)
            return _tools.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private void Remove(ITool tool)
    {
        lock (_gate) _tools.Remove(tool);
    }

    private sealed class Registration(ToolRegistry owner, ITool tool) : IDisposable
    {
        public void Dispose() => owner.Remove(tool);
    }
}

/// <summary>Fluent JSON Schema builder for tool parameters.</summary>
public static class ToolSchema
{
    public static JsonObject Object(params (string Name, JsonObject Property, bool Required)[] properties)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, property, isRequired) in properties)
        {
            props[name] = property;
            if (isRequired) required.Add((JsonNode)name);
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = required,
        };
    }

    public static JsonObject String(string description) =>
        new() { ["type"] = "string", ["description"] = description };

    public static JsonObject Integer(string description) =>
        new() { ["type"] = "integer", ["description"] = description };

    public static JsonObject Boolean(string description) =>
        new() { ["type"] = "boolean", ["description"] = description };

    public static JsonObject Array(string description, JsonObject? items = null)
    {
        var schema = new JsonObject { ["type"] = "array", ["description"] = description };
        if (items is not null) schema["items"] = items;
        return schema;
    }
}

