using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Events;

namespace SeekClaw.Runtime.Providers;

internal sealed class LlmImageInputRequiredException()
    : LlmException("当前路由无法发送追加的图片。请切换到支持图片输入的模型后重试。", retryable: false);

public interface IProviderManager
{
    /// <summary>Resolves the model to use right now: workspace override → profile → routing strategy.</summary>
    ModelInfo ResolveActive(WorkspaceConfig? workspace = null);

    /// <summary>Ordered failover chain starting with the active model.</summary>
    IReadOnlyList<ModelInfo> BuildCandidates(WorkspaceConfig? workspace = null);

    /// <summary>
    /// Streams a completion with retry (exponential backoff + jitter), circuit breaking and
    /// automatic provider failover. Once the first token arrives the stream is committed and
    /// errors propagate instead of switching providers mid-answer.
    /// </summary>
    IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        Func<ModelInfo, LlmRequest> requestFactory,
        WorkspaceConfig? workspace,
        CancellationToken ct,
        Func<ModelInfo, bool>? candidateFilter = null,
        ModelInfo? pinnedModel = null);

    /// <summary>Prepares the request against the actual candidate before each attempt.</summary>
    async IAsyncEnumerable<LlmStreamEvent> StreamPreparedAsync(
        Func<ModelInfo, CancellationToken, Task<LlmRequest>> prepareRequest,
        WorkspaceConfig? workspace,
        [EnumeratorCancellation] CancellationToken ct,
        Func<ModelInfo, bool>? candidateFilter = null,
        ModelInfo? pinnedModel = null, bool preferImageInput = false)
    {
        // Existing implementations can use the pinned one-candidate compatibility route.
        var candidate = pinnedModel ?? (candidateFilter is null && !preferImageInput
            ? ResolveActive(workspace)
            : BuildCandidates(workspace).Where(candidate => candidateFilter?.Invoke(candidate) != false)
                .OrderByDescending(candidate => preferImageInput && ModelCapabilityResolver.SupportsImageInput(candidate.Provider, candidate.Model))
                .FirstOrDefault());
        if (candidate is null || (pinnedModel is not null && candidateFilter?.Invoke(candidate) == false))
            throw new LlmException("No compatible models configured.", retryable: false);
        var request = await prepareRequest(candidate, ct).ConfigureAwait(false);
        await foreach (var evt in StreamAsync(_ => request, workspace, ct, pinnedModel: candidate).ConfigureAwait(false))
            yield return evt;
    }

    /// <summary>Replays a single request on the supplied route.</summary>
    IAsyncEnumerable<LlmStreamEvent> StreamSingleAsync(ModelInfo model, LlmRequest request, CancellationToken ct) =>
        StreamAsync(_ => request with { SingleSend = true }, null, ct, pinnedModel: model);

    /// <summary>Sends a minimal real completion to verify a model end-to-end.</summary>
    Task<(bool Success, string Detail, double LatencyMs)> TestModelAsync(ModelInfo model, CancellationToken ct = default);

    /// <summary>Fetches model identifiers from a provider's model-list endpoint.</summary>
    Task<IReadOnlyList<string>> FetchModelsAsync(ProviderConfig provider, string? url = null, CancellationToken ct = default);
    async Task<IReadOnlyList<ModelConfig>> FetchModelDetailsAsync(ProviderConfig provider, string? url = null, CancellationToken ct = default)
        => (await FetchModelsAsync(provider, url, ct).ConfigureAwait(false)).Select(id => new ModelConfig { Id = id }).ToList();
}

public sealed class ProviderManager(
    IConfigStore configStore,
    IModelRegistry registry,
    ILlmClientFactory clientFactory,
    ILlmHttpFactory httpFactory,
    IUsageTracker usageTracker,
    IEventBus eventBus,
    CircuitBreaker? breaker = null) : IProviderManager
{
    private CircuitBreaker? _breaker;
    private RetryConfig Retry => configStore.Config.Routing.Retry;
    // A shared breaker can be injected by the daemon so circuit state survives
    // across isolated per-turn runtimes; standalone runtimes create their own.
    private CircuitBreaker Breaker => _breaker ??= breaker ?? new CircuitBreaker(Retry);

    public ModelInfo ResolveActive(WorkspaceConfig? workspace = null)
    {
        var candidates = BuildCandidates(workspace);
        if (candidates.Count == 0)
            throw new LlmException(
                "No models configured. Run 'seekclaw provider add' or edit ~/.seekclaw/config.json.",
                retryable: false);
        return candidates[0];
    }

    public IReadOnlyList<ModelInfo> BuildCandidates(WorkspaceConfig? workspace = null)
    {
        var config = configStore.Config;
        var explicitRefs = new List<string>();

        // 1. Workspace override beats everything.
        if (!string.IsNullOrWhiteSpace(workspace?.Model))
            explicitRefs.Add(Qualify(workspace!.Model!, workspace.Provider ?? config.Provider));

        // 2. Global active model selection.
        if (!string.IsNullOrWhiteSpace(config.Model))
            explicitRefs.Add(Qualify(config.Model!, config.Provider));

        // 3. Global fallback chain.
        var chain = explicitRefs
            .Concat(config.Routing.Fallback)
            .Select(registry.Resolve)
            .Where(m => m is not null && m.Provider.Enabled)
            .Select(m => m!)
            .DistinctBy(m => m.Ref, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (chain.Count == 0)
            chain = registry.All().ToList();

        if (!configStore.Config.Routing.FailoverEnabled && chain.Count > 0)
            return [chain[0]];

        // Keep an OpenCode primary on its plan even when circuits or image capability reorder candidates.
        if (chain.Count > 0 && OpenCodeRouting.Plan(chain[0].Provider) is { } primaryPlan)
            chain.RemoveAll(model => OpenCodeRouting.Plan(model.Provider) is { } plan && plan != primaryPlan);

        // Skip open circuits, but never filter down to nothing.
        var healthy = chain.Where(m => !Breaker.IsOpen(m.Ref)).ToList();
        return healthy.Count > 0 ? healthy : chain;
    }

    public IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        Func<ModelInfo, LlmRequest> requestFactory, WorkspaceConfig? workspace, CancellationToken ct,
        Func<ModelInfo, bool>? candidateFilter = null, ModelInfo? pinnedModel = null) =>
        StreamPreparedAsync((model, _) => Task.FromResult(requestFactory(model)), workspace, ct, candidateFilter, pinnedModel);

    public IAsyncEnumerable<LlmStreamEvent> StreamPreparedAsync(
        Func<ModelInfo, CancellationToken, Task<LlmRequest>> prepareRequest,
        WorkspaceConfig? workspace, CancellationToken ct,
        Func<ModelInfo, bool>? candidateFilter = null, ModelInfo? pinnedModel = null, bool preferImageInput = false) =>
        StreamCoreAsync(prepareRequest, workspace, candidateFilter, pinnedModel, singleSend: false, ct, preferImageInput);

    public IAsyncEnumerable<LlmStreamEvent> StreamSingleAsync(ModelInfo model, LlmRequest request, CancellationToken ct) =>
        StreamCoreAsync((_, _) => Task.FromResult(request with
        {
            Provider = model.Provider,
            Model = model.Model,
            SingleSend = true,
        }), null, null, model, singleSend: true, ct);

    private async IAsyncEnumerable<LlmStreamEvent> StreamCoreAsync(
        Func<ModelInfo, CancellationToken, Task<LlmRequest>> prepareRequest,
        WorkspaceConfig? workspace, Func<ModelInfo, bool>? candidateFilter, ModelInfo? pinnedModel,
        bool singleSend, [EnumeratorCancellation] CancellationToken ct, bool preferImageInput = false)
    {
        IReadOnlyList<ModelInfo> candidates = pinnedModel is null ? BuildCandidates(workspace) : [pinnedModel];
        if (candidateFilter is not null)
            candidates = candidates.Where(candidateFilter).ToList();
        if (preferImageInput && pinnedModel is null)
            candidates = candidates.OrderByDescending(candidate =>
                ModelCapabilityResolver.SupportsImageInput(candidate.Provider, candidate.Model)).ToArray();
        if (candidates.Count == 0)
            throw new LlmException(
                candidateFilter is null ? "No models configured." : "No compatible models configured.",
                retryable: false);

        // Optional automatic failover: when disabled, only the active model is tried and a
        // failed request stops the turn with the real error instead of switching to another
        // provider/model (routing.failoverEnabled, default on).
        if (!configStore.Config.Routing.FailoverEnabled && candidates.Count > 1)
            candidates = candidates.Take(1).ToList();

        LlmException? lastError = null;
        // Every candidate failure is remembered so the final error can explain each model
        // that was tried (the active model first) instead of surfacing only the last
        // fallback's error -- e.g. a default cloud provider that has no API key configured.
        var failures = new List<(string Ref, LlmException Error)>();

        string? openCodePlan = null;
        HashSet<string>? quotaFallbackRefs = null;
        ModelInfo? previous = null;
        var requiresImageInput = false;
        foreach (var model in candidates)
        {
            var plan = OpenCodeRouting.Plan(model.Provider);
            if (openCodePlan is not null && plan is not null && plan != openCodePlan) continue;
            if (quotaFallbackRefs is not null && (plan != "go" || !quotaFallbackRefs.Contains(model.Ref))) continue;
            if (requiresImageInput && !ModelCapabilityResolver.SupportsImageInput(model.Provider, model.Model)) continue;
            openCodePlan ??= plan;
            var isFirst = previous is null;
            if (previous is not null)
                eventBus.Publish(new ProviderSwitchedEvent(previous.Ref, model.Ref, lastError?.Message ?? "failover"));
            previous = model;

            var probeAcquired = Breaker.TryBeginHalfOpenProbe(model.Ref);
            var retriedReasoning = false;
            var retriedVision = false;
            try
            {
                for (var attempt = 1; attempt <= (singleSend ? 1 : Math.Max(1, Retry.MaxAttempts)); attempt++)
                {
                    ct.ThrowIfCancellationRequested();

                    var hasOutput = false;
                    LlmCompletion? completion = null;
                    LlmException? failure = null;
                    LlmRequest request;
                    try
                    {
                        request = await prepareRequest(model, ct).ConfigureAwait(false);
                    }
                    catch (LlmImageInputRequiredException ex)
                    {
                        if (pinnedModel is not null || !configStore.Config.Routing.FailoverEnabled) throw;
                        lastError = ex;
                        requiresImageInput = true;
                        break;
                    }
                    catch (LlmException ex) when (LlmApiErrors.IsRateLimitFailure(ex))
                    {
                        // The compaction request already consumed its provider retry budget.
                        // Fail over without trying the main request again on this candidate.
                        lastError = ex;
                        if (singleSend || !configStore.Config.Routing.FailoverEnabled) throw;
                        if (plan == "go" && ex.ErrorCode == OpenCodeRouting.QuotaCode)
                            quotaFallbackRefs ??= ConfiguredFallbackRefs();
                        else if (isFirst && (!ex.Retryable || LlmApiErrors.IsQuotaExhaustion(ex)))
                            throw;
                        break;
                    }
                    var stopwatch = Stopwatch.StartNew();
                    double? firstTokenMs = null;
                    double? firstTextMs = null;
                    double? firstToolMs = null;
                    var streamedVision = request.HasImages && request.StreamResponse
                        && OpenCodeRouting.KindForCapabilities(request.Provider, request.Model) != "gemini";
                    var sentReasoning = !singleSend && ReasoningLevelAdapter.HasWireReasoning(request);
                    IAsyncEnumerator<LlmStreamEvent>? stream = null;

                    // The finally below disposes the provider stream on every exit path,
                    // including when the consumer abandons the iterator mid-stream (for
                    // example Ctrl+C while a turn is still in "thinking"). Without it the
                    // response body/connection would stay open until the provider times out.
                    try
                    {
                        try
                        {
                            var client = clientFactory.GetClient(OpenCodeRouting.ResolveKind(model.Provider, model.Model));
                            stream = client.StreamAsync(request, ct).GetAsyncEnumerator(ct);
                        }
                        catch (LlmException ex)
                        {
                            failure = ex;
                        }

                        while (failure is null)
                        {
                            LlmStreamEvent? evt;
                            try
                            {
                                if (!await stream!.MoveNextAsync().ConfigureAwait(false)) break;
                                evt = stream.Current;
                            }
                            catch (LlmException ex)
                            {
                                failure = ex;
                                break;
                            }

                            hasOutput = true;
                            if (evt is LlmVisionStreamStarted) continue;
                            if (evt is LlmThinkingDelta { Text.Length: > 0 } or LlmTextDelta { Text.Length: > 0 } or LlmToolCallStarted)
                            {
                                var elapsed = stopwatch.Elapsed.TotalMilliseconds;
                                firstTokenMs ??= elapsed;
                                if (evt is LlmTextDelta) firstTextMs ??= elapsed;
                                if (evt is LlmToolCallStarted) firstToolMs ??= elapsed;
                            }
                            if (evt is LlmCompleted done)
                            {
                                stopwatch.Stop();
                                completion = done.Completion;
                                if (request.MainContext is { } main && completion.CanCaptureContextUsage)
                                {
                                    var reported = completion.Usage.GetReported();
                                    completion = completion with
                                    {
                                        ContextUsage = Agents.ContextRequestBudget.CaptureUsage(model.Ref, request,
                                            main.Estimate, reported, main.BoundModelRef),
                                        RequestUsage = request.ExcludeFromTurnUsage ? null : new MainRequestUsage(main.Step,
                                            reported.TotalInputTokens, reported.OutputTokens, reported.CachedInputTokens,
                                            reported.CacheCreationInputTokens, reported.ReasoningTokens, stopwatch.Elapsed.TotalMilliseconds)
                                        {
                                            TtftMs = firstTokenMs,
                                            OutputElapsedMs = OutputDuration(),
                                        },
                                    };
                                    evt = new LlmCompleted(completion);
                                }
                            }
                            yield return evt;
                            // Completion is authoritative. Never read/retry past this boundary:
                            // the caller may now execute the completed tool calls.
                            if (completion is not null) break;
                        }
                    }
                    finally
                    {
                        if (stream is not null)
                            await stream.DisposeAsync().ConfigureAwait(false);
                    }

                    // A buffered reply can emit several synthetic deltas at once. Avoid
                    // reporting parser time as a generation rate for such replies.
                    double? OutputDuration() => firstTokenMs is { } first && request.StreamResponse
                        && stopwatch.Elapsed.TotalMilliseconds - first >= 10
                        ? stopwatch.Elapsed.TotalMilliseconds - first : null;

                    ct.ThrowIfCancellationRequested();
                    if (failure is null && completion is not null)
                    {
                        Breaker.RecordSuccess(model.Ref);
                        RecordUsage(model, completion, stopwatch, success: true, firstTokenMs, firstTextMs, firstToolMs, OutputDuration());
                        yield break;
                    }

                    failure ??= new LlmException($"{model.Provider.Id} stream ended without a completed response.");
                    failure = OpenCodeRouting.ClassifyError(model.Provider, failure);
                    lastError = failure;
                    var canRetry = failure.Retryable && !LlmApiErrors.IsQuotaExhaustion(failure);
                    RecordUsage(model, null, stopwatch, success: false, firstTokenMs, firstTextMs, firstToolMs);
                    if (failure is LlmContextOverflowException) throw failure;
                    if (LlmApiErrors.IsContextOverflow(failure))
                        throw LlmApiErrors.ContextOverflow(model, failure);
                    if (canRetry)
                        Breaker.RecordFailure(model.Ref);
                    if (singleSend) throw failure;
                    if (streamedVision && !hasOutput && !retriedVision && IsVisionStreamRejection(failure))
                    {
                        ModelCapabilityResolver.RecordVisionStreamRejection(request);
                        retriedVision = true;
                        eventBus.Publish(new StatusEvent("Retrying image request without streaming", model.Ref));
                        attempt--;
                        continue;
                    }
                    if (plan == "go" && failure.ErrorCode == OpenCodeRouting.QuotaCode)
                    {
                        if (hasOutput || !configStore.Config.Routing.FailoverEnabled) throw failure;
                        quotaFallbackRefs ??= ConfiguredFallbackRefs();
                        break;
                    }

                    // Only repeat this model invocation, whose tool calls have not been
                    // committed. Earlier tool executions remain in request history.
                    //
                    // Remember this observation independently of the user declaration. One retry
                    // is allowed even when the transport retry budget is exhausted.
                    if (!hasOutput && !retriedReasoning && sentReasoning
                        && IsReasoningParameterRejection(failure))
                    {
                        ModelCapabilityResolver.RecordReasoningRejection(request.Provider, request.Model);
                        retriedReasoning = true;
                        eventBus.Publish(new StatusEvent(
                            "Model rejected reasoning parameters; retrying without them.", model.Ref));
                        attempt--;
                        continue;
                    }

                    if (canRetry && attempt < Retry.MaxAttempts && (!hasOutput || !request.HasImages))
                    {
                        TimeSpan delay;
                        if (failure.RetryAt is { } retryAt)
                        {
                            var remaining = retryAt - DateTimeOffset.UtcNow;
                            var maxDelay = TimeSpan.FromSeconds(Math.Max(1, Retry.MaxDelaySeconds));
                            if (remaining > maxDelay)
                            {
                                if (hasOutput || isFirst && !configStore.Config.Routing.FailoverEnabled)
                                    throw failure;
                                break;
                            }
                            delay = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
                        }
                        else
                        {
                            delay = BackoffDelay(attempt, model);
                        }
                        eventBus.Publish(new ProviderRetryEvent(model.Ref, attempt, failure.Message, delay));
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                        if (hasOutput) yield return new LlmStreamReset(model.Ref);
                        continue;
                    }

                    // Do not splice another provider into a partially displayed answer.
                    // Non-retryable errors of the selected provider also remain explicit.
                    if (hasOutput || (isFirst && !canRetry)) throw failure;
                    break;
                }
            }
            finally
            {
                if (probeAcquired)
                    Breaker.EndProbe(model.Ref);
            }

            // All retries for this candidate were exhausted; remember the failure too.
            if (lastError is not null && !failures.Exists(failure => failure.Ref == model.Ref))
                failures.Add((model.Ref, lastError));
        }

        throw BuildFailoverException(failures, lastError);
    }

    private HashSet<string> ConfiguredFallbackRefs() => configStore.Config.Routing.Fallback.Select(registry.Resolve)
        .OfType<ModelInfo>().Select(candidate => candidate.Ref).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Builds the terminal error when every candidate model failed. A single failure keeps its
    /// original message; multiple failures are aggregated in candidate order (the active model
    /// first) so clients see the real cause instead of a confusing fallback error.
    /// </summary>
    private static LlmException BuildFailoverException(
        IReadOnlyList<(string Ref, LlmException Error)> failures,
        LlmException? lastError)
    {
        if (failures.Count == 0)
            return lastError ?? new LlmException("All providers failed.", retryable: false);
        if (failures.Count == 1)
            return failures[0].Error;

        var builder = new StringBuilder();
        builder.Append($"All candidate models failed after automatic failover ({failures.Count} tried):");
        foreach (var (refName, error) in failures)
        {
            builder.Append('\n');
            builder.Append("- ");
            builder.Append(refName);
            builder.Append(": ");
            builder.Append(LlmApiErrors.UserMessage(error));
        }
        var transient = failures.Select(failure => failure.Error)
            .Where(error => error.Retryable && !LlmApiErrors.IsQuotaExhaustion(error)).ToList();
        return new LlmException(builder.ToString(), lastError?.StatusCode, retryable: transient.Count > 0, inner: lastError)
        {
            RetryAfter = transient.Select(error => error.RetryAfter).Max(),
            RetryAt = transient.Select(error => error.RetryAt).Max(),
            ContainsRateLimitFailure = failures.Any(failure => LlmApiErrors.IsRateLimitFailure(failure.Error)),
            ErrorCode = lastError?.ErrorCode,
            ErrorType = lastError?.ErrorType,
            ErrorParameter = lastError?.ErrorParameter,
        };
    }

    public async Task<(bool Success, string Detail, double LatencyMs)> TestModelAsync(
        ModelInfo model, CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var activeOpenCode = OpenCodeRouting.IsActive(model.Provider);
            var client = clientFactory.GetClient(OpenCodeRouting.ResolveKind(model.Provider, model.Model));
            var request = new LlmRequest
            {
                Provider = model.Provider,
                Model = model.Model,
                Messages = [ChatMessage.User("Reply with the single word: ok")],
                MaxTokens = activeOpenCode ? 128 : 16,
                ReasoningLevel = activeOpenCode ? ReasoningLevel.Auto : ReasoningLevel.Medium,
                Purpose = "provider-probe",
            };

            LlmCompletion? completion = null;
            await foreach (var evt in client.StreamAsync(request, ct).ConfigureAwait(false))
            {
                if (evt is not LlmCompleted done) continue;
                completion = done.Completion;
                if (activeOpenCode) break;
            }

            stopwatch.Stop();
            var text = completion?.Text;
            if (activeOpenCode && (completion?.CanCaptureContextUsage != true || string.IsNullOrWhiteSpace(text)))
                return (false, completion?.ErrorMessage ?? "The model returned no probe reply.", stopwatch.Elapsed.TotalMilliseconds);
            return (true, string.IsNullOrWhiteSpace(text) ? "(empty reply)" : text.Trim(), stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is LlmException or HttpRequestException or OperationCanceledException)
        {
            stopwatch.Stop();
            var detail = ex is LlmException error ? OpenCodeRouting.ClassifyError(model.Provider, error).Message : ex.Message;
            return (false, detail, stopwatch.Elapsed.TotalMilliseconds);
        }
    }

    public async Task<IReadOnlyList<string>> FetchModelsAsync(ProviderConfig provider, string? url = null, CancellationToken ct = default)
        => (await FetchModelDetailsAsync(provider, url, ct).ConfigureAwait(false)).Select(model => model.Id).ToList();

    public async Task<IReadOnlyList<ModelConfig>> FetchModelDetailsAsync(
        ProviderConfig provider,
        string? url = null,
        CancellationToken ct = default)
    {
        var endpoint = OpenCodeRouting.ResolveModelListEndpoint(provider, url);
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
            throw new LlmException($"Invalid model list URL: {endpoint}", retryable: false);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        // A cross-origin catalog does not inherit OpenCode credentials or request identity.
        if (OpenCodeRouting.CanSendCatalogHeaders(provider, uri))
            ApplyModelListHeaders(request, provider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(provider.TimeoutSeconds, 5, 120)));

        HttpResponseMessage response;
        try
        {
            response = await httpFactory.GetClient(provider)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LlmException($"Fetching models from {provider.Id} timed out.", retryable: false);
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException($"Cannot fetch models from {provider.Id}: {ex.Message}", retryable: false, inner: ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (OpenCodeRouting.IsActive(provider))
                    throw OpenCodeRouting.CreateError(provider, (int)response.StatusCode, body,
                        DeepSeekOptimizationPolicy.ExtractRetryAfter(response));
                var detail = body.Length > 240 ? body[..240] : body;
                throw new LlmException(
                    $"Model list request failed for {provider.Id} (HTTP {(int)response.StatusCode}): {detail}",
                    retryable: false);
            }

            JsonNode? root;
            try { root = JsonNode.Parse(body); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                throw new LlmException($"Model list response from {provider.Id} is not valid JSON.", retryable: false, inner: ex);
            }

            var array = root as JsonArray;
            if (array is null && root is JsonObject rootObject)
                array = rootObject["data"] as JsonArray ?? rootObject["models"] as JsonArray;
            if (array is null)
                throw new LlmException($"Model list response from {provider.Id} does not contain a model array.", retryable: false);

            var models = array.Select(node => ParseModelMetadata(provider, node)).Where(model => model is not null)
                .Select(model => model!).DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
                .OrderBy(model => model.Id, StringComparer.OrdinalIgnoreCase).ToList();
            if (models.Count == 0)
                throw new LlmException($"Model list response from {provider.Id} contains no model IDs.", retryable: false);
            return models;
        }
    }

    internal static ModelConfig? ParseModelMetadata(ProviderConfig provider, JsonNode? node)
    {
        var id = ModelId(node)?.Trim();
        if (string.IsNullOrEmpty(id)) return null;
        var obj = node as JsonObject;
        var openCode = OpenCodeRouting.IsActive(provider);
        if (openCode && OpenCodeRouting.ReadString(obj?["type"]) is { } type
            && !type.Equals("chat", StringComparison.OrdinalIgnoreCase)) return null;
        static int? Positive(params JsonNode?[] values)
        {
            foreach (var value in values)
                if (value is JsonValue number && number.TryGetValue<int>(out var n) && n > 0) return n;
            return null;
        }
        var model = new ModelConfig
        {
            Id = id, ContextWindowAuto = true, MaxOutputAuto = true,
            DetectedContextWindow = Positive(obj?["context_window"], obj?["context_length"], obj?["max_context_length"], (obj?["limit"] as JsonObject)?["context"]),
            DetectedMaxOutput = Positive(obj?["max_output_tokens"], obj?["max_completion_tokens"], obj?["max_output"], (obj?["limit"] as JsonObject)?["output"], (obj?["top_provider"] as JsonObject)?["max_completion_tokens"]),
        };
        model.CatalogCapabilities = openCode ? OpenCodeRouting.ParseCatalog(provider, obj)
            : ParseCapabilityMetadata(provider, model, obj);
        return model;
    }

    private static ModelCatalogCapabilities? ParseCapabilityMetadata(ProviderConfig provider, ModelConfig model, JsonObject? item)
    {
        if (item is null) return null;
        var capabilityMap = item["capabilities"] as JsonObject;
        var protocol = ModelCapabilityResolver.Protocol(provider);
        var declaredProtocol = (item["protocol"] as JsonValue)?.TryGetValue<string>(out var advertised) == true
            ? advertised : null;
        if (declaredProtocol is not null
            && !declaredProtocol.Equals(protocol, StringComparison.OrdinalIgnoreCase))
            return null;

        var protocolMap = item["protocol_capabilities"] as JsonObject ?? capabilityMap?["protocols"] as JsonObject;
        var specific = protocolMap?[protocol] as JsonObject;
        // DeepSeek's catalog uses wire protocol names rather than SeekClaw provider kinds.
        var deepSeekApi = item["api_capabilities"] as JsonObject;
        var endpoint = protocol == "anthropic" ? "anthropic_messages" : "openai_chat_completions";
        specific ??= deepSeekApi?[endpoint] as JsonObject;
        var reasoning = specific?["reasoning"] as JsonObject ?? capabilityMap?["reasoning"] as JsonObject
            ?? item["reasoning"] as JsonObject ?? capabilityMap?["thinking"] as JsonObject ?? item["effort"] as JsonObject;
        List<ReasoningLevel>? levels = null;
        foreach (var node in new[]
        {
            specific?["supported_reasoning_levels"], specific?["reasoning_effort"], reasoning?["supported_levels"],
            reasoning?["levels"], reasoning?["efforts"], capabilityMap?["supported_reasoning_levels"],
            item["supported_reasoning_levels"], capabilityMap?["reasoning_efforts"], item["reasoning_efforts"],
            item["supported_reasoning_efforts"], item["reasoning_effort"],
        })
        {
            if (node is not JsonArray values) continue;
            levels = values.Select(ReadReasoningLevel).OfType<ReasoningLevel>().Where(level => level.IsOrdinary()).ToList();
            break;
        }

        // DeepSeek's effort list enumerates enabled thinking only. Its two wire protocols
        // turn thinking off through a separate switch.
        if (levels is { Count: > 0 } && item["effort"] is JsonObject
            && ModelCapabilityResolver.UsesDeepSeekReasoningProtocol(model))
            levels.Add(ReasoningLevel.None);

        var defaultLevel = ReadReasoningLevel(specific?["default_reasoning_level"])
            ?? ReadReasoningLevel(specific?["default_reasoning_effort"])
            ?? ReadReasoningLevel(reasoning?["default"])
            ?? ReadReasoningLevel(reasoning?["default_level"])
            ?? ReadReasoningLevel(capabilityMap?["default_reasoning_level"])
            ?? ReadReasoningLevel(item["default_reasoning_level"])
            ?? ReadReasoningLevel(item["default_reasoning_effort"]);
        var hint = ReadBoolean(specific?["supports_reasoning"]) ?? ReadBoolean(reasoning?["supported"])
            ?? ReasoningSupportHint(item);
        var vision = ReadBoolean(specific?["supports_vision"]) ?? ReadBoolean(capabilityMap?["supports_vision"])
            ?? ReadBoolean(item["supports_vision"]);
        var modalities = item["input_modalities"] as JsonArray ?? (item["architecture"] as JsonObject)?["input_modalities"] as JsonArray;
        if (vision is null && modalities is { Count: > 0 })
            vision = modalities.OfType<JsonValue>().Any(value => value.TryGetValue<string>(out var modality)
                && string.Equals(modality, "image", StringComparison.OrdinalIgnoreCase));
        var visionStreaming = ReadBoolean(specific?["vision_streaming"]) ?? ReadBoolean(capabilityMap?["vision_streaming"])
            ?? ReadBoolean(item["vision_streaming"]);
        return levels is null && defaultLevel is null && hint is null && vision is null && visionStreaming is null
            ? null : new ModelCatalogCapabilities
        {
            Protocol = protocol,
            SupportedReasoningLevels = levels,
            DefaultReasoningLevel = defaultLevel is { } ordinary && ordinary.IsOrdinary() ? ordinary : null,
            SupportsReasoning = hint,
            ImageInputSupported = vision,
            VisionStreaming = visionStreaming,
        };
    }

    private static ReasoningLevel? ReadReasoningLevel(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<string>(out var name) && ReasoningLevelExtensions.TryParse(name, out var parsed)) return parsed;
        return value.TryGetValue<int>(out var number) && Enum.IsDefined((ReasoningLevel)number)
            ? (ReasoningLevel)number : null;
    }

    private static bool? ReadBoolean(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    /// <summary>
    /// Reads the reasoning signals a model catalogue may expose: OpenRouter lists it in
    /// supported_parameters, other gateways use explicit booleans or a capabilities object.
    /// </summary>
    private static bool? ReasoningSupportHint(JsonObject? obj)
    {
        if (obj is null) return null;

        if (ReadBoolean(obj["supports_reasoning"]) is { } explicitSupport) return explicitSupport;
        if (obj["capabilities"] is JsonObject capabilities)
        {
            if (ReadBoolean(capabilities["reasoning"]) is { } reasoning) return reasoning;
            if (ReadBoolean(capabilities["thinking"]) is { } thinking) return thinking;
            if (capabilities["thinking"] is JsonObject thinkingObject
                && ReadBoolean(thinkingObject["supported"]) is { } thinkingSupported)
                return thinkingSupported;
        }

        if ((ReadBoolean(obj["reasoning"]) ?? ReadBoolean(obj["thinking"])) is { } flag) return flag;
        if (obj["supported_parameters"] is JsonArray supported)
        {
            foreach (var item in supported.OfType<JsonValue>())
                if (item.TryGetValue<string>(out var name) && name is not null
                    && (name.Equals("reasoning", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("reasoning_effort", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("include_reasoning", StringComparison.OrdinalIgnoreCase)))
                    return true;
        }
        return null;
    }

    // ---------------------------------------------------------------- helpers

    private static void ApplyModelListHeaders(HttpRequestMessage request, ProviderConfig provider)
    {
        var key = provider.ResolveApiKey();
        if (!OpenCodeRouting.IsActive(provider) && provider.Kind.Equals("anthropic", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(key)) request.Headers.TryAddWithoutValidation("x-api-key", key);
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        }
        else if (!string.IsNullOrWhiteSpace(key))
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        }
        if (!string.IsNullOrWhiteSpace(provider.Organization))
            request.Headers.TryAddWithoutValidation("OpenAI-Organization", provider.Organization);
        ProviderRequestHeaders.Apply(request, provider, includeSession: false);
    }

    private static string? ModelId(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        if (node is not JsonObject model) return null;
        foreach (var key in new[] { "id", "name", "model" })
        {
            if (model[key] is JsonValue candidate && candidate.TryGetValue<string>(out var id))
                return id;
        }
        return null;
    }

    private void RecordUsage(ModelInfo model, LlmCompletion? completion, Stopwatch stopwatch, bool success,
        double? ttftMs, double? firstTextMs, double? firstToolMs, double? outputElapsedMs = null)
    {
        stopwatch.Stop();
        var usage = completion?.Usage ?? new TokenUsage(0, 0);
        var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;
        usageTracker.Record(new UsageEntry
        {
            Provider = model.Provider.Id,
            Model = model.Model.Id,
            InputTokens = usage.InputTokens,
            TotalInputTokens = usage.TotalInputTokens,
            CachedInputTokens = usage.CachedInputTokens,
            CacheCreationInputTokens = usage.CacheCreationInputTokens,
            OutputTokens = usage.OutputTokens,
            Cost = completion is not null ? ComputeCost(model.Model, usage) : 0,
            ElapsedMs = elapsedMs,
            TtftMs = ttftMs,
            FirstTextMs = firstTextMs,
            FirstToolMs = firstToolMs,
            OutputElapsedMs = outputElapsedMs,
            Success = success,
            ContextUsage = completion?.ContextUsage,
            RequestUsage = completion?.RequestUsage,
        });
    }

    public static decimal ComputeCost(ModelConfig model, TokenUsage usage) =>
        (model.InputPricePerMTok * usage.InputTokens + model.OutputPricePerMTok * usage.OutputTokens) / 1_000_000m;

    private static bool IsVisionStreamRejection(LlmException failure) =>
        failure.StatusCode is 400 or 422
        && failure.Message.Contains("stream", StringComparison.OrdinalIgnoreCase)
        && (failure.Message.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            || failure.Message.Contains("not supported", StringComparison.OrdinalIgnoreCase)
            || failure.Message.Contains("does not support", StringComparison.OrdinalIgnoreCase)
            || failure.Message.Contains("not allowed", StringComparison.OrdinalIgnoreCase)
            || failure.Message.Contains("must be false", StringComparison.OrdinalIgnoreCase));

    private static bool IsReasoningParameterRejection(LlmException failure)
    {
        if (failure.StatusCode is not (400 or 422)) return false;
        var message = failure.Message;
        return (message.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase)
                || message.Contains("thinking", StringComparison.OrdinalIgnoreCase)
                || message.Contains("output_config", StringComparison.OrdinalIgnoreCase)
                || message.Contains("budget_tokens", StringComparison.OrdinalIgnoreCase))
            && (message.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                || message.Contains("not supported", StringComparison.OrdinalIgnoreCase)
                || message.Contains("unknown", StringComparison.OrdinalIgnoreCase)
                || message.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)
                || message.Contains("not allowed", StringComparison.OrdinalIgnoreCase)
                || message.Contains("extra inputs", StringComparison.OrdinalIgnoreCase));
    }

    private TimeSpan BackoffDelay(int attempt, ModelInfo model)
    {
        if (configStore.Config.Routing.DeepSeekOptimizationEnabled
            && DeepSeekOptimizationPolicy.IsDeepSeek(model.Provider, model.Model))
        {
            var baseSeconds = Math.Min(0.5 * Math.Pow(2, attempt - 1), Math.Max(0.5, Retry.MaxDelaySeconds));
            var symmetricJitter = Random.Shared.NextDouble() * 0.2 + 0.9; // 0.9x - 1.1x (jitterRatio = 0.1)
            return TimeSpan.FromSeconds(Math.Min(baseSeconds * symmetricJitter, Math.Max(0.5, Retry.MaxDelaySeconds)));
        }

        var baseDelay = Retry.BaseDelaySeconds * Math.Pow(2, attempt - 1);
        var jitter = Random.Shared.NextDouble() * 0.5 + 0.75; // 0.75x – 1.25x
        return TimeSpan.FromSeconds(Math.Min(baseDelay * jitter, Retry.MaxDelaySeconds));
    }

    private static string Qualify(string modelRef, string? providerId) =>
        modelRef.Contains('/') || string.IsNullOrWhiteSpace(providerId) ? modelRef : $"{providerId}/{modelRef}";

}
