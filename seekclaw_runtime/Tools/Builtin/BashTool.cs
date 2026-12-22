using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Prompts;

namespace SeekClaw.Runtime.Tools.Builtin;

/// <summary>
/// Runs a shell command inside the workspace using an industrial-grade execution engine
/// with head-tail streaming buffers, automatic stdin closure, and Windows JobObject process tree isolation.
/// </summary>
public sealed class BashTool(IPromptProvider prompts) : BuiltinTool(prompts)
{
    internal const string LegacyName = "bash";
    internal const string PowerShellName = "powershell";
    public override string Name { get; } = LegacyName;

    private BashTool(IPromptProvider prompts, string name) : this(prompts) => Name = name;

    internal static BashTool? CreatePowerShellTool(IPromptProvider prompts) =>
        VendoredPowerShell.IsRequired ? new BashTool(prompts, PowerShellName) : null;

    protected override string DescriptionKey => VendoredPowerShell.IsRequired ? "tool/powershell" : base.DescriptionKey;
    public override string StatusLabel => "Running command";
    public override bool Mutating => true; // A shell command may change anything

    public override JsonObject ParameterSchema => ToolSchema.Object(
        ("command", ToolSchema.String(VendoredPowerShell.IsRequired
            ? "PowerShell 7 command to execute" : "Shell command to execute"), true),
        ("cwd", ToolSchema.String("Working directory (defaults to the workspace root)"), false),
        ("timeout_seconds", ToolSchema.Integer("Timeout in seconds (default from config)"), false));

    public override async Task<ToolResult> ExecuteAsync(JsonObject arguments, ToolContext context, CancellationToken ct)
    {
        var command = GetString(arguments, "command");
        if (string.IsNullOrWhiteSpace(command))
            return ToolResult.Fail("command is required.");

        if (context.Workspace.SshTarget is { } sshTarget)
        {
            var sshTimeout = GetInt(arguments, "timeout_seconds") ?? context.Agent.BashTimeoutSeconds;
            return await SeekClaw.Runtime.Ssh.SshRemoteToolExecutor.ExecShellAsync(
                sshTarget, command, GetString(arguments, "cwd"), sshTimeout, context, ct).ConfigureAwait(false);
        }

        var cwd = context.ResolveWorkspaceDirectory(GetString(arguments, "cwd") ?? ".");
        if (!Directory.Exists(cwd))
            return ToolResult.Fail($"Working directory not found: {cwd}");

        var timeout = TimeSpan.FromSeconds(Math.Clamp(
            GetInt(arguments, "timeout_seconds") ?? context.Agent.BashTimeoutSeconds, 1, 3600));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        var buffer = new HeadTailBuffer(maxBytes: 128 * 1024);
        using var jobScope = new ProcessJobScope();

        Process? process = null;
        try
        {
            var (shell, shellArgs) = ResolveShell(command);
            var psi = new ProcessStartInfo
            {
                FileName = shell,
                WorkingDirectory = cwd,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            if (VendoredPowerShell.IsRequired)
                foreach (var (name, value) in VendoredPowerShell.ChildEnvironment)
                    psi.Environment[name] = value;

            foreach (var arg in shellArgs)
            {
                psi.ArgumentList.Add(arg);
            }

            process = new Process { StartInfo = psi };
            if (!process.Start())
            {
                return ToolResult.Fail($"Failed to launch shell: {shell}");
            }

            // 1. Assign process to Windows JobObject to guarantee killing entire process tree on exit/timeout
            jobScope.AssignProcess(
                process,
                processGroupLeader: !OperatingSystem.IsWindows()
                    && Path.GetFileName(shell).Equals("setsid", StringComparison.OrdinalIgnoreCase));

            // 2. Immediately close standard input to prevent blocking on interactive stdin prompts (matching Codex)
            try
            {
                process.StandardInput.Close();
            }
            catch
            {
                // Ignore if stdin already closed
            }

            // 3. Continuously drain stdout and stderr into HeadTailBuffer to prevent pipe deadlocks
            var readStdoutTask = Task.Run(async () =>
            {
                var byteBuffer = new byte[8192];
                var stream = process.StandardOutput.BaseStream;
                try
                {
                    int read;
                    while ((read = await stream.ReadAsync(byteBuffer, cts.Token).ConfigureAwait(false)) > 0)
                    {
                        buffer.PushChunk(byteBuffer, 0, read);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception) { }
            }, CancellationToken.None);

            var readStderrTask = Task.Run(async () =>
            {
                var byteBuffer = new byte[8192];
                var stream = process.StandardError.BaseStream;
                try
                {
                    int read;
                    while ((read = await stream.ReadAsync(byteBuffer, cts.Token).ConfigureAwait(false)) > 0)
                    {
                        buffer.PushChunk(byteBuffer, 0, read);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception) { }
            }, CancellationToken.None);

            // Wait for the process to exit or cancellation/timeout
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                await Task.WhenAll(readStdoutTask, readStderrTask)
                    .WaitAsync(TimeSpan.FromSeconds(2), cts.Token).ConfigureAwait(false);
            }
            catch (TimeoutException) { }

            var outputText = buffer.GetFormattedText(Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(outputText))
            {
                outputText = "(no output)";
            }

            var changesWorkspace = CanChangeWorkspaceFiles(command);
            var summary = $"{Shorten(command)} → exit {process.ExitCode}";
            return process.ExitCode == 0
                ? ToolResult.Ok(outputText, summary, mutated: changesWorkspace)
                : new ToolResult
                {
                    Success = false,
                    Output = $"Exit code {process.ExitCode}\n{outputText}",
                    Summary = summary,
                    Mutated = changesWorkspace
                };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            jobScope.Terminate(process);
            return ToolResult.Fail($"Command timed out after {timeout.TotalSeconds:0}s: {Shorten(command)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            jobScope.Terminate(process);
            return ToolResult.Fail($"Command execution error: {ex.Message}");
        }
        finally
        {
            if (process != null)
            {
                if (ct.IsCancellationRequested)
                {
                    jobScope.Terminate(process);
                }
                process.Dispose();
            }
        }
    }

    /// <summary>
    /// Resolves the shell executable and arguments for the current OS.
    /// Windows x64 uses the vendored PowerShell. Other Windows architectures keep the
    /// legacy PATH-based shell selection.
    /// </summary>
    internal static (string Shell, string[] Args) ResolveShell(string command)
    {
        if (!OperatingSystem.IsWindows())
        {
            var bashPath = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
            var setsidPath = new[] { "/usr/bin/setsid", "/bin/setsid" }
                .FirstOrDefault(File.Exists);
            if (setsidPath is not null)
                return (setsidPath, [bashPath, "-c", command]);
            return (bashPath, ["-c", command]);
        }

        if (VendoredPowerShell.IsRequired)
            return VendoredPowerShell.ResolveCommand(command);

        var pwsh = FindOnPath("pwsh.exe") ?? FindOnPath("powershell.exe");
        if (pwsh is not null)
        {
            var utf8Script = VendoredPowerShell.WithUtf8Output(command);
            return (pwsh, ["-NoProfile", "-NonInteractive", "-NoLogo", "-Command", utf8Script]);
        }

        return ("cmd.exe", ["/d", "/s", "/c", command]);
    }

    private static string? FindOnPath(string fileName) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(dir => Path.Combine(dir.Trim(), fileName))
        .FirstOrDefault(File.Exists);

    private static string Shorten(string command) =>
        command.Length > 60 ? command[..60] + "…" : command;

    private enum CommandEffect
    {
        ReadOnly,
        WorkspaceNeutral,
        WorkspaceMutation
    }

    /// <summary>
    /// Checks whether the command line consists solely of known read-only queries or inspection commands.
    /// When true, the execution result will be marked as non-mutating (Mutated = false),
    /// avoiding accidental auto-verification triggers when reading files or inspecting git.
    /// </summary>
    public static bool IsReadOnlyCommand(string command) =>
        ClassifyCommand(command) == CommandEffect.ReadOnly;

    /// <summary>
    /// Checks whether the command may change workspace files and therefore needs automatic build verification.
    /// Git commands that only update the index, object database or refs (add, commit, push, fetch, tag,
    /// branch, remote) keep the working tree unchanged even though they are not read-only.
    /// </summary>
    public static bool CanChangeWorkspaceFiles(string command) =>
        ClassifyCommand(command) == CommandEffect.WorkspaceMutation;

    private static CommandEffect ClassifyCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return CommandEffect.WorkspaceMutation;

        var trimmed = Regex.Replace(command.Trim(), @"(?<=\s|^)[12]>&[12](?=\s|$|[|;&])", "");
        if (OperatingSystem.IsWindows())
        {
            trimmed = Regex.Replace(trimmed, @"(?<=\s|^)2>[ \t]*nul(?=\s|$|\|)", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            trimmed = Regex.Replace(trimmed, @"(?<=\s|^)2>[ \t]*\$null(?=\s|$|\||;)", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        if (IsReadOnlyPowerShellScript(trimmed)) return CommandEffect.ReadOnly;

        // File redirection, backgrounding/command substitution, file-setting cmdlets, or script blocks mean not guaranteed read-only
        if (trimmed.Contains('>') ||
            trimmed.Contains('{') ||
            trimmed.Contains('}') ||
            trimmed.Contains('`') ||
            trimmed.Contains('\n') ||
            trimmed.Contains('\r') ||
            trimmed.Contains("<(", StringComparison.Ordinal) ||
            trimmed.Contains("$(", StringComparison.Ordinal) ||
            trimmed.Contains("::", StringComparison.Ordinal) ||
            Regex.IsMatch(trimmed, @"(?<![&])&(?![&])") ||
            trimmed.Contains("Out-File", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Set-Content", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Add-Content", StringComparison.OrdinalIgnoreCase))
        {
            return CommandEffect.WorkspaceMutation;
        }

        // Split on common chain / pipeline tokens
        var parts = trimmed.Split(new[] { "&&", "||", ";", "|" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return CommandEffect.WorkspaceMutation;

        var effect = CommandEffect.ReadOnly;
        foreach (var part in parts)
        {
            var partEffect = ClassifySegment(part);
            if (partEffect == CommandEffect.WorkspaceMutation) return CommandEffect.WorkspaceMutation;
            if (partEffect == CommandEffect.WorkspaceNeutral) effect = CommandEffect.WorkspaceNeutral;
        }

        return effect;
    }

    private static readonly HashSet<string> PowerShellReadOnlyCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "get-childitem", "gci", "ls", "dir", "get-content", "gc", "cat", "type", "get-location", "gl", "pwd",
        "select-object", "select", "format-table", "ft", "format-list", "fl", "measure-object", "measure",
        "write-output", "write", "write-host", "foreach-object", "%", "where-object", "?", "sort-object", "sort",
        "group-object", "group", "convertto-json", "convertfrom-json", "get-item", "gi", "get-itemproperty",
        "test-path", "get-process", "gps", "get-date", "get-command", "gcm", "get-member", "gm",
        "get-filehash", "join-path", "split-path", "resolve-path", "select-string", "slst", "get-help",
        "echo", "head", "tail", "wc", "more", "findstr", "rg", "grep", "stat", "basename", "dirname",
        "realpath", "readlink", "which", "where", "whoami", "hostname", "date", "env", "printenv"
    };

    private static readonly HashSet<string> PowerShellReadOnlyMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "Replace", "Trim", "TrimStart", "TrimEnd", "Substring", "ToLower", "ToUpper", "ToLowerInvariant",
        "ToUpperInvariant", "Split", "Join", "Contains", "StartsWith", "EndsWith", "IndexOf", "LastIndexOf",
        "PadLeft", "PadRight", "ToString", "Format", "Concat", "Normalize"
    };

    /// <summary>
    /// Recognizes read-only PowerShell inspection scripts, including pipelines with script blocks and
    /// parenthesized expressions. Unknown commands, assignments, redirections, static calls and
    /// non-pure method calls fall back to the conservative generic classifier.
    /// </summary>
    private static bool IsReadOnlyPowerShellScript(string command)
    {
        var trimmed = command.Trim();
        if (trimmed.Length == 0) return false;
        var firstToken = Regex.Match(trimmed, @"^[A-Za-z0-9_./\\-]+").Value.Trim('"', '\'');
        if (Path.GetFileNameWithoutExtension(firstToken).ToLowerInvariant() is "powershell" or "pwsh" or "cmd" or "bash" or "sh")
            return false;
        if (!trimmed.Contains('{') && !trimmed.Contains('}') && !trimmed.Contains('(') && !trimmed.Contains('$')
            && !trimmed.Contains('\n') && !trimmed.Contains('\r')) return false;

        var bare = StripPowerShellStrings(trimmed, out var balanced);
        if (!balanced) return false;
        if (bare.Contains('>') || bare.Contains('<') || bare.Contains('`') || bare.Contains('=') || bare.Contains('&')
            || bare.Contains("$(") || bare.Contains("::")) return false;

        foreach (Match match in Regex.Matches(bare, @"(?<![A-Za-z0-9_-])([A-Za-z]+-[A-Za-z][A-Za-z0-9_]*)\b"))
            if (!PowerShellReadOnlyCommands.Contains(match.Groups[1].Value)) return false;
        foreach (Match match in Regex.Matches(bare, @"\.([A-Za-z_][A-Za-z0-9_]*)\s*\("))
            if (!PowerShellReadOnlyMethods.Contains(match.Groups[1].Value)) return false;

        return ValidatePowerShellSegments(trimmed);
    }

    private static string StripPowerShellStrings(string text, out bool balanced)
    {
        var builder = new StringBuilder(text.Length);
        balanced = true;
        var quote = '\0';
        for (var index = 0; index < text.Length; index++)
        {
            var ch = text[index];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    if (index + 1 < text.Length && text[index + 1] == quote) { index++; continue; }
                    quote = '\0';
                }
                builder.Append(' ');
                continue;
            }
            if (ch is '\'' or '"')
            {
                quote = ch;
                builder.Append(' ');
                continue;
            }
            builder.Append(ch);
        }
        if (quote != '\0')
        {
            balanced = false;
            return "";
        }
        return builder.ToString();
    }

    private static char PreviousNonWhitespace(string text, int index)
    {
        for (var cursor = index - 1; cursor >= 0; cursor--)
            if (!char.IsWhiteSpace(text[cursor])) return text[cursor];
        return '\0';
    }

    private static char NextNonWhitespace(string text, int index)
    {
        for (var cursor = index + 1; cursor < text.Length; cursor++)
            if (!char.IsWhiteSpace(text[cursor])) return text[cursor];
        return '\0';
    }

    private static List<string>? SplitPowerShellTopLevel(string text, bool pipe)
    {
        var parts = new List<string>();
        var start = 0;
        var quote = '\0';
        var parens = 0;
        var braces = 0;
        for (var index = 0; index < text.Length; index++)
        {
            var ch = text[index];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    if (index + 1 < text.Length && text[index + 1] == quote) { index++; continue; }
                    quote = '\0';
                }
                continue;
            }
            if (ch is '\'' or '"') { quote = ch; continue; }
            if (ch == '(') { parens++; continue; }
            if (ch == ')') { if (--parens < 0) return null; continue; }
            if (ch == '{') { braces++; continue; }
            if (ch == '}') { if (--braces < 0) return null; continue; }
            if (parens != 0 || braces != 0) continue;
            if (!pipe && (ch is '\n' or '\r')
                && (PreviousNonWhitespace(text, index) == '|' || NextNonWhitespace(text, index) == '|')) continue;
            if (pipe ? ch == '|' : ch is ';' or '\n' or '\r')
            {
                parts.Add(text[start..index]);
                start = index + 1;
            }
        }
        if (quote != '\0' || parens != 0 || braces != 0) return null;
        parts.Add(text[start..]);
        return parts;
    }

    private static int FindMatchingPowerShell(string text, int openIndex, char open, char close)
    {
        var depth = 0;
        var quote = '\0';
        for (var index = openIndex; index < text.Length; index++)
        {
            var ch = text[index];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    if (index + 1 < text.Length && text[index + 1] == quote) { index++; continue; }
                    quote = '\0';
                }
                continue;
            }
            if (ch is '\'' or '"') { quote = ch; continue; }
            if (ch == open) depth++;
            else if (ch == close && --depth == 0) return index;
        }
        return -1;
    }

    private static int FindQuoteEndPowerShell(string text, int start)
    {
        var quote = text[start];
        for (var index = start + 1; index < text.Length; index++)
        {
            if (text[index] != quote) continue;
            if (index + 1 < text.Length && text[index + 1] == quote) { index++; continue; }
            return index;
        }
        return -1;
    }

    private static bool ValidatePowerShellSegments(string text)
    {
        var statements = SplitPowerShellTopLevel(text, pipe: false);
        if (statements is null) return false;
        foreach (var statement in statements)
        {
            if (string.IsNullOrWhiteSpace(statement)) continue;
            var parts = SplitPowerShellTopLevel(statement, pipe: true);
            if (parts is null) return false;
            foreach (var part in parts)
                if (!ValidatePowerShellPart(part.Trim())) return false;
        }
        return true;
    }

    private static bool ValidatePowerShellPart(string part)
    {
        if (part.Length == 0) return false;
        var reduced = new StringBuilder(part.Length);
        for (var index = 0; index < part.Length; index++)
        {
            var ch = part[index];
            if (ch is '\'' or '"')
            {
                var end = FindQuoteEndPowerShell(part, index);
                if (end < 0) return false;
                reduced.Append(part, index, end - index + 1);
                index = end;
                continue;
            }
            if (ch == '{')
            {
                var end = FindMatchingPowerShell(part, index, '{', '}');
                if (end < 0 || !ValidatePowerShellSegments(part[(index + 1)..end])) return false;
                reduced.Append(" 0 ");
                index = end;
                continue;
            }
            if (ch == '(')
            {
                var end = FindMatchingPowerShell(part, index, '(', ')');
                if (end < 0 || !ValidatePowerShellSegments(part[(index + 1)..end])) return false;
                var prefix = reduced.ToString();
                var method = Regex.Match(prefix, @"\.([A-Za-z_][A-Za-z0-9_]*)\s*$");
                if (method.Success)
                {
                    if (!PowerShellReadOnlyMethods.Contains(method.Groups[1].Value)) return false;
                    reduced.Length -= method.Length;
                }
                else
                {
                    reduced.Append(" 0 ");
                }
                index = end;
                continue;
            }
            reduced.Append(ch);
        }

        var value = reduced.ToString().Trim();
        if (value.Length == 0) return true;
        if (value[0] is '\'' or '"' or '$' or '@' or '.' or ',' or '+' or '-' or '!' || char.IsDigit(value[0]))
            return ValidatePowerShellExpression(value);

        var commandMatch = Regex.Match(value, @"^([A-Za-z_][A-Za-z0-9_-]*|[%?])");
        if (!commandMatch.Success) return false;
        var command = commandMatch.Groups[1].Value.ToLowerInvariant();
        if (command == "git") return ClassifySegment(value) == CommandEffect.ReadOnly;
        return PowerShellReadOnlyCommands.Contains(command);
    }

    private static bool ValidatePowerShellExpression(string expression)
    {
        var bare = StripPowerShellStrings(expression, out var balanced);
        if (!balanced) return false;
        if (bare.Contains('{') || bare.Contains('}') || bare.Contains('(') || bare.Contains(')')
            || bare.Contains(';') || bare.Contains('|') || bare.Contains('&') || bare.Contains('>')
            || bare.Contains('<') || bare.Contains('=') || bare.Contains('[') || bare.Contains(']'))
            return false;
        bare = Regex.Replace(bare,
            @"-(?:f|eq|ne|gt|lt|ge|le|like|notlike|match|notmatch|contains|notcontains|in|notin|and|or|not|replace|split|join|is|as|band|bor|bxor|bnot|shl|shr)\b",
            " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        bare = Regex.Replace(bare, @"\$(?:[A-Za-z_][A-Za-z0-9_]*|_|\?|\d+)", " ");
        bare = Regex.Replace(bare, @"\.[A-Za-z_][A-Za-z0-9_]*", " ");
        bare = Regex.Replace(bare, @"\d+(?:\.\d+)?", " ");
        bare = Regex.Replace(bare, @"[\s,+\-*/%!]", " ");
        return string.IsNullOrWhiteSpace(bare);
    }

    private static CommandEffect ClassifySegment(string segment)
    {
        var tokens = segment.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return CommandEffect.WorkspaceMutation;

        var rawCmd = tokens[0].Trim('"', '\'');
        if (string.IsNullOrEmpty(rawCmd)) return CommandEffect.WorkspaceMutation;
        var cmd = Path.GetFileNameWithoutExtension(rawCmd).ToLowerInvariant();

        // Unwrap shell wrappers: powershell -Command ..., pwsh -c ..., cmd /c ...
        var index = 0;
        var inPowerShell = false;
        if ((cmd is "powershell" or "pwsh" or "cmd") && tokens.Length > 1)
        {
            inPowerShell = cmd is "powershell" or "pwsh";
            for (var i = 1; i < tokens.Length; i++)
            {
                var arg = tokens[i].ToLowerInvariant();
                if (arg is "-c" or "-command" or "/c")
                {
                    index = i + 1;
                    break;
                }
            }
            if (index >= tokens.Length) return CommandEffect.WorkspaceMutation;
            rawCmd = tokens[index].Trim('"', '\'');
            if (string.IsNullOrEmpty(rawCmd)) return CommandEffect.WorkspaceMutation;
            cmd = Path.GetFileNameWithoutExtension(rawCmd).ToLowerInvariant();
        }

        // Git inspection and metadata-only operations
        if (cmd == "git")
        {
            var subIndex = index + 1;
            while (subIndex < tokens.Length && tokens[subIndex].StartsWith('-'))
            {
                var option = tokens[subIndex].Trim('"', '\'');
                if (option is "-C" or "-c")
                {
                    subIndex += 2;
                    continue;
                }
                return CommandEffect.WorkspaceMutation;
            }
            if (subIndex >= tokens.Length)
                return subIndex == index + 1 ? CommandEffect.ReadOnly : CommandEffect.WorkspaceMutation;

            var subCmd = tokens[subIndex].Trim('"', '\'').ToLowerInvariant();
            var subTokens = tokens.Skip(subIndex + 1);

            if (subCmd == "branch")
                return subTokens.All(t => t.Trim('"', '\'') is "-a" or "-r" or "-v" or "-vv" or "--list" or "--show-current" or "--all" or "--remotes")
                    ? CommandEffect.ReadOnly
                    : CommandEffect.WorkspaceNeutral;
            if (subCmd == "tag")
                return subTokens.All(t => t.Trim('"', '\'') is "-l" or "--list" or "-n")
                    ? CommandEffect.ReadOnly
                    : CommandEffect.WorkspaceNeutral;
            if (subCmd == "remote")
                return subTokens.All(t => t.Trim('"', '\'') is "-v" or "--verbose" or "show" or "get-url")
                    ? CommandEffect.ReadOnly
                    : CommandEffect.WorkspaceNeutral;

            if (subCmd is "status" or "log" or "show" or "diff"
                or "rev-parse" or "ls-files" or "describe"
                or "blame" or "whatchanged" or "shortlog")
                return CommandEffect.ReadOnly;

            if (subCmd is "add" or "commit" or "push" or "fetch")
                return CommandEffect.WorkspaceNeutral;

            return CommandEffect.WorkspaceMutation;
        }

        // Directory listing & navigation
        if (cmd is "ls" or "dir" or "get-childitem" or "gci" or "pwd" or "cd")
            return CommandEffect.ReadOnly;

        // File reading & text measurement
        if (cmd is "cat" or "type" or "get-content" or "gc" or "head" or "tail" or "more" or "less"
            or "wc" or "uniq" or "cut" or "tr" or "stat" or "file" or "basename" or "dirname" or "realpath" or "readlink")
            return CommandEffect.ReadOnly;

        // Searching
        if (cmd is "rg" or "grep" or "findstr" or "fd" or "select-string")
            return CommandEffect.ReadOnly;

        if (cmd == "find"
            && !segment.Contains("-delete", StringComparison.OrdinalIgnoreCase)
            && !segment.Contains("-exec", StringComparison.OrdinalIgnoreCase)
            && !segment.Contains("-ok", StringComparison.OrdinalIgnoreCase)
            && !segment.Contains("-fprint", StringComparison.OrdinalIgnoreCase)
            && !segment.Contains("-fls", StringComparison.OrdinalIgnoreCase))
            return CommandEffect.ReadOnly;

        // System / process / utility info
        if (cmd is "echo" or "write-output" or "write-host" or "which" or "where" or "whoami" or "hostname" or "uname"
            or "env" or "printenv" or "date" or "time" or "tasklist" or "ps" or "pgrep" or "uptime" or "free" or "df" or "id")
            return CommandEffect.ReadOnly;

        // Safe read-only PowerShell inspection cmdlets (blockers above already exclude redirection, ::, and $())
        if (cmd is "get-process" or "get-location" or "gl" or "select-object" or "select" or "format-list" or "fl"
            or "format-table" or "ft" or "where-object" or "where" or "measure-object" or "measure"
            or "test-path" or "get-item" or "get-itemproperty" or "get-date" or "get-command" or "gcm"
            or "get-member" or "gm" or "get-filehash" or "join-path" or "split-path" or "resolve-path"
            or "sort-object" or "sort" or "group-object" or "group" or "convertto-json" or "convertfrom-json"
            or "foreach-object")
            return CommandEffect.ReadOnly;

        if (inPowerShell && cmd is "get-help")
            return CommandEffect.ReadOnly;

        // Version/help flags (must be the sole flag on the command, not a verbosity flag like `rm -v`)
        if (tokens.Length == index + 2
            && tokens[index + 1].Trim('"', '\'') is "--version" or "-v" or "--help" or "-h" or "--info" or "--list-sdks" or "--list-runtimes")
            return CommandEffect.ReadOnly;

        return CommandEffect.WorkspaceMutation;
    }
}
