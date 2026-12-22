using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Prompts;
using SeekClaw.Runtime.Verification;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Agents;

public sealed partial class Agent
{
    // ---------------------------------------------------------------- verification

    private readonly record struct VerificationAttempt(string? RepairMessage, string? FailureSignature);

    private bool ShouldVerify(WorkspaceInfo workspace, AgentConfig agentConfig) =>
        !workspace.IsGlobal && (workspace.Config?.AutoVerify ?? agentConfig.AutoVerify);

    private async Task<VerificationAttempt> RunVerificationAsync(WorkspaceInfo workspace, int attempt, CancellationToken ct,
        AgentMode? approvalMode = null)
    {
        var command = verifier.ResolveCommand(workspace);
        if (command is null) return default;
        var mode = approvalMode ?? AgentModeExtensions.Parse(workspace.Config?.Mode ?? configStore.Config.Agent.Mode);
        if (mode.IsReadOnly() || mode.RequiresProcessIsolation())
        {
            const string reason = "Automatic verification was not run: this approval mode requires command isolation, which this runtime does not provide.";
            events.Publish(new WarningEvent(reason));
            return new VerificationAttempt(null, reason);
        }

        events.Publish(new StatusEvent("Verifying", command));
        events.Publish(new VerificationStartedEvent(command, attempt));

        var result = await verifier.VerifyAsync(workspace, ct).ConfigureAwait(false);
        events.Publish(new VerificationCompletedEvent(result.Success, Firstline(result.Output), attempt));
        if (result.Success) return default;
        if (string.IsNullOrWhiteSpace(result.Output))
        {
            // A build command that exits nonzero without diagnostic output is not
            // actionable for auto-repair; continuing would replace the user's answer
            // with a verification follow-up that cannot explain what went wrong.
            events.Publish(new WarningEvent("构建验证未通过且没有诊断输出，已跳过自动修复。"));
            return default;
        }

        var failureSignature = $"{result.Command}\n\0{result.Output}";
        var template = promptProvider.TryGet("builtin/repair");
        if (template is null)
        {
            events.Publish(new WarningEvent("Repair prompt 'builtin/repair' is missing; verification failure cannot be repaired automatically."));
            return new VerificationAttempt(null, failureSignature);
        }
        var repairMessage = promptProvider.Render(template, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["command"] = result.Command,
            ["error"] = result.Output,
        });
        return new VerificationAttempt(repairMessage, failureSignature);
    }
}
