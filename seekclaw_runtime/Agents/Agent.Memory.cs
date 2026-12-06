using System.Text.Json;
using System.Text.RegularExpressions;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Agents;

public sealed partial class Agent
{
    private async Task CaptureCrossSessionMemoryAsync(
        AgentSession session,
        WorkspaceInfo workspace,
        ModelInfo? pinnedModel,
        string userInput,
        CancellationToken ct)
    {
        var userText = SessionTitleGenerator.GetUserText(userInput).Trim();
        if (userText.Length == 0) return;
        if (userText.Length > 12_000) userText = userText[..12_000];
        var instruction = promptProvider.TryGet("builtin/memory_extract");
        if (instruction is null)
        {
            events.Publish(new Events.WarningEvent("Cross-session memory prompt 'builtin/memory_extract' is missing; no memory was saved."));
            return;
        }

        try
        {
            var existing = memoryStore.ListRecent(40).Reverse().Select(entry => $"- {entry.Content}");
            var input = $"""
                <existing-memory>
                {string.Join("\n", existing)}
                </existing-memory>
                <current-user-message>
                {userText}
                </current-user-message>
                """;
            var completion = await CollectCompletionAsync(
                candidate => new LlmRequest
                {
                    Provider = candidate.Provider,
                    Model = candidate.Model,
                    Messages = [ChatMessage.User(input)],
                    System = instruction,
                    Temperature = OpenCodeRouting.IsActive(candidate.Provider)
                        ? workspace.Config?.Temperature ?? configStore.Config.Temperature
                        : 0,
                    MaxTokens = Math.Min(candidate.Model.EffectiveMaxOutput, 1_200),
                    EnableThinking = false,
                    ReasoningLevel = ReasoningLevel.None,
                    Purpose = "memory-extraction",
                },
                workspace, ct, pinnedModel).ConfigureAwait(false);

            if (completion is null || completion.ErrorMessage is not null || completion.ToolCalls.Count > 0
                || completion.FinishReason is "error" or "cancelled" or "incomplete" or "length" or "max_tokens") return;

            foreach (var content in ParseCrossSessionMemories(completion.Text, userText))
                memoryStore.Save(content, workspace, session.Header.Id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Memory maintenance is optional; cancellation must not invalidate the finished turn.
        }
        catch (Exception ex)
        {
            // A memory extraction failure is never allowed to turn a successful task into an error.
            events.Publish(new Events.WarningEvent($"Cross-session memory was not updated: {ex.Message}"));
        }
    }

    internal static IReadOnlyList<string> ParseCrossSessionMemories(string? output, string userInput)
    {
        if (string.IsNullOrWhiteSpace(output) || string.IsNullOrWhiteSpace(userInput)) return [];
        var text = output.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal) && text.EndsWith("```", StringComparison.Ordinal))
        {
            var firstNewLine = text.IndexOf('\n');
            if (firstNewLine > 0 && firstNewLine < text.Length - 3
                && text[..firstNewLine].TrimEnd() is "```" or "```json")
                text = text[(firstNewLine + 1)..^3].Trim();
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];

            var normalizedUserInput = NormalizeMemoryText(userInput);
            var memories = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in document.RootElement.EnumerateArray())
            {
                if (candidate.ValueKind != JsonValueKind.Object) continue;
                if (ReadMemoryField(candidate, "kind") is not ("preference" or "convention" or "decision" or "fact")) continue;

                var content = ReadMemoryField(candidate, "content");
                var evidence = ReadMemoryField(candidate, "evidence");
                if (content.Length is 0 or > 240 || evidence.Length == 0
                    || !normalizedUserInput.Contains(evidence, StringComparison.Ordinal)
                    || SensitiveMemoryRegex().IsMatch(content) || SensitiveMemoryRegex().IsMatch(evidence)) continue;

                if (seen.Add(content)) memories.Add(content);
                if (memories.Count == 3) break;
            }
            return memories;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string ReadMemoryField(JsonElement candidate, string name) =>
        candidate.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? NormalizeMemoryText(value.GetString() ?? "") : "";

    private static string NormalizeMemoryText(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex(@"(?:-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----|\b(?:api[_-]?key|access[_-]?token|secret|password|passwd)\b\s*[:=]\s*\S+|\bBearer\s+[A-Za-z0-9._~+/=-]{16,})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveMemoryRegex();
}
