using System.CommandLine;
using System.Text.Json.Nodes;
using Json.Schema;
using SeekClaw.Cli.Ui;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Tools;

namespace SeekClaw.Cli.Commands;

internal sealed record ExecOptions(string Prompt, bool Json = false, string? OutputFile = null,
    string? SchemaFile = null, string? Resume = null, bool Continue = false, bool Worktree = false,
    string BaseRef = "HEAD", string? Model = null, string? Mode = null, int TimeoutSeconds = 1800,
    bool StrictExitCode = false);

/// <summary>A terminal-free automation surface. stdout is final output or versioned JSONL events.</summary>
public static class ExecCommand
{
    private const int PausedExitCode = 4;

    public static Command Build()
    {
        var command = new Command("exec", "Run a non-interactive task for scripts and CI");
        var prompt = new Argument<string[]>("prompt") { Arity = ArgumentArity.ZeroOrMore };
        var json = new Option<bool>("--json") { Description = "Write versioned JSONL events to stdout" };
        var output = new Option<string?>("--output-last-message", "-o");
        var schema = new Option<string?>("--output-schema");
        var resume = new Option<string?>("--resume");
        var latest = new Option<bool>("--continue");
        var worktree = new Option<bool>("--worktree");
        var revision = new Option<string?>("--base-ref");
        var model = new Option<string?>("--model", "-m");
        var mode = new Option<string?>("--mode") { Description = "guardrail (new session default), readonly, plan, edit, auto, manual, full. Resumed sessions inherit their saved mode unless overridden for this turn." };
        var timeout = new Option<int?>("--timeout-seconds");
        var strictExitCode = new Option<bool>("--strict-exit-code")
        {
            Description = "Return exit code 4 when the turn pauses. In JSON mode, emit turn.paused.",
        };
        command.Add(prompt);
        foreach (var option in new Option[] { json, output, schema, resume, latest, worktree, revision, model, mode, timeout, strictExitCode })
            command.Add(option);
        command.SetAction(async (parse, ct) =>
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += handler;
            try
            {
                await using var runtime = CliHost.CreateRuntime();
                return await RunAsync(runtime, new ExecOptions(string.Join(' ', parse.GetValue(prompt) ?? []),
                    parse.GetValue(json), parse.GetValue(output), parse.GetValue(schema), parse.GetValue(resume),
                    parse.GetValue(latest), parse.GetValue(worktree), parse.GetValue(revision) ?? "HEAD",
                    parse.GetValue(model), parse.GetValue(mode), parse.GetValue(timeout) ?? 1800,
                    parse.GetValue(strictExitCode)),
                    Console.IsInputRedirected ? Console.In : null, Console.Out, Console.Error, cancel.Token).ConfigureAwait(false);
            }
            finally { Console.CancelKeyPress -= handler; }
        });
        return command;
    }

    internal static async Task<int> RunAsync(SeekClawRuntime runtime, ExecOptions options, TextReader? input,
        TextWriter output, TextWriter error, CancellationToken ct)
    {
        string? sessionId = null;
        try
        {
            if (options.Resume is not null && options.Continue) throw new ArgumentException("Choose either --resume or --continue.");
            if (options.TimeoutSeconds is < 1 or > 86_400) throw new ArgumentException("Timeout must be between 1 and 86400 seconds.");
            if (options.Mode is not null and not ("guardrail" or "manual" or "readonly" or "plan" or "edit" or "auto" or "full"))
                throw new ArgumentException("Unknown execution mode.");
            var prompt = options.Prompt == "-" ? "" : options.Prompt;
            if (input is not null)
            {
                var context = await CliIo.ReadPipedInputAsync(input, ct).ConfigureAwait(false);
                prompt = string.IsNullOrWhiteSpace(prompt) ? context : prompt + "\n\n<piped_context>\n" + context + "\n</piped_context>";
            }
            if (string.IsNullOrWhiteSpace(prompt)) throw new ArgumentException("A prompt or piped input is required.");
            JsonSchema? schema = null;
            if (options.SchemaFile is not null)
            {
                string schemaText;
                try
                {
                    if (new FileInfo(options.SchemaFile).Length > 1024 * 1024) throw new ArgumentException("Output schema exceeds 1 MiB.");
                    schemaText = await File.ReadAllTextAsync(options.SchemaFile, ct).ConfigureAwait(false);
                    schema = JsonSchema.FromText(schemaText);
                    // Build constraints before running the model so invalid schemas and
                    // unresolved references are argument errors, not late output failures.
                    schema.Evaluate(null, new EvaluationOptions { ValidateAgainstMetaSchema = true });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or System.Text.Json.JsonException or JsonSchemaException)
                { throw new ArgumentException("Invalid --output-schema: " + ex.Message, ex); }
                prompt += "\n\nReturn the final answer as JSON conforming to this JSON Schema. Do not wrap it in Markdown.\n" + schemaText;
            }
            using var backendLease = await runtime.BackendGate.EnterNativeAsync(ct).ConfigureAwait(false);
            if (options.Model is { } requested)
            {
                var model = runtime.Models.Resolve(requested) ?? throw new ArgumentException($"Unknown model: {requested}");
                runtime.ConfigStore.Config.Provider = model.Provider.Id; runtime.ConfigStore.Config.Model = model.Model.Id;
            }
            var workspace = runtime.Workspace;
            if (workspace.Config is not null && options.Model is not null)
            {
                workspace.Config.Provider = runtime.ConfigStore.Config.Provider;
                workspace.Config.Model = runtime.ConfigStore.Config.Model;
            }
            var session = options.Resume is not null
                ? runtime.Sessions.Load(workspace, options.Resume) ?? throw new ArgumentException("Session not found.")
                : options.Continue ? runtime.Sessions.LoadLatest(workspace) ?? throw new ArgumentException("No session to continue.")
                : runtime.Sessions.Create(workspace, networkEnabled: runtime.ConfigStore.Config.Agent.NetworkEnabled,
                    approvalMode: options.Mode ?? "guardrail");
            sessionId = session.Header.Id;
            if (options.Worktree && runtime.Worktrees.Get(workspace.Root, session.Header.Id) is null)
                await runtime.Worktrees.CreateAsync(workspace.Root, session.Header.Id, options.BaseRef, ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            using var subscription = runtime.Events.Subscribe();
            if (options.Json) await WriteJsonAsync(output, new JsonObject
            { ["type"] = "thread.started", ["sessionId"] = session.Header.Id,
                ["workspace"] = runtime.Worktrees.Resolve(workspace, session.Header.Id).Root }).ConfigureAwait(false);
            var pump = options.Json
                ? WriteEventsAsync(subscription, output, session.Header.Id)
                : CliIo.WriteProgressAsync(subscription, error);
            var approvalDenied = 0;
            runtime.Approvals.SetHandler((_, _) =>
            {
                Interlocked.Exchange(ref approvalDenied, 1);
                return ValueTask.FromResult(ToolApprovalDecision.Deny("Non-interactive execution requires an explicit mode that permits this action."));
            });
            AgentTurnResult result;
            try
            {
                using (options.Mode is not null && (options.Resume is not null || options.Continue)
                    ? session.OverrideApprovalModeForTurn(AgentModeExtensions.Parse(options.Mode)) : null)
                    result = await runtime.Agent.RunTurnAsync(session, workspace, prompt, timeout.Token).ConfigureAwait(false);
                if (result.Maintenance is { } maintenance) await maintenance.ConfigureAwait(false);
            }
            finally { runtime.Approvals.ClearHandler(); subscription.Dispose(); await pump.ConfigureAwait(false); }
            var code = result.Cancelled ? 130 : result.Error is null ? 0 : 1;
            var executionError = result.Error;
            if (code == 0 && approvalDenied != 0)
            { code = 1; executionError = "An action required interactive approval. Select an appropriate --mode for unattended execution."; }
            if (code == 0 && options.StrictExitCode && result.Paused)
                code = PausedExitCode;
            var final = result.Text;
            if (code == 0 && schema is not null)
            {
                try
                {
                    var node = JsonNode.Parse(final);
                    var validation = schema.Evaluate(node, new EvaluationOptions { OutputFormat = OutputFormat.List });
                    if (!validation.IsValid) throw new InvalidDataException("Final output does not conform to --output-schema.");
                    final = node?.ToJsonString() ?? "null";
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException)
                { executionError = ex.Message; code = 3; }
            }
            if (code == 0 && options.OutputFile is not null) await WriteOutputAsync(options.OutputFile, final, ct).ConfigureAwait(false);
            if (options.Json) await WriteJsonAsync(output, new JsonObject
            { ["type"] = code switch { 0 => "turn.completed", PausedExitCode => "turn.paused", _ => "turn.failed" },
                ["sessionId"] = session.Header.Id, ["output"] = final, ["exitCode"] = code, ["error"] = executionError,
                ["paused"] = result.Paused, ["stopReason"] = result.StopReason }).ConfigureAwait(false);
            else if (code == 0) await output.WriteLineAsync(Ansi.StripControls(final)).ConfigureAwait(false);
            else
            {
                var failure = executionError ?? code switch
                {
                    130 => "Task cancelled or timed out.",
                    PausedExitCode => $"Task paused ({result.StopReason}).",
                    _ => "Output validation failed.",
                };
                await error.WriteLineAsync(Ansi.StripControls(failure)).ConfigureAwait(false);
            }
            return code;
        }
        catch (OperationCanceledException)
        {
            if (options.Json) await WriteJsonAsync(output, new JsonObject
            { ["type"] = "turn.failed", ["sessionId"] = sessionId, ["exitCode"] = 130, ["error"] = "Task cancelled or timed out.",
                ["paused"] = false, ["stopReason"] = null }).ConfigureAwait(false);
            await error.WriteLineAsync("Task cancelled or timed out.").ConfigureAwait(false);
            return 130;
        }
        catch (Exception ex)
        {
            var code = ex is ArgumentException ? 2 : 1;
            if (options.Json) await WriteJsonAsync(output, new JsonObject
            { ["type"] = "turn.failed", ["sessionId"] = sessionId, ["exitCode"] = code, ["error"] = ex.Message,
                ["paused"] = false, ["stopReason"] = null }).ConfigureAwait(false);
            await error.WriteLineAsync(Ansi.StripControls(ex.Message)).ConfigureAwait(false);
            return code;
        }
    }

    private static async Task WriteOutputAsync(string path, string text, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        var temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { await File.WriteAllTextAsync(temporary, text + Environment.NewLine, ct).ConfigureAwait(false); File.Move(temporary, full, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static async Task WriteEventsAsync(IEventSubscription subscription, TextWriter output, string sessionId)
    {
        await foreach (var evt in subscription.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var item = evt switch
            {
                SubAgentTaskChangedEvent task when task.ParentSessionId != sessionId => null,
                _ => ProjectEvent(evt),
            };
            if (item is not null)
                await WriteJsonAsync(output, item).ConfigureAwait(false);
        }
    }

    internal static JsonObject? ProjectEvent(RuntimeEvent evt) => evt switch
    {
        TurnStartedEvent => new() { ["type"] = "turn.started" },
        AssistantTextDeltaEvent delta => new() { ["type"] = "message.delta", ["text"] = delta.Delta },
        AssistantStreamResetEvent reset => new() { ["type"] = "message.reset", ["model"] = reset.ModelRef,
            ["textLength"] = reset.TextLength, ["thinkingLength"] = reset.ThinkingLength },
        ProviderRetryEvent retry => new() { ["type"] = "provider.retry", ["model"] = retry.ModelRef,
            ["attempt"] = retry.Attempt, ["reason"] = retry.Reason, ["delayMs"] = retry.Delay.TotalMilliseconds },
        ProviderSwitchedEvent switched => new() { ["type"] = "provider.switched", ["fromModel"] = switched.FromRef,
            ["toModel"] = switched.ToRef, ["reason"] = switched.Reason },
        AssistantMessageCompletedEvent message => new() { ["type"] = "message.completed", ["text"] = message.Text },
        ToolCallStartedEvent tool => new() { ["type"] = "tool.started", ["id"] = tool.CallId, ["name"] = tool.ToolName, ["arguments"] = tool.ArgumentSummary },
        ToolCallProgressEvent progress => new() { ["type"] = "tool.output", ["id"] = progress.CallId, ["text"] = progress.Message },
        ToolCallCompletedEvent tool => new() { ["type"] = "tool.completed", ["id"] = tool.CallId, ["success"] = tool.Success, ["summary"] = tool.ResultSummary },
        FileDiffEvent diff => new() { ["type"] = "file.changed", ["path"] = diff.FilePath, ["diff"] = diff.UnifiedDiff },
        UsageRecordedEvent usage => new() { ["type"] = "usage", ["inputTokens"] = usage.InputTokens, ["outputTokens"] = usage.OutputTokens, ["cost"] = usage.Cost },
        SessionGoalChangedEvent goal => new() { ["type"] = "goal.changed", ["goal"] = goal.Goal.ToJson() },
        SubAgentStartedEvent started => SubAgentEvent("subagent.started", started, started.SubAgentId,
            started.Role, started.Name, started.ModelRef, started.ChildSessionId, new() { ["task"] = started.TaskPrompt }),
        SubAgentProgressEvent progress => SubAgentEvent("subagent.progress", progress, progress.SubAgentId,
            progress.Role, progress.Name, progress.ModelRef, progress.ChildSessionId,
            new() { ["status"] = progress.Status, ["kind"] = progress.Kind, ["detail"] = progress.Detail, ["delta"] = progress.Delta,
                ["tool"] = progress.Tool is { } activity ? new JsonObject
                {
                    ["id"] = activity.CallId, ["name"] = activity.Name, ["state"] = activity.State,
                    ["detail"] = activity.Detail, ["input"] = activity.Input, ["output"] = activity.Output,
                    ["path"] = activity.FilePath, ["diff"] = activity.Diff,
                } : null }),
        SubAgentCompletedEvent completed => SubAgentEvent("subagent.completed", completed, completed.SubAgentId,
            completed.Role, completed.Name, completed.ModelRef, completed.ChildSessionId,
            new() { ["success"] = completed.Success, ["cancelled"] = completed.Cancelled, ["summary"] = completed.Summary,
                ["output"] = completed.Output, ["elapsedMs"] = completed.Elapsed.TotalMilliseconds }),
        SubAgentTaskChangedEvent task => new() { ["type"] = "subagent.task.changed", ["id"] = task.TaskId,
            ["sessionId"] = task.ParentSessionId, ["status"] = task.Status, ["runId"] = task.RunId,
            ["batchId"] = task.BatchId, ["sourceToolId"] = task.SourceToolId,
            ["childSessionId"] = task.ChildSessionId, ["model"] = task.ModelRef },
        WarningEvent warning => new() { ["type"] = "warning", ["message"] = warning.Message },
        ErrorEvent error => new() { ["type"] = "error", ["message"] = error.Message, ["detail"] = error.Detail },
        _ => null,
    };

    private static JsonObject SubAgentEvent(string type, SubAgentActivityEvent activity, string id,
        string role, string? name, string? model, string? childSessionId, JsonObject item)
    {
        item["type"] = type;
        item["id"] = id;
        item["role"] = role;
        item["name"] = name;
        item["model"] = model;
        item["childSessionId"] = childSessionId;
        item["runId"] = activity.RunId;
        item["batchId"] = activity.BatchId;
        item["sourceToolId"] = activity.SourceToolId;
        return item;
    }

    private static Task WriteJsonAsync(TextWriter output, JsonObject item)
    { item["version"] = 1; return output.WriteLineAsync(item.ToJsonString()); }
}
