using System.Text;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Agents;

internal enum ContextCompactionTrigger { Automatic, Manual, Overflow, Revalidate }

/// <summary>RecentStartIndex can point to a persisted turn boundary when role alone cannot distinguish steering.</summary>
internal sealed record ContextCompactionTurn(int? LiveStartIndex = null, int? Step = null, int? RecentStartIndex = null);

/// <summary>Indices refer to the unmodified AgentSession.Messages, including when images are projected away.</summary>
internal sealed record ContextCompactionSource(IReadOnlyList<ChatMessage> Messages, IReadOnlyList<int?> TranscriptIndices);

internal sealed record ContextRequestPreparation(
    LlmRequest Request, ContextRequestEstimate Estimate, bool CanSend, bool CheckpointSaved,
    IReadOnlyList<ContextToolResultFold> AppliedFolds, IReadOnlyList<ContextToolResultFold> NewFolds, string? Detail,
    string? Failure = null);

public sealed partial class Agent
{
    private const string ContextTooLarge = "当前请求超过模型安全输入预算。请缩短输入、减少附件或切换到更大上下文的模型。";
    private const int MaximumBatchesPerCompaction = 6;
    private const int MinimumSummaryOutputTokens = 1_024;
    private const int MaximumSummaryOutputTokens = 16_384;
    private const int SummaryInputPerOutputToken = 16;
    private const int MinimumSummaryBatchTokens = 16_384;
    private const int RecentFailedSummaryLimit = 256;
    private const string TargetGainFailureSuffix = ":target-gain";
    private static readonly object SummaryFailuresLock = new();
    private static readonly HashSet<string> RecentSummaryFailures = [];
    private static readonly Queue<string> SummaryFailureOrder = new();
    private const string ContextInsufficientGain = "压缩未腾出足够的上下文。请缩短输入、减少附件或切换到更大上下文的模型。";

    internal static ContextCompactionSource BuildContextCompactionSource(AgentSession session, bool includeImages,
        IReadOnlySet<ChatMessage>? turnInstructions = null, ContextCompactionTurn? turn = null)
    {
        var covered = session.ContextCheckpoint?.CoveredMessageCount ?? 0;
        var liveStart = turn?.LiveStartIndex;
        var protectedStart = FindProtectedTranscriptStart(session.Messages, liveStart, turn?.RecentStartIndex);
        var messages = new List<ChatMessage>();
        var indices = new List<int?>();
        if (session.ContextCheckpoint is { } checkpoint)
        {
            messages.Add(ContextPlanner.CheckpointMessage(checkpoint.Summary));
            indices.Add(null);
        }
        var ultraHistory = BuildUltraHistoryMessages(session, liveStart ?? session.Messages.Count);
        for (var index = 0; index < session.Messages.Count; index++)
        {
            var message = session.Messages[index];
            if (message.ToolBatchId?.StartsWith(UltraToolBatchPrefix, StringComparison.Ordinal) == true)
            {
                if (index >= covered && ultraHistory.TryGetValue(index, out var finding))
                {
                    messages.Add(new ChatMessage { Role = finding.Role, Text = finding.Text, IsDerivedHistory = true });
                    indices.Add(index);
                }
                continue;
            }
            if (IsUltraTurnInstruction(message) && turnInstructions?.Contains(message) != true) continue;
            if (index < covered && index < protectedStart && turnInstructions?.Contains(message) != true) continue;
            messages.Add(includeImages ? message : StripMessageImages(message));
            indices.Add(index);
        }
        return RepairProjectedToolExchanges(messages, indices);
    }

    /// <summary>
    /// Prepare the actual candidate before sending. Pass raw, checkpoint-aware history with its source indices.
    /// The caller owns overflow retry accounting, usage-anchor capture, fold persistence and stream reset.
    /// </summary>
    internal async Task<ContextRequestPreparation> PrepareContextRequestAsync(LlmRequest request, AgentSession session,
        WorkspaceInfo workspace, ContextCompactionTurn turn, ContextCompactionTrigger trigger,
        IReadOnlyList<int?> transcriptIndices, CancellationToken ct, ContextInputTokenAnchor? anchor = null,
        IReadOnlyCollection<ContextToolResultFold>? storedFolds = null, string? projectionKey = null)
    {
        ct.ThrowIfCancellationRequested();
        if (transcriptIndices.Count != request.Messages.Count)
            throw new ArgumentException("Every request message needs a transcript mapping or a synthetic marker.", nameof(transcriptIndices));

        var transcript = session.Messages.ToArray();
        var checkpoint = session.ContextCheckpoint;
        var covered = checkpoint?.CoveredMessageCount ?? 0;
        var checkpointIndex = checkpoint is not null && transcriptIndices.Count > 0 && transcriptIndices[0] is null ? 0 : -1;
        var protectedFrom = FindProtectedRequestStart(transcript, transcriptIndices, turn);
        var source = BindCompactionSource(session, request, transcript, transcriptIndices);
        var replay = ContextToolResultFolding.Project(source, storedFolds, newSavingsTarget: 0, protectFromIndex: protectedFrom);
        var baselineRequest = request with { Messages = replay.Messages };
        var baseline = ContextRequestBudget.Estimate(baselineRequest, anchor, projectionKey: projectionKey);
        var fixedMessages = request.Messages.Where((message, index) => message.Role == ChatRole.User
            && turn.LiveStartIndex is { } live && index >= protectedFrom
            && (transcriptIndices[index] is not { } originalIndex || originalIndex >= live)).ToArray();
        var fixedEstimate = ContextRequestBudget.Estimate(request with { Messages = fixedMessages });
        if (fixedEstimate.ExceedsSafeBudget)
            return new ContextRequestPreparation(baselineRequest, baseline, false, false, replay.AppliedFolds, [], ContextTooLarge);

        var activated = trigger switch
        {
            ContextCompactionTrigger.Automatic or ContextCompactionTrigger.Revalidate =>
                configStore.Config.Agent.EnableContextCompaction && baseline.ShouldAutoCompact,
            ContextCompactionTrigger.Manual => true,
            ContextCompactionTrigger.Overflow => true,
            _ => throw new ArgumentOutOfRangeException(nameof(trigger)),
        };
        if (!activated)
        {
            var maySend = !baseline.ExceedsSafeBudget || trigger == ContextCompactionTrigger.Automatic;
            return new ContextRequestPreparation(baselineRequest, baseline, maySend, false, replay.AppliedFolds, [], null);
        }

        // Use local estimates on both sides whenever a projection invalidates the real-usage anchor.
        var localBaseline = baseline.UsedAnchor ? ContextRequestBudget.Estimate(baselineRequest) : baseline;
        var manual = trigger == ContextCompactionTrigger.Manual;
        // Manual compaction folds every eligible old result before considering a summary.
        var foldTarget = manual ? long.MaxValue : Math.Max(1, baseline.EstimatedInputTokens - baseline.TargetLine);
        if (trigger == ContextCompactionTrigger.Overflow) foldTarget = Math.Max(foldTarget, baseline.MinimumMeaningfulSavings);
        var folds = ContextToolResultFolding.Project(source, storedFolds, foldTarget, protectFromIndex: protectedFrom);
        var foldedRequest = request with { Messages = folds.Messages };
        var estimate = folds.NewFolds.Count == 0 ? baseline : ContextRequestBudget.Estimate(foldedRequest);
        var bestRequest = foldedRequest;
        var checkpointSaved = false;

        var summarizable = FindSummarizablePrefix(transcriptIndices, foldedRequest.Messages, protectedFrom, covered);
        var remainingRequest = ReplaceSummarizedPrefix(foldedRequest, checkpointIndex, summarizable.Start, summarizable.End, null);
        var remainingEstimate = ContextRequestBudget.Estimate(remainingRequest);
        var localFoldedEstimate = folds.NewFolds.Count == 0 ? localBaseline : estimate;
        var removableTokens = localFoldedEstimate.EstimatedInputTokens - remainingEstimate.EstimatedInputTokens;
        var possibleSavings = summarizable.IsEmpty ? 0 : Math.Min(removableTokens,
            SummarizableContentTokens(foldedRequest.Messages, summarizable.Start, summarizable.End));
        var forceSummary = trigger == ContextCompactionTrigger.Overflow
            && !localBaseline.IsSignificantGain(localBaseline.EstimatedInputTokens - estimate.EstimatedInputTokens);
        var shouldSummarize = estimate.ShouldAttemptSummary(!summarizable.IsEmpty, possibleSavings, forceSummary);
        if (manual && !summarizable.IsEmpty)
        {
            // Probe the cheapest nonempty checkpoint, including the wrapper and message overhead.
            var minimumSummary = ContextPlanner.CheckpointMessage("x");
            var minimumSummaryTokens = ContextRequestBudget.EstimateMessageSequence(foldedRequest, [minimumSummary]);
            shouldSummarize = possibleSavings > (checkpointIndex < 0 ? 1 : 0) && removableTokens > minimumSummaryTokens;
        }
        string? summaryFailure = null;
        if (!remainingEstimate.ExceedsSafeBudget && shouldSummarize)
        {
            var outcome = await SummarizeContextPrefixAsync(foldedRequest, session, workspace, turn, summarizable,
                checkpointIndex, localBaseline, manual, ct).ConfigureAwait(false);
            summaryFailure = outcome.Failure;
            var proposed = outcome.Checkpoint;
            if (proposed is not null)
            {
                // Repaired results can be reordered or synthetic. Commit through the last original row covered.
                var lastIndex = -1;
                for (var index = summarizable.Start; index < proposed.RequestEnd; index++)
                    if (transcriptIndices[index] is { } original) lastIndex = Math.Max(lastIndex, original);
                if (sessionStore.TrySaveContextCheckpoint(session, lastIndex + 1, transcript[lastIndex], proposed.Summary))
                {
                    bestRequest = proposed.Request;
                    estimate = proposed.Estimate;
                    checkpointSaved = true;
                    events.Publish(new StatusEvent("Context compacted", $"{lastIndex + 1 - covered} earlier messages summarized"));
                }
            }
        }

        var changed = checkpointSaved || folds.NewFolds.Count > 0;
        var gained = changed ? localBaseline.EstimatedInputTokens - estimate.EstimatedInputTokens : 0;
        var canSend = !estimate.ExceedsSafeBudget && (trigger != ContextCompactionTrigger.Overflow || localBaseline.IsSignificantGain(gained));
        string? detail = null;
        if (!canSend)
            detail = trigger == ContextCompactionTrigger.Overflow ? ContextInsufficientGain : ContextTooLarge;
        else if (manual && !changed && summaryFailure is not null)
            detail = summaryFailure;
        else if (manual && !changed && summarizable.IsEmpty)
            detail = "当前会话没有可压缩的历史。";
        else if (estimate.EstimatedInputTokens > estimate.TargetLine)
            detail = $"上下文占用 {estimate.EstimatedInputTokens:N0}/{estimate.SafeInputBudget:N0} tokens。保留了当前及近期轮次，未达到压缩目标。";
        return new ContextRequestPreparation(bestRequest, estimate, canSend, checkpointSaved, folds.AppliedFolds, folds.NewFolds, detail,
            manual && !changed && summaryFailure is not null ? summaryFailure : null);
    }

    private static ContextTranscriptMessage[] BindCompactionSource(AgentSession session, LlmRequest request,
        IReadOnlyList<ChatMessage> transcript, IReadOnlyList<int?> indices)
    {
        var source = new ContextTranscriptMessage[indices.Count];
        var hasIds = session.MessageIds.Count == transcript.Count;
        for (var index = 0; index < indices.Count; index++)
        {
            var message = request.Messages[index];
            if (indices[index] is not { } originalIndex)
            {
                source[index] = new ContextTranscriptMessage(null, message);
                continue;
            }
            if (originalIndex < 0 || originalIndex >= transcript.Count || transcript[originalIndex].Role != message.Role)
                throw new ArgumentException("Invalid transcript mapping.", nameof(indices));
            // In-memory sessions have no SQLite IDs. Their transcript slot is also guarded by a content digest.
            var stableSequence = hasIds ? session.MessageIds[originalIndex] : -1L - originalIndex;
            source[index] = new ContextTranscriptMessage(stableSequence, message, transcript[originalIndex]);
        }
        return source;
    }

    private static int FindProtectedRequestStart(IReadOnlyList<ChatMessage> transcript, IReadOnlyList<int?> indices,
        ContextCompactionTurn turn)
    {
        var from = FindProtectedTranscriptStart(transcript, turn.LiveStartIndex, turn.RecentStartIndex);
        for (var index = 0; index < indices.Count; index++)
            if (indices[index] is { } originalIndex && originalIndex >= from) return index;
        return 0;
    }

    private static int FindProtectedTranscriptStart(IReadOnlyList<ChatMessage> transcript, int? liveIndex, int? recentIndex)
    {
        if (liveIndex is < 0 || liveIndex >= transcript.Count) throw new ArgumentOutOfRangeException(nameof(liveIndex));
        if (recentIndex is < 0 || recentIndex >= transcript.Count || recentIndex > liveIndex)
            throw new ArgumentOutOfRangeException(nameof(recentIndex));
        if (recentIndex is { } start) return start;
        var searchEnd = liveIndex ?? transcript.Count;
        var recentRounds = liveIndex.HasValue ? 1 : 2;
        var firstMarkedStart = FirstMarkedTurnStart(transcript);
        // Unmarked user messages in the marked suffix belong to the preceding explicit turn.
        for (var index = searchEnd - 1; index >= firstMarkedStart; index--)
        {
            if (IsMarkedTurnStart(transcript[index]) && --recentRounds == 0) return index;
        }

        var retainExtra = false;
        for (var index = Math.Min(searchEnd, firstMarkedStart) - 1; index >= 0; index--)
        {
            if (!IsHistoricalUserBoundary(transcript, index, firstMarkedStart)) continue;
            if (--recentRounds > 0) continue;
            if (retainExtra || index == 0 || IsExplicitGoalResume(transcript[index].Text)) return index;
            // A legacy User row following a completed reply may be same-turn steering.
            // Keep one additional candidate boundary when the runtime recorded a finish reason.
            if (transcript[index - 1].FinishReason is null) return index;
            retainExtra = true;
        }
        return 0;
    }

    private static bool IsMarkedTurnStart(ChatMessage message) => message.Role == ChatRole.User && message.StartsTurn;

    private static int FirstMarkedTurnStart(IReadOnlyList<ChatMessage> messages)
    {
        for (var index = 0; index < messages.Count; index++)
            if (IsMarkedTurnStart(messages[index])) return index;
        return messages.Count;
    }

    private static bool IsHistoricalUserBoundary(IReadOnlyList<ChatMessage> messages, int index, int firstMarkedStart)
    {
        var message = messages[index];
        if (message.Role != ChatRole.User) return false;
        if (index >= firstMarkedStart) return IsMarkedTurnStart(message);
        if (IsExplicitGoalResume(message.Text)) return true;
        var content = message.Text.AsSpan().TrimStart();
        if (content.StartsWith(">>> [System Directive:", StringComparison.Ordinal)
            || content.StartsWith(">>> [output truncated]", StringComparison.Ordinal)
            || (content.StartsWith("The automatic verification step reported errors:", StringComparison.Ordinal)
                && message.Text.Contains("Assess the failure before attempting repairs:", StringComparison.Ordinal))) return false;
        if (index == 0) return true;
        var previous = messages[index - 1];
        // A new turn after a tool block or truncated response is ambiguous in older
        // transcripts. Retain the preceding user request along with the exchange.
        return previous.Role is not (ChatRole.User or ChatRole.Tool)
            && previous.ToolCalls is not { Count: > 0 }
            && !IsOutputTruncated(previous.FinishReason);
    }

    private static bool IsExplicitGoalResume(string text) => text.StartsWith(
        ">>> [System Directive: The user resumed the stored conversation goal.", StringComparison.Ordinal);

    private readonly record struct SummarizablePrefix(int Start, int End)
    {
        public bool IsEmpty => Start == End;
    }

    private static SummarizablePrefix FindSummarizablePrefix(IReadOnlyList<int?> indices,
        IReadOnlyList<ChatMessage> messages, int protectedFrom, int covered)
    {
        var start = 0;
        while (start < protectedFrom && (indices[start] is not { } first || first < covered)) start++;
        var end = start;
        while (end < protectedFrom)
        {
            if (indices[end] is { } originalIndex ? originalIndex < covered : messages[end].Role != ChatRole.Tool) break;
            end++;
        }
        if (end < protectedFrom)
        {
            var firstMarkedStart = FirstMarkedTurnStart(messages);
            while (end > start && !IsHistoricalUserBoundary(messages, end, firstMarkedStart)) end--;
        }
        return new SummarizablePrefix(start, end);
    }

    private static LlmRequest ReplaceSummarizedPrefix(LlmRequest request, int checkpointIndex, int start, int end, ChatMessage? summary)
    {
        var messages = new List<ChatMessage>();
        if (summary is not null) messages.Add(summary);
        for (var index = 0; index < request.Messages.Count; index++)
        {
            if (index == checkpointIndex || (index >= start && index < end)) continue;
            messages.Add(request.Messages[index]);
        }
        return request with { Messages = messages };
    }

    private sealed record ProposedCheckpoint(string Summary, int RequestEnd, LlmRequest Request, ContextRequestEstimate Estimate);
    private sealed record SummaryCompactionOutcome(ProposedCheckpoint? Checkpoint, string? Failure);

    private async Task<SummaryCompactionOutcome> SummarizeContextPrefixAsync(LlmRequest request, AgentSession session,
        WorkspaceInfo workspace, ContextCompactionTurn turn, SummarizablePrefix prefix, int checkpointIndex,
        ContextRequestEstimate baseline, bool manual, CancellationToken ct)
    {
        var instruction = promptProvider.TryGet("builtin/summarize");
        if (instruction is null) return new(null, "上下文压缩提示词缺失。");
        var capacity = ModelCapabilityResolver.ResolveCapacity(request.Provider, request.Model);
        var maxOutput = Math.Min(capacity.MaxOutput, Math.Clamp(capacity.ContextWindow / 16,
            MinimumSummaryOutputTokens, MaximumSummaryOutputTokens));
        if (maxOutput <= 0) return new(null, "当前模型没有可用的摘要输出预算。");
        var summaryRequest = new LlmRequest
        {
            Provider = request.Provider,
            Model = request.Model,
            Messages = [],
            System = instruction,
            MaxTokens = maxOutput,
            EnableThinking = false,
            ReasoningLevel = ContextRequestBudget.IsAnthropic(request)
                || ReasoningLevelAdapter.IsDeepSeek(request.Provider, request.Model)
                ? ReasoningLevel.None : ReasoningLevel.Auto,
            OptimizeDeepSeek = request.OptimizeDeepSeek,
            Purpose = "compaction",
        };
        var suffix = ChatMessage.User("请根据以上对话历史生成阶段性总结。");
        var source = WithoutImages(request.Messages);
        var summary = checkpointIndex < 0 ? null : source[checkpointIndex];
        var start = prefix.Start;
        var pinned = new ModelInfo(request.Provider, request.Model);
        ProposedCheckpoint? best = null;
        var workingEstimate = ContextRequestBudget.Estimate(request);
        var minimumSavings = manual ? 1 : baseline.MinimumMeaningfulSavings;
        var batchInputTarget = Math.Max(MinimumSummaryBatchTokens,
            (long)maxOutput * SummaryInputPerOutputToken);
        var attempts = 0;
        var maximumAttempts = MaximumBatchesPerCompaction * 2;
        var batch = 0;
        var announced = false;
        string? failure = null;

        while (start < prefix.End && batch < MaximumBatchesPerCompaction && attempts < maximumAttempts)
        {
            ct.ThrowIfCancellationRequested();
            attempts++;
            // Keep each summary request bounded so the generated checkpoint can fit without truncation.
            var newSummaryReserve = summary is null ? Math.Min(maxOutput, Math.Max(32, baseline.SafeInputBudget / 100)) : 0;
            var requiredCoverage = manual ? long.MaxValue : Math.Max(minimumSavings,
                workingEstimate.EstimatedInputTokens - workingEstimate.TargetLine + newSummaryReserve);
            var coverageTarget = Math.Min(batchInputTarget, requiredCoverage);
            var (messages, end) = BuildHardBudgetedSummaryBatch(summaryRequest, source, start, prefix.End, summary,
                suffix, coverageTarget, request);
            if (end == start || SummarizableContentTokens(source, start, end) < minimumSavings)
            {
                failure = "没有可压缩的完整历史轮次。";
                break;
            }
            var input = summaryRequest with { Messages = messages };
            var failureKey = SummaryFailureKey(session, input);
            var eligiblePrefixKey = SummaryFailureKey(session, summaryRequest, source, start, prefix.End, summary);
            if (!manual)
            {
                var skipped = false;
                lock (SummaryFailuresLock)
                    skipped = RecentSummaryFailures.Contains(failureKey)
                        || RecentSummaryFailures.Contains(eligiblePrefixKey)
                        || RecentSummaryFailures.Contains(failureKey + TargetGainFailureSuffix)
                        || RecentSummaryFailures.Contains(eligiblePrefixKey + TargetGainFailureSuffix);
                if (skipped)
                {
                    failure = "相同历史此前压缩失败，已跳过重复请求。";
                    break;
                }
            }
            if (!announced)
            {
                if (turn.Step is { } step) PublishWorkflow(step, "compact", "压缩记忆");
                events.Publish(new StatusEvent("Compacting context", $"{prefix.End - prefix.Start} earlier messages"));
                announced = true;
            }
            LlmCompletion? completion;
            try
            {
                completion = await CollectCompletionAsync(_ => input, workspace, ct, pinned).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (LlmException ex) when (ex is LlmContextOverflowException || LlmApiErrors.IsContextOverflow(ex))
            {
                RecordSummaryFailure(failureKey, eligiblePrefixKey);
                failure = "上下文摘要请求超过模型的输入窗口。";
                events.Publish(new WarningEvent("Context compaction summary exceeded the provider's input window."));
                break;
            }
            catch (LlmException ex) when (LlmApiErrors.IsRateLimitFailure(ex))
            {
                // Sending the pending main request to this route would repeat the exhausted retries.
                throw;
            }
            catch (Exception ex)
            {
                failure = "上下文压缩失败，请稍后重试。";
                events.Publish(new WarningEvent($"Context compaction failed: {ex.Message}"));
                break;
            }
            if (completion?.ErrorMessage is { } error)
            {
                if (LlmApiErrors.IsContextMessage(error)) RecordSummaryFailure(failureKey, eligiblePrefixKey);
                failure = "模型未能完成上下文压缩。";
                break;
            }
            if (IsOutputTruncated(completion?.FinishReason))
            {
                if (batchInputTarget > MinimumSummaryBatchTokens && attempts < maximumAttempts)
                {
                    batchInputTarget = Math.Max(MinimumSummaryBatchTokens, batchInputTarget / 2);
                    events.Publish(new WarningEvent(
                        "Context compaction summary reached the output limit; retrying with a smaller batch."));
                    continue;
                }
                RecordSummaryFailure(failureKey, eligiblePrefixKey);
                failure = "模型生成的摘要达到输出上限。";
                events.Publish(new WarningEvent("Context compaction summary reached the model output limit."));
                break;
            }
            if (string.IsNullOrWhiteSpace(completion?.Text))
            {
                RecordSummaryFailure(failureKey, eligiblePrefixKey);
                failure = "模型返回了空摘要。";
                break;
            }
            var text = completion.Text.Trim();
            var textTokens = ContextRequestBudget.TextTokens(text);
            var previousSummaryTokens = summary is null ? 0 : Math.Max(0,
                ContextRequestBudget.TextTokens(summary.Text) - ContextRequestBudget.TextTokens(ContextPlanner.CheckpointMessage("").Text));
            var nextSummary = ContextPlanner.CheckpointMessage(text);
            var candidate = ReplaceSummarizedPrefix(request, checkpointIndex, prefix.Start, end, nextSummary);
            var nextEstimate = ContextRequestBudget.Estimate(candidate);
            var contentGain = SummarizableContentTokens(source, start, end) + previousSummaryTokens - textTokens;
            var requestGain = workingEstimate.EstimatedInputTokens - nextEstimate.EstimatedInputTokens;
            if (textTokens > maxOutput || contentGain < minimumSavings || requestGain < minimumSavings)
            {
                // A positive gain below the automatic minimum can still be accepted by Manual.
                var failureSuffix = textTokens <= maxOutput && contentGain > 0 && requestGain > 0 ? TargetGainFailureSuffix : "";
                RecordSummaryFailure(failureKey + failureSuffix, eligiblePrefixKey + failureSuffix);
                failure = "压缩没有显著减少上下文。";
                break;
            }
            summary = nextSummary;
            start = end;
            workingEstimate = nextEstimate;
            best = new ProposedCheckpoint(text, end, candidate, workingEstimate);
            batch++;
            if (!manual && workingEstimate.EstimatedInputTokens <= workingEstimate.TargetLine) break;
        }
        return new(best, best is null ? failure : null);
    }

    private static long SummarizableContentTokens(IReadOnlyList<ChatMessage> messages, int start, int end)
    {
        long contentTokens = 0;
        for (var index = start; index < end; index++)
        {
            var entry = messages[index];
            if (entry.Role == ChatRole.Tool && ContextToolResultFolding.IsFoldedPlaceholder(entry)) continue;
            if (!string.IsNullOrWhiteSpace(entry.Text)) contentTokens += ContextRequestBudget.TextTokens(entry.Text);
        }
        return contentTokens;
    }

    private static string SummaryFailureKey(AgentSession session, LlmRequest request,
        IReadOnlyList<ChatMessage>? prefix = null, int start = 0, int end = 0, ChatMessage? summary = null)
    {
        using var hash = new ContextContentDigest();
        hash.Add(session.FilePath);
        hash.Add(session.Scope);
        hash.Add(session.Header.Id);
        ContextRequestBudget.AddRouteIdentity(hash, request);
        hash.Add(request.Model.Id);
        hash.Add(ModelCapabilityResolver.ResolveCapacity(request.Provider, request.Model).ContextWindow);
        hash.Add(OpenCodeRouting.ClampMaxOutput(request.Provider, request.Model, request.MaxTokens) ?? 0);
        hash.Add(request.OptimizeDeepSeek);
        hash.Add(request.System);
        var gemini = ContextRequestBudget.IsGemini(request);
        hash.Add(prefix is not null);
        if (prefix is null)
        {
            hash.Add(request.Messages.Count);
            foreach (var message in request.Messages) hash.AddMessage(message, includeStructuredToolContent: gemini);
        }
        else
        {
            hash.Add(summary is not null);
            if (summary is not null) hash.AddMessage(summary, includeStructuredToolContent: gemini);
            hash.Add(end - start);
            for (var index = start; index < end; index++) hash.AddMessage(prefix[index], includeStructuredToolContent: gemini);
        }
        return hash.Finish();
    }

    private static void RecordSummaryFailure(string batchKey, string eligiblePrefixKey)
    {
        lock (SummaryFailuresLock)
        {
            if (RecentSummaryFailures.Add(batchKey)) SummaryFailureOrder.Enqueue(batchKey);
            if (RecentSummaryFailures.Add(eligiblePrefixKey)) SummaryFailureOrder.Enqueue(eligiblePrefixKey);
            while (SummaryFailureOrder.Count > RecentFailedSummaryLimit)
                RecentSummaryFailures.Remove(SummaryFailureOrder.Dequeue());
        }
    }

    internal static (IReadOnlyList<ChatMessage> Input, int End) BuildHardBudgetedSummaryBatch(LlmRequest request,
        IReadOnlyList<ChatMessage> source, int start, int end, ChatMessage? previousSummary, ChatMessage suffix,
        long coverageTarget = long.MaxValue, LlmRequest? coverageRequest = null)
    {
        var input = new List<ChatMessage>();
        if (previousSummary is not null) input.Add(previousSummary);
        input.Add(suffix);
        var estimate = ContextRequestBudget.Estimate(request with { Messages = input });
        if (estimate.ExceedsSafeBudget) return ([], start);
        var remaining = estimate.SafeInputBudget - estimate.EstimatedInputTokens;
        var next = start;
        var firstMarkedStart = FirstMarkedTurnStart(source);
        long coverage = 0;
        while (next < end && remaining > 0 && coverage < coverageTarget)
        {
            var groupEnd = next + 1;
            while (groupEnd < end && !IsHistoricalUserBoundary(source, groupEnd, firstMarkedStart)) groupEnd++;
            var round = source.Skip(next).Take(groupEnd - next).ToArray();
            var malformedCalls = round.Any(HasInvalidToolCallIds);
            var group = malformedCalls ? [FlattenSummaryRound(round)] : ContextPlanner.EnsureCompleteToolTurns(round);
            var tokens = ContextRequestBudget.EstimateMessageSequence(request, group);
            // Keep the entire oversized round and everything after it in the request tail.
            // A checkpoint may advance only over complete rounds actually given to the summarizer.
            if (tokens > remaining) break;
            input.InsertRange(input.Count - 1, group);
            remaining -= tokens;
            if (coverageRequest is not null)
                coverage += ContextRequestBudget.EstimateMessageSequence(coverageRequest,
                    coverageRequest.Messages.Skip(next).Take(groupEnd - next).ToArray());
            else
                coverage += tokens;
            next = groupEnd;
        }
        // Merged messages and cache cut points can affect the assembled request estimate.
        return next == start || ContextRequestBudget.Estimate(request with { Messages = input }).ExceedsSafeBudget
            ? ([], start) : (input, next);
    }

    private static bool HasInvalidToolCallIds(ChatMessage message)
    {
        if (message.Role != ChatRole.Assistant || message.ToolCalls is not { Count: > 0 } calls) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return calls.Any(call => string.IsNullOrWhiteSpace(call.Id) || !ids.Add(call.Id));
    }

    private static ChatMessage FlattenSummaryRound(IReadOnlyList<ChatMessage> round)
    {
        var text = new StringBuilder();
        foreach (var message in round)
        {
            text.Append('[').Append(message.Role);
            if (message.ToolName is { } name) text.Append(' ').Append(name);
            if (message.ToolCallId is { } id) text.Append(" id=").Append(id);
            text.AppendLine("]").AppendLine(message.Text);
            foreach (var call in message.ToolCalls ?? [])
                text.Append(call.Name).Append(" id=").Append(call.Id).Append(' ').AppendLine(call.ArgumentsJson);
        }
        return ChatMessage.User(text.ToString());
    }
}
