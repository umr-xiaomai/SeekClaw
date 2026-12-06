using System.Text;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;

namespace SeekClaw.Runtime.Agents;

public sealed partial class Agent
{
    private const int RecentImageTurns = 2;
    private const int OrdinaryHistoryImages = 2;
    private const int HistoryVisionRequestBytes = 64 * 1024 * 1024;
    private const string VisionRequestTooLarge = "图片请求超过当前供应商的请求体限制。请减少附件或缩小图片后重试。";

    private sealed record ProjectedImage(int TranscriptIndex, int ImageIndex, ChatImageAttachment Image);

    private sealed record HistoryImageProjection(LlmRequest Request, IReadOnlyList<ProjectedImage> All,
        IReadOnlyDictionary<ProjectedImage, string> Omissions);

    private static HistoryImageProjection ProjectHistoryImages(LlmRequest request, AgentSession session,
        ContextCompactionSource source, ContextCompactionTurn turn, ContextInputTokenAnchor? anchor, string projectionKey)
    {
        var transcript = session.Messages;
        var liveStart = turn.LiveStartIndex ?? transcript.Count;
        var liveInput = Array.IndexOf(source.TranscriptIndices.ToArray(), (int?)liveStart);
        var referenceText = string.Join('\n', transcript.Skip(liveStart)
            .Where(message => message.Role == ChatRole.User).Select(message => message.Text));
        var recentRows = RecentCompletedImageRows(transcript, liveStart);
        var all = transcript.SelectMany((message, index) => message.Role is ChatRole.User or ChatRole.Tool
            ? (message.Images ?? []).Select((image, imageIndex) => new ProjectedImage(index, imageIndex, image)) : []).ToArray();
        if (all.Length == 0) return new(request, all, new Dictionary<ProjectedImage, string>());

        var rows = new Dictionary<int, int>();
        for (var i = 0; i < source.TranscriptIndices.Count; i++)
            if (source.TranscriptIndices[i] is { } original) rows.TryAdd(original, i);

        var omissions = new Dictionary<ProjectedImage, string>();
        var selected = new Dictionary<int, List<ChatImageAttachment>>();
        var referenced = new List<ChatImageAttachment>();
        var vision = ModelCapabilityResolver.SupportsImageInput(request.Provider, request.Model);
        var covered = session.ContextCheckpoint?.CoveredMessageCount ?? 0;
        var previous = all.Where(item => item.TranscriptIndex < liveStart).ToArray();
        var ids = previous.ToLookup(item => item.Image.Id, StringComparer.OrdinalIgnoreCase);
        var names = previous.ToLookup(item => item.Image.Name, StringComparer.OrdinalIgnoreCase);
        var explicitReferences = previous.Where(item => liveInput >= 0
            && ((ids[item.Image.Id].Count() == 1 && MentionsImage(referenceText, item.Image.Id))
                || (names[item.Image.Name].Count() == 1 && MentionsImage(referenceText, item.Image.Name))))
            .ToHashSet();

        foreach (var item in all)
        {
            var available = rows.TryGetValue(item.TranscriptIndex, out var row);
            if (item.TranscriptIndex < covered && !available) omissions[item] = "checkpoint";
            else if (!vision && available) omissions[item] = "model";
            else if (!available || item.TranscriptIndex < liveStart) omissions[item] = "recency";
            else AddImage(selected, row, item.Image);
        }

        LlmRequest Assemble()
        {
            var messages = new ChatMessage[request.Messages.Count];
            for (var index = 0; index < messages.Length; index++)
            {
                var message = request.Messages[index];
                selected.TryGetValue(index, out var sent);
                var text = message.Text;
                if (message.Images is { Count: > 0 } images)
                {
                    var omitted = images.Where(image => sent?.Contains(image) != true).ToArray();
                    if (omitted.Length > 0)
                        text += "\n[Image attachments without pixels: "
                            + string.Join(", ", omitted.Select(image => ImageLabel(image.Name))) + "]";
                }
                if (index == liveInput && referenced.Count > 0)
                    text += "\n[Referenced earlier images attached here: "
                        + string.Join(", ", referenced.Select(image => ImageLabel(image.Name))) + "]";
                messages[index] = sent is null && text == message.Text ? message : WithProjectedImages(message, sent?.ToArray(), text);
            }
            return request with { Messages = messages };
        }

        var projected = Assemble();
        if (!vision) return new(projected, all, omissions);
        var ordinaryCount = 0;
        // An explicit reference travels with the current user input even if its original row
        // is covered by a checkpoint during this request. New images are admitted first.
        var configuredLimit = request.Provider.MaxVisionRequestBytes;
        var historyLimit = configuredLimit is > 0 ? Math.Min(configuredLimit.Value, HistoryVisionRequestBytes) : HistoryVisionRequestBytes;
        foreach (var item in previous.Where(explicitReferences.Contains)
            .Concat(previous.OrderByDescending(item => item.TranscriptIndex).Where(item => !explicitReferences.Contains(item))))
        {
            var explicitlyReferenced = explicitReferences.Contains(item);
            if (!explicitlyReferenced && (!recentRows.Contains(item.TranscriptIndex) || ordinaryCount >= OrdinaryHistoryImages
                || !rows.ContainsKey(item.TranscriptIndex))) continue;
            var row = explicitlyReferenced ? liveInput : rows[item.TranscriptIndex];
            AddImage(selected, row, item.Image);
            if (explicitlyReferenced) referenced.Add(item.Image);
            var candidate = Assemble();
            if (ContextRequestBudget.Estimate(candidate, anchor, projectionKey: projectionKey).ExceedsSafeBudget || !FitsVisionRequestBody(candidate, historyLimit))
            {
                selected[row].RemoveAt(selected[row].Count - 1);
                if (selected[row].Count == 0) selected.Remove(row);
                if (explicitlyReferenced) referenced.RemoveAt(referenced.Count - 1);
                omissions[item] = "budget";
                continue;
            }
            omissions.Remove(item);
            projected = candidate;
            if (!explicitlyReferenced) ordinaryCount++;
        }
        return new(projected, all, omissions);
    }

    private static void AddImage(Dictionary<int, List<ChatImageAttachment>> selected, int row, ChatImageAttachment image)
    {
        if (!selected.TryGetValue(row, out var images)) selected[row] = images = [];
        images.Add(image);
    }

    private static bool MentionsImage(string text, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        static bool IsFileCharacter(char character) => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.';
        for (var offset = 0; offset < text.Length;)
        {
            var index = text.IndexOf(value, offset, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            var end = index + value.Length;
            if ((index == 0 || !IsFileCharacter(text[index - 1]))
                && (end == text.Length || !IsFileCharacter(text[end]))) return true;
            offset = end;
        }
        return false;
    }

    private static string ImageLabel(string name) => name.Replace('\n', ' ').Replace('\r', ' ');

    private static HashSet<int> RecentCompletedImageRows(IReadOnlyList<ChatMessage> transcript, int end)
    {
        var firstMarked = FirstMarkedTurnStart(transcript);
        var rows = new HashSet<int>();
        var remaining = RecentImageTurns;
        var turnEnd = end;
        ChatMessage? lastAnswer = null;
        for (var index = end - 1; index >= 0; index--)
        {
            var message = transcript[index];
            if (lastAnswer is null && message.Role == ChatRole.Assistant && message.ToolCalls is not { Count: > 0 })
                lastAnswer = message;
            if (!IsHistoricalUserBoundary(transcript, index, firstMarked)) continue;
            if (lastAnswer is not null && lastAnswer.FinishReason is not ("error" or "cancelled" or "incomplete")
                && !IsOutputTruncated(lastAnswer.FinishReason))
            {
                for (var row = index; row < turnEnd; row++)
                    if (transcript[row].Images is { Count: > 0 }) rows.Add(row);
                if (--remaining == 0) break;
            }
            lastAnswer = null;
            turnEnd = index;
        }
        return rows;
    }

    internal static bool FitsVisionRequestBody(LlmRequest request, int limit)
    {
        if (!request.HasImages) return true;
        var wireKind = ContextRequestBudget.WireKind(request).ToLowerInvariant();
        // These adapters can omit tool images, so only user images give a guaranteed lower bound.
        var imageRows = wireKind is "gemini" or "openai-responses"
            ? request.Messages.Where(message => message.Role == ChatRole.User) : request.Messages;
        if (imageRows.SelectMany(message => message.Images ?? []).Sum(image => (long)image.Data.Length) >= limit)
            return false;
        var body = wireKind switch
        {
            "anthropic" => AnthropicClient.BuildBody(request),
            "openai-responses" => OpenAiResponsesClient.BuildBody(request),
            "gemini" => GeminiClient.BuildBody(request),
            _ => OpenAiCompatibleClient.BuildBody(request),
        };
        return Encoding.UTF8.GetByteCount(body.ToJsonString()) <= limit;
    }

    private static ContextHistoryUsage CaptureHistoryUsage(LlmRequest request, HistoryImageProjection projection, int covered)
    {
        var images = new Dictionary<ChatImageAttachment, int>(ReferenceEqualityComparer.Instance);
        foreach (var message in request.Messages.Where(message => message.Role is ChatRole.User or ChatRole.Tool))
            foreach (var image in message.Images ?? []) images[image] = images.GetValueOrDefault(image) + 1;
        var imageCount = images.Values.Sum();
        var omissions = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in projection.All.OrderBy(item => projection.Omissions.ContainsKey(item)))
        {
            if (!projection.Omissions.TryGetValue(item, out var reason) && images.GetValueOrDefault(item.Image) > 0)
            {
                images[item.Image]--;
                continue;
            }
            if (item.TranscriptIndex < covered) reason = "checkpoint";
            reason ??= "recency";
            omissions[reason] = omissions.GetValueOrDefault(reason) + 1;
        }
        var anthropic = ContextRequestBudget.IsAnthropic(request);
        var original = request.Messages.Count(message => !message.IsContextSummary && !message.IsDerivedHistory
            && !IsUltraTurnInstruction(message) && (message.Role == ChatRole.User
            || message.Role == ChatRole.Assistant && (!anthropic || message.AssistantHistoryText().Length > 0
                || message.ToolCalls is { Count: > 0 } || DeepSeekOptimizationPolicy.ShouldPassBackAnthropicThinking(request, message))));
        return new ContextHistoryUsage(original, request.Messages.Count(message => message.IsContextSummary),
            request.Messages.Count(message => message.Role == ChatRole.Tool), imageCount, omissions.Values.Sum(),
            omissions.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new ContextImageOmission(pair.Key, pair.Value)).ToArray());
    }
}
