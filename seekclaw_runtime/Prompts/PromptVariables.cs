using System.Runtime.InteropServices;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Prompts;

/// <summary>Builds the standard {{variable}} set available to every prompt file.</summary>
public static class PromptVariables
{
    public static Dictionary<string, string> Build(
        WorkspaceInfo? workspace,
        ModelInfo? model,
        IReadOnlyCollection<string>? toolNames = null,
        string? memory = null,
        string mode = "edit",
        bool networkEnabled = true,
        bool autoVerify = true,
        string personality = "pragmatic",
        string? approvalPolicy = null)
    {
        var hasWorkspace = workspace is { IsGlobal: false };
        var isSsh = workspace?.SshTarget is not null;
        var languageKinds = hasWorkspace
            ? workspace!.ProjectKinds.Where(kind => !kind.Equals("git", StringComparison.OrdinalIgnoreCase)).ToList()
            : new List<string>();
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["cwd"] = workspace is null ? Directory.GetCurrentDirectory() : workspace.WorkingDirectory,
            ["datetime"] = DateTimeOffset.Now.ToString("yyyy-MM-dd zzz"),
            ["os"] = isSsh
                ? $"Remote SSH ({workspace!.SshTarget!.DisplayName} · {workspace.SshTarget.Host})"
                : RuntimeInformation.OSDescription,
            ["platform"] = isSsh ? "ssh-remote" : RuntimeInformation.RuntimeIdentifier,
            ["workspace"] = hasWorkspace ? workspace!.Root : "",
            ["workspace_folders"] = hasWorkspace && workspace!.AllWorkspaceFolders().Count > 1
                ? string.Join(", ", workspace.AllWorkspaceFolders().Skip(1))
                : "",
            ["project"] = hasWorkspace ? workspace!.Name : "",
            ["ssh_host"] = isSsh ? $"{workspace!.SshTarget!.DisplayName} ({workspace.SshTarget.Host})" : "",
            // "git" is a repository marker, not a language; keep it out of the
            // {{language}} variable so prompts read "Project: x (dotnet)" not "… (git)".
            ["language"] = hasWorkspace
                ? (languageKinds.Count > 0 ? string.Join(", ", languageKinds) : "general")
                : "",
            ["scope"] = workspace?.IsGlobal == true ? "global" : "workspace",
            ["model"] = model?.Model.Id ?? "",
            ["provider"] = model?.Provider.Id ?? "",
            ["vision"] = model is not null && ModelCapabilityResolver.SupportsImageInput(model.Provider, model.Model) ? "true" : "false",
            ["image"] = model?.Model.Capabilities.Image == true ? "true" : "false",
            ["tool"] = toolNames is null ? "" : string.Join(", ", toolNames),
            ["memory"] = memory ?? "",
            ["mode"] = mode,
            ["network"] = networkEnabled ? "enabled" : "disabled",
            ["approval_policy"] = approvalPolicy ?? mode.Trim().ToLowerInvariant() switch
            {
                "manual" or "ask" or "guardrail" => "on-request",
                _ => "never",
            },
            ["sandbox_mode"] = Agents.AgentModeExtensions.Parse(mode) switch
            {
                Agents.AgentMode.Manual or Agents.AgentMode.Plan or Agents.AgentMode.ReadOnly => "read_only",
                Agents.AgentMode.Full => "unrestricted",
                _ => "workspace_write",
            },
            ["auto_verify"] = autoVerify ? "true" : "false",
            ["personality"] = personality,
        };
        return variables;
    }

    /// <summary>
    /// Gives a vision-capable model an explicit capability contract. This is appended by the
    /// runtime even when a workspace overrides the normal system prompt, so a model cannot
    /// mistake a UI capability declaration for an unsupported text-only session.
    /// </summary>
    public static string BuildCapabilityInstruction(bool vision, bool imageOutput = false)
    {
        if (!vision) return "";

        var outputInstruction = imageOutput
            ? "The configured provider may also expose image output; use it only when the request and provider protocol support it."
            : "The current response channel is text unless the provider explicitly exposes another output modality; do not promise image generation.";

        return $"""
[MODEL CAPABILITIES: MULTIMODAL]
This model is configured to accept visual image input. Image attachments in user messages are available to you as part of the request; inspect and reason about their visual content together with the text.
Do not say that you lack a vision encoder, cannot see images, or are text-only when an image is attached. Refer to the relevant image or filename when useful, and be explicit about uncertainty when visual details are ambiguous.
{outputInstruction}
""";
    }
}
