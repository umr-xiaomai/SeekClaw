using System.Text;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Tools;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Runtime.Agents;

public sealed record ContextCompactionResult(string Status, string? Detail, long? InputTokens = null, long? SafeInputBudget = null)
{
    public ContextUsage? ContextUsage { get; init; }
}

public sealed partial class Agent
{
    private sealed class TurnContextState(SessionModelContext modelContext) : IDisposable
    {
        public UltraTurn? Ultra { get; set; }
        public void Dispose() => Ultra?.Dispose();
        public SessionModelContext ModelContext { get; set; } = modelContext;
        public bool RecoveryAttempted { get; set; }
        public bool PendingCompaction { get; set; }
        public bool ReportedTextOnlyImages { get; set; }
    }

    private sealed class ContextRequestRejected(string message) : LlmException(message, retryable: false);

    private sealed record CandidateRequest(
        ModelInfo Model, IReadOnlyList<ITool> Tools, ReasoningLevel Selection, string ProjectionKey,
        ContextRequestPreparation Preparation);

    private static ToolDefinition DescribeTool(ITool tool, bool ultra)
    {
        var schema = tool.ParameterSchema;
        if (ultra && tool is Execution.ExecCommandTool or Execution.WriteStdinTool or SubAgents.SubAgentControlTool)
            schema["properties"]!["leave_running"] = ToolSchema.Boolean(
                "Set only for an intended background service or task that should outlive this turn. Otherwise collect its results.");
        return new ToolDefinition(tool.Name, tool.Description, schema);
    }

    private async Task<LlmCompletion?> CollectCompletionAsync(
        Func<ModelInfo, LlmRequest> requestFactory, WorkspaceInfo workspace, CancellationToken ct,
        ModelInfo? pinnedModel = null)
    {
        LlmCompletion? completion = null;
        await foreach (var evt in providerManager.StreamAsync(requestFactory, workspace.Config, ct, pinnedModel: pinnedModel).ConfigureAwait(false))
        {
            if (evt is LlmCompleted completed) completion = completed.Completion;
        }
        return completion;
    }

    private async Task<CandidateRequest> PrepareCandidateAsync(
        ModelInfo model, AgentSession session, WorkspaceInfo workspace, ContextCompactionTurn turn,
        TurnContextState state, ContextCompactionTrigger trigger, ReasoningLevel selection,
        bool allowTools, bool includeGoalTool, bool includeAskUser, Func<string, string>? supplementPrompt,
        IReadOnlySet<ChatMessage>? turnInstructions, CancellationToken ct)
    {
        var config = configStore.Config;
        var isChild = subAgentScope is { Depth: > 0 };
        var effectiveNetwork = session.Header.NetworkEnabled && config.Agent.NetworkEnabled;
        var approvalMode = ResolveSessionMode(session, workspace);
        var tools = allowTools && model.Capabilities.ToolCalling
            ? FilterActiveTools(toolRegistry.All, config.Agent, workspace, model, effectiveNetwork, session.Header.Id,
                approvalMode, ultra: state.Ultra is not null).Where(tool =>
                (includeGoalTool || tool.Name != SeekClaw.Runtime.Goals.GoalTool.ToolName)
                && (includeAskUser || tool.Name != Tools.Builtin.AskUserTool.ToolName)).ToList()
            : [];
        var systemPrompt = await ComposeSystemPromptAsync(workspace, model, tools, effectiveNetwork, session.Header.Id, ct, approvalMode).ConfigureAwait(false);
        systemPrompt = supplementPrompt?.Invoke(systemPrompt) ?? systemPrompt;
        selection = isChild ? ModelCapabilityResolver.ResolveChildDefault(model.Provider, model.Model) : selection.NormalizeUserSelection();
        var clock = allowTools ? state.Ultra?.ReadClock() : null;
        if (!isChild && selection == ReasoningLevel.Ultra)
        {
            systemPrompt = AddUltraCommanderInstructions(systemPrompt, model, tools, session.Header.Id);
            if (clock is not null)
                systemPrompt = AddUltraPersistenceInstructions(systemPrompt, tools);
        }

        const string projectionKey = "history-images-v1";
        var source = BuildContextCompactionSource(session, includeImages: true, turnInstructions, turn);
        var request = new LlmRequest
        {
            Provider = model.Provider,
            Model = model.Model,
            Messages = source.Messages,
            System = systemPrompt,
            Tools = tools.Select(tool => DescribeTool(tool, state.Ultra is not null)).ToList(),
            Temperature = workspace.Config?.Temperature ?? config.Temperature,
            MaxTokens = ModelCapabilityResolver.ResolveRequestOutputLimit(model.Provider, model.Model),
            EnableThinking = ReasoningLevelAdapter.Normalize(model.Provider, model.Model, selection)
                is not (ReasoningLevel.None or ReasoningLevel.Auto),
            ThinkingBudgetTokens = config.Agent.ThinkingBudgetTokens,
            ReasoningLevel = selection,
            UltraClock = state.Ultra?.LocalOnly == true ? null : clock,
            OptimizeDeepSeek = config.Routing.DeepSeekOptimizationEnabled,
            SessionId = session.Header.Id,
        };
        if (model.Provider.MaxVisionRequestBytes is > 0 and var hardLimit && turn.LiveStartIndex is { } live
            && ModelCapabilityResolver.SupportsImageInput(model.Provider, model.Model))
        {
            var current = request with
            {
                Messages = source.Messages.Where((_, index) => source.TranscriptIndices[index] is { } original && original >= live).ToArray(),
            };
            if (!FitsVisionRequestBody(current, hardLimit))
                return new CandidateRequest(model, tools, selection, projectionKey,
                    new ContextRequestPreparation(current, ContextRequestBudget.Estimate(current), false, false, [], [], VisionRequestTooLarge));
        }
        var projection = ProjectHistoryImages(request, session, source, turn, state.ModelContext.Anchor, projectionKey);
        var preparation = await PrepareContextRequestAsync(projection.Request, session, workspace, turn, trigger,
            source.TranscriptIndices, ct, state.ModelContext.Anchor, state.ModelContext.Folds, projectionKey).ConfigureAwait(false);
        if (preparation.CanSend && model.Provider.MaxVisionRequestBytes is > 0 and var bodyLimit
            && !FitsVisionRequestBody(preparation.Request, bodyLimit))
            preparation = preparation with { CanSend = false, Detail = VisionRequestTooLarge };
        if (turn.LiveStartIndex.HasValue && !isChild)
        {
            var prepared = preparation.Request;
            var history = CaptureHistoryUsage(prepared, projection, session.ContextCheckpoint?.CoveredMessageCount ?? 0);
            preparation = preparation with { Request = prepared with { HistoryUsage = history } };
        }
        if (preparation.NewFolds.Count > 0)
        {
            state.ModelContext = state.ModelContext with
            {
                Folds = preparation.NewFolds.Concat(state.ModelContext.Folds)
                    .DistinctBy(fold => fold.ResultSequence).ToArray(),
            };
            sessionStore.SaveModelContext(session, state.ModelContext);
        }
        var compacted = preparation.CheckpointSaved || preparation.NewFolds.Count > 0;
        state.PendingCompaction |= compacted;
        if (!isChild && compacted && preparation.CanSend)
        {
            // Publish the reduced projection immediately; the next completed main request
            // replaces this estimate with provider-reported usage.
            var provisionalUsage = ContextRequestBudget.CaptureUsage(model.Ref, preparation.Request, preparation.Estimate,
                boundModelRef: session.Header.ModelRef ?? model.Ref);
            if (provisionalUsage.History is null && state.ModelContext.ContextUsage?.History is { } previousHistory)
                provisionalUsage = provisionalUsage with { History = previousHistory };
            state.ModelContext = state.ModelContext with { ContextUsage = provisionalUsage };
            sessionStore.SaveModelContext(session, state.ModelContext);
            events.Publish(new ContextUsageUpdatedEvent(provisionalUsage));
        }
        return new CandidateRequest(model, tools, selection, projectionKey, preparation);
    }

    private async Task<(LlmCompletion Completion, ModelInfo Model, LlmException? Failure,
        IReadOnlyList<ITool> Tools, ReasoningLevel Selection)> StreamOnceAsync(
        ModelInfo activeModel, AgentSession session, WorkspaceInfo workspace,
        TurnContextState state, ContextCompactionTurn turn, ReasoningLevel reasoningSelection,
        Func<bool> turnHasImages, Func<bool> allowTools, bool includeGoalTool, bool includeAskUser,
        Func<string, string>? supplementPrompt, CancellationToken ct, ModelInfo? pinnedModel,
        IReadOnlySet<ChatMessage> turnInstructions, bool excludeFromTurnUsage = false,
        Func<IReadOnlyList<ChatMessage>>? applyPendingSteering = null)
    {
        var boundModelRef = session.Header.ModelRef ?? pinnedModel?.Ref ?? activeModel.Ref;
        CandidateRequest? candidate = null;
        string? announcedModelRef = null;
        LlmCompletion? completion = null;
        var streamedText = new StringBuilder();
        var streamedThinking = new StringBuilder();
        var thinkingOpen = false;
        var replaying = false;
        var steeringUpdated = false;
        var steeringHasImages = false;
        var preparedRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ResetStream(string modelRef, bool recovery = false)
        {
            events.Publish(new AssistantStreamResetEvent(
                modelRef, streamedText.Length, streamedThinking.Length, ContextCompactionRetry: recovery));
            streamedText.Clear();
            streamedThinking.Clear();
            thinkingOpen = false;
            completion = null;
        }

        bool ApplySteering()
        {
            if (applyPendingSteering?.Invoke() is not { Count: > 0 } guidance) return false;
            steeringUpdated = true;
            steeringHasImages |= guidance.Any(message => message.Images is { Count: > 0 });
            return true;
        }

        async Task<LlmRequest> PrepareAsync(ModelInfo model, ContextCompactionTrigger trigger, CancellationToken token)
        {
            preparedRoutes.Add(model.Ref);
            ApplySteering();
            while (true)
            {
                if (steeringUpdated && trigger == ContextCompactionTrigger.Automatic)
                    trigger = ContextCompactionTrigger.Revalidate;
                if (steeringHasImages && !ModelCapabilityResolver.SupportsImageInput(model.Provider, model.Model))
                    throw new LlmImageInputRequiredException();

                try
                {
                    candidate = await PrepareCandidateAsync(model, session, workspace, turn, state, trigger, reasoningSelection,
                        allowTools(), includeGoalTool, includeAskUser, supplementPrompt, turnInstructions, token).ConfigureAwait(false);
                }
                catch (LlmException) when (!token.IsCancellationRequested)
                {
                    ApplySteering();
                    throw;
                }

                // Compaction may await another model after taking its transcript snapshot.
                // Rebuild against the committed checkpoint and the latest live instructions.
                if (!ApplySteering()) break;
                if (trigger != ContextCompactionTrigger.Overflow || candidate.Preparation.CanSend)
                    trigger = ContextCompactionTrigger.Revalidate;
            }
            if (!candidate.Preparation.CanSend)
                throw new ContextRequestRejected(candidate.Preparation.Detail ?? ContextTooLarge);
            if (!string.Equals(announcedModelRef, model.Ref, StringComparison.OrdinalIgnoreCase))
            {
                announcedModelRef = model.Ref;
                events.Publish(new ModelInvocationStartedEvent(model.Provider.Id, model.Model.Id, turn.Step ?? 0));
            }
            var prepared = candidate.Preparation;
            return subAgentScope is { Depth: > 0 } ? prepared.Request : prepared.Request with
            {
                MainContext = (turn.Step ?? 0, boundModelRef, prepared.Estimate),
                ExcludeFromTurnUsage = excludeFromTurnUsage,
            };
        }

        async Task ConsumeAsync(IAsyncEnumerable<LlmStreamEvent> stream)
        {
            await foreach (var evt in stream.ConfigureAwait(false))
            {
                switch (evt)
                {
                    case LlmStreamReset reset:
                        ResetStream(reset.ModelRef);
                        break;
                    case LlmThinkingDelta thinking:
                        thinkingOpen = true;
                        streamedThinking.Append(thinking.Text);
                        events.Publish(new ThinkingDeltaEvent(thinking.Text));
                        break;
                    case LlmTextDelta text:
                        EndThinking();
                        streamedText.Append(text.Text);
                        events.Publish(new AssistantTextDeltaEvent(text.Text));
                        break;
                    case LlmToolCallStarted started:
                        EndThinking();
                        events.Publish(new StatusEvent("Preparing tool call", started.Name));
                        break;
                    case LlmCompleted done:
                        completion = done.Completion;
                        break;
                }
            }
        }

        void EndThinking()
        {
            if (!thinkingOpen) return;
            thinkingOpen = false;
            events.Publish(new ThinkingCompletedEvent());
        }

        (LlmCompletion, ModelInfo, LlmException?, IReadOnlyList<ITool>, ReasoningLevel) Result(
            LlmCompletion result, LlmException? error = null) =>
            (result, candidate?.Model ?? activeModel, error, candidate?.Tools ?? [], candidate?.Selection ?? reasoningSelection);

        try
        {
            var isChild = subAgentScope is { Depth: > 0 };
            Func<ModelInfo, bool>? candidateFilter = isChild
                ? model => model.Model.SubAgentEnabled != false || model == pinnedModel
                    || string.Equals(model.Ref, subAgentScope?.PrimaryModelRef, StringComparison.OrdinalIgnoreCase)
                : null;
            try
            {
                while (true)
                {
                    try
                    {
                        await ConsumeAsync(providerManager.StreamPreparedAsync(
                            (model, token) => PrepareAsync(model, ContextCompactionTrigger.Automatic, token),
                            workspace.Config, ct, candidateFilter, pinnedModel, preferImageInput: turnHasImages())).ConfigureAwait(false);
                        break;
                    }
                    catch (LlmException rejection) when (state.Ultra is { LocalOnly: false } && candidate is not null
                        && streamedText.Length == 0 && streamedThinking.Length == 0
                        && OpenAiResponsesClient.IsPersistentRejection(candidate.Preparation.Request, rejection))
                    {
                        // A beta option can be unavailable even when ordinary reasoning works.
                        state.Ultra.LocalOnly = true;
                        events.Publish(new StatusEvent("Local Ultra", "模型接口未启用原生持续推理，正在使用本地 Ultra 调度"));
                    }
                }
            }
            catch (LlmContextOverflowException overflow) when (!state.RecoveryAttempted)
            {
                state.RecoveryAttempted = true;
                replaying = true;
                ResetStream(overflow.Candidate.Ref, recovery: true);
                var replayModel = overflow.Candidate;
                LlmRequest request;
                try
                {
                    request = await PrepareAsync(replayModel, ContextCompactionTrigger.Overflow, ct).ConfigureAwait(false);
                }
                catch (LlmImageInputRequiredException) when (pinnedModel is null && configStore.Config.Routing.FailoverEnabled)
                {
                    var plan = OpenCodeRouting.Plan(replayModel.Provider);
                    var imageModel = providerManager.BuildCandidates(workspace.Config).FirstOrDefault(model =>
                        !preparedRoutes.Contains(model.Ref) && candidateFilter?.Invoke(model) != false
                        && (plan is null || OpenCodeRouting.Plan(model.Provider) is not { } otherPlan || otherPlan == plan)
                        && ModelCapabilityResolver.SupportsImageInput(model.Provider, model.Model));
                    if (imageModel is null) throw;
                    replayModel = imageModel;
                    request = await PrepareAsync(replayModel, ContextCompactionTrigger.Revalidate, ct).ConfigureAwait(false);
                }
                await ConsumeAsync(providerManager.StreamSingleAsync(replayModel, request, ct)).ConfigureAwait(false);
            }

            if (completion is { CanCaptureContextUsage: true } done && candidate is not null)
            {
                if (turnHasImages() && !state.ReportedTextOnlyImages
                    && !ModelCapabilityResolver.SupportsImageInput(candidate.Model.Provider, candidate.Model.Model))
                {
                    state.ReportedTextOnlyImages = true;
                    events.Publish(new WarningEvent($"模型 {candidate.Model.Ref} 不支持图片输入。本轮图片仅以附件名称传入。"));
                }
                var prepared = candidate.Preparation;
                var anchor = ContextRequestBudget.CaptureAnchor(prepared.Request, done.Usage, candidate.ProjectionKey);
                var contextUsage = isChild ? null : done.ContextUsage ?? ContextRequestBudget.CaptureUsage(candidate.Model.Ref,
                    prepared.Request, prepared.Estimate, done.Usage.GetReported(), boundModelRef);
                if (anchor is not null || contextUsage is not null)
                {
                    state.ModelContext = state.ModelContext with
                    {
                        Anchor = anchor ?? state.ModelContext.Anchor,
                        ContextUsage = contextUsage ?? state.ModelContext.ContextUsage,
                    };
                    sessionStore.SaveModelContext(session, state.ModelContext);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Result(new LlmCompletion { Text = streamedText.ToString(), Thinking = streamedThinking.ToString(), FinishReason = "cancelled" });
        }
        catch (LlmContextOverflowException overflow)
        {
            if (streamedText.Length > 0 || streamedThinking.Length > 0) ResetStream(overflow.Candidate.Ref);
            throw new ContextRequestRejected(ContextTooLarge);
        }
        catch (LlmException ex) when (ex is not ContextRequestRejected)
        {
            var message = LlmApiErrors.UserMessage(ex);
            if (replaying && ex is not LlmImageInputRequiredException && !LlmApiErrors.IsRateLimitFailure(ex))
            {
                if (streamedText.Length > 0 || streamedThinking.Length > 0) ResetStream(candidate?.Model.Ref ?? activeModel.Ref);
                throw new ContextRequestRejected(message);
            }
            // Preserve partial output from other transport errors, without dispatching partially streamed tools.
            return Result(new LlmCompletion
            {
                Text = streamedText.ToString(), Thinking = streamedThinking.ToString(), FinishReason = "error", ErrorMessage = message,
            }, ex);
        }
        finally
        {
            EndThinking();
        }

        return Result(completion ?? new LlmCompletion
        {
            Text = streamedText.ToString(), Thinking = streamedThinking.ToString(), FinishReason = "incomplete",
        });
    }

    /// <summary>Compacts an idle session using the same candidate shape and budget as a conversation request.</summary>
    public async Task<ContextCompactionResult> CompactSessionAsync(AgentSession session, WorkspaceInfo workspace, CancellationToken ct,
        WorkspaceInfo? sessionStorageWorkspace = null)
    {
        using var lease = turns is null ? null : await turns.TryAcquireAsync(SessionTurnKey(session), ct).ConfigureAwait(false);
        if (turns is not null && lease is null) return new("busy", "会话正在运行，请在本轮结束后压缩。");
        var sessionWorkspace = sessionStorageWorkspace ?? workspace;
        ReloadSessionForTurn(session, sessionWorkspace);
        if (session.Messages.Count == 0) return new("noop", "当前会话没有可压缩的历史。");

        workspace = worktrees?.Resolve(workspace, session.Header.Id) ?? workspace;
        try
        {
            promptProvider.SetWorkspaceRoot(workspace.IsGlobal ? null : workspace.PromptsDir);
            skills?.Attach(workspace);
            if (mcp is not null)
            {
                await mcp.PrepareAsync(sessionWorkspace, ct).ConfigureAwait(false);
                mcp.BeginTurn(session.Header.Id);
            }
            var model = session.Header.ModelRef is { } modelRef
                ? modelRegistry.Resolve(modelRef) is { Provider.Enabled: true } bound ? bound
                    : throw new LlmException($"Session model '{modelRef}' is not configured or enabled.", retryable: false)
                : providerManager.ResolveActive(workspace.Config);
            var selection = session.Header.ModelRef is null
                ? ModelCapabilityResolver.ResolveMainDefault(configStore.Config, model.Provider, model.Model)
                : session.Header.ReasoningLevel;
            using var state = new TurnContextState(sessionStore.ReadModelContext(session));
            var candidate = await PrepareCandidateAsync(model, session, workspace, new ContextCompactionTurn(), state,
                ContextCompactionTrigger.Manual, selection, allowTools: true,
                includeGoalTool: goals is not null && !session.Header.Archived, includeAskUser: false,
                supplementPrompt: null, turnInstructions: null, ct).ConfigureAwait(false);
            var prepared = candidate.Preparation;
            var contextUsage = prepared.CanSend
                ? ContextRequestBudget.CaptureUsage(model.Ref, prepared.Request, prepared.Estimate,
                    boundModelRef: session.Header.ModelRef ?? model.Ref)
                : null;
            // Keep the existing occupancy contract. History is only captured from actual main requests.
            if (contextUsage is not null)
                contextUsage = contextUsage with { History = state.ModelContext.ContextUsage?.History };
            state.ModelContext = state.ModelContext with { ContextUsage = contextUsage };
            sessionStore.SaveModelContext(session, state.ModelContext);
            var status = !prepared.CanSend || prepared.Failure is not null
                ? "failed" : state.PendingCompaction ? "compacted" : "noop";
            return new ContextCompactionResult(status, prepared.Failure ?? prepared.Detail,
                prepared.Estimate.EstimatedInputTokens, prepared.Estimate.SafeInputBudget)
            {
                ContextUsage = contextUsage,
            };
        }
        catch (LlmException failure)
        {
            return new("failed", LlmApiErrors.UserMessage(failure));
        }
    }
}
