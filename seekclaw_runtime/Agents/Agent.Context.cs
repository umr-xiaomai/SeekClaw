using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Agents;

public sealed partial class Agent
{
    /// <summary>
    /// History copy with image payloads removed for text-only consumers.
    /// </summary>
    internal static IReadOnlyList<ChatMessage> WithoutImages(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.All(message => message.Images is not { Count: > 0 }))
            return messages;
        return messages.Select(StripMessageImages).ToList();
    }

    private static ChatMessage StripMessageImages(ChatMessage message) =>
        message.Images is not { Count: > 0 } ? message : WithProjectedImages(message, null);

    private static ChatMessage WithProjectedImages(ChatMessage message, IReadOnlyList<ChatImageAttachment>? images,
        string? text = null) => new()
        {
            Role = message.Role,
            StartsTurn = message.StartsTurn,
            IsContextSummary = message.IsContextSummary,
            IsDerivedHistory = message.IsDerivedHistory,
            Text = text ?? message.Text,
            Images = images,
            ModelRef = message.ModelRef,
            FinishReason = message.FinishReason,
            ErrorMessage = message.ErrorMessage,
            Thinking = message.Thinking,
            ThinkingSignature = message.ThinkingSignature,
            ViewedImages = message.ViewedImages,
            ContextCompacted = message.ContextCompacted,
            ToolCalls = message.ToolCalls,
            ToolBatchId = message.ToolBatchId,
            SubAgentRunId = message.SubAgentRunId,
            ToolCallId = message.ToolCallId,
            ToolName = message.ToolName,
            ToolSuccess = message.ToolSuccess,
            ToolDiff = message.ToolDiff,
            ToolFilePath = message.ToolFilePath,
            ToolContent = message.ToolContent, ToolStructuredContent = message.ToolStructuredContent, ToolMetadata = message.ToolMetadata,
            ToolWidgets = message.ToolWidgets,
            Timestamp = message.Timestamp,
        };

    private static ContextCompactionSource RepairProjectedToolExchanges(IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<int?> transcriptIndices)
    {
        var repaired = new List<ChatMessage>(messages.Count);
        var indices = new List<int?>(messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Role == ChatRole.Tool) continue;
            if (message.Role != ChatRole.Assistant || message.ToolCalls is not { Count: > 0 } calls)
            {
                repaired.Add(message);
                indices.Add(transcriptIndices[index]);
                continue;
            }

            var callIds = new HashSet<string>(StringComparer.Ordinal);
            var validCalls = calls.Where(call => !string.IsNullOrWhiteSpace(call.Id) && callIds.Add(call.Id)).ToArray();
            repaired.Add(validCalls.Length == calls.Count ? message : new ChatMessage
            {
                Role = message.Role,
                Text = message.Text,
                Images = message.Images,
                ModelRef = message.ModelRef,
                FinishReason = message.FinishReason,
                ErrorMessage = message.ErrorMessage,
                Thinking = message.Thinking,
                ThinkingSignature = message.ThinkingSignature,
                ViewedImages = message.ViewedImages,
                ContextCompacted = message.ContextCompacted,
                ToolCalls = validCalls.Length == 0 ? null : validCalls,
                Timestamp = message.Timestamp,
            });
            indices.Add(transcriptIndices[index]);

            var results = new Dictionary<string, int>(StringComparer.Ordinal);
            var cursor = index + 1;
            while (cursor < messages.Count && messages[cursor].Role == ChatRole.Tool)
            {
                if (messages[cursor].ToolCallId is { } id && callIds.Contains(id)) results.TryAdd(id, cursor);
                cursor++;
            }
            foreach (var call in validCalls)
            {
                if (results.TryGetValue(call.Id, out var result))
                {
                    repaired.Add(messages[result]);
                    indices.Add(transcriptIndices[result]);
                }
                else
                {
                    repaired.Add(ChatMessage.ToolResult(call.Id, call.Name,
                        "Tool execution did not complete. Retry the tool if its result is still needed.", false));
                    indices.Add(null);
                }
            }
            index = cursor - 1;
        }
        return new ContextCompactionSource(repaired, indices);
    }
}
