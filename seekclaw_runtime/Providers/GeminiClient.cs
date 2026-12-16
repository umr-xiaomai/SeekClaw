using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SeekClaw.Runtime.Providers;

/// <summary>Gemini GenerateContent streaming transport.</summary>
public sealed class GeminiClient(ILlmHttpFactory httpFactory) : ILlmClient
{
    private const string ReplayPrefix = "gemini-parts-v1:";
    // Google's documented placeholder for imported history without provider signatures.
    private const string ImportedCallSignature = "c2tpcF90aG91Z2h0X3NpZ25hdHVyZV92YWxpZGF0b3I=";
    private const string ApiKeyHeader = "x-goog-api-key";

    public string Kind => "gemini";

    public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var provider = request.Provider;
        using var message = new HttpRequestMessage(HttpMethod.Post, OpenCodeRouting.ResolveEndpoint(provider, request.Model))
        {
            Content = new StringContent(BuildBody(request).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        ProviderRequestHeaders.Apply(message, provider, request.SessionId, request.Purpose);
        ApplyAuthentication(message, request);
        if (request.SingleSend) message.Headers.ConnectionClose = true;
        // HttpClient only strips Authorization on redirect. Use the no-redirect client
        // for API-key headers on generic endpoints too.
        var noRedirect = request.SingleSend || (!OpenCodeRouting.IsActive(provider) && message.Headers.Contains(ApiKeyHeader));
        var http = noRedirect ? httpFactory.GetSingleSendClient(provider) : httpFactory.GetClient(provider);

        var timeout = TimeSpan.FromSeconds(Math.Max(1, provider.TimeoutSeconds));
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(timeout);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw Timeout(request, timeout, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException($"Cannot reach {provider.Id}: {ex.Message}", inner: ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            var retryAfter = DeepSeekOptimizationPolicy.ExtractRetryAfter(response);
            if (!response.IsSuccessStatusCode)
            {
                string body;
                try { body = await response.Content.ReadAsStringAsync(headerCts.Token).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    body = "Unable to read the error body.";
                }
                throw OpenCodeRouting.CreateError(provider, status, body, retryAfter);
            }

            var accumulator = new Accumulator(request);
            if (LlmApiErrors.IsJson(response.Content.Headers.ContentType?.MediaType))
            {
                string json;
                try { json = await response.Content.ReadAsStringAsync(headerCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw Timeout(request, timeout, ex);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    throw LlmTransportErrors.ReadingResponse(provider.Id, ex);
                }
                foreach (var evt in accumulator.Consume(ParseFrame(request, json, null, status, retryAfter))) yield return evt;
            }
            else
            {
                Stream body;
                try { body = await response.Content.ReadAsStreamAsync(headerCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw Timeout(request, timeout, ex);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    throw LlmTransportErrors.ReadingResponse(provider.Id, ex);
                }

                await using var events = SseReader.ReadAsync(body, timeout, ct).GetAsyncEnumerator(ct);
                var markVision = request.HasImages;
                while (true)
                {
                    bool hasNext;
                    try { hasNext = await events.MoveNextAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (!ct.IsCancellationRequested && ex is TimeoutException or OperationCanceledException)
                    {
                        throw Timeout(request, timeout, ex);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException)
                    {
                        throw LlmTransportErrors.ReadingResponse(provider.Id, ex);
                    }
                    if (!hasNext) break;
                    var frame = events.Current;
                    if (markVision)
                    {
                        markVision = false;
                        yield return new LlmVisionStreamStarted();
                    }
                    if (frame.Event != "error" && frame.Data.Trim() == "[DONE]") break;
                    foreach (var evt in accumulator.Consume(ParseFrame(request, frame.Data, frame.Event, status, retryAfter))) yield return evt;
                }
            }
            yield return new LlmCompleted(accumulator.Complete());
        }
    }

    private static LlmException Timeout(LlmRequest request, TimeSpan timeout, Exception cause) =>
        new($"Request to {request.Provider.Id} timed out after {timeout.TotalSeconds:0}s without activity.", 408, inner: cause);

    private static JsonObject ParseFrame(LlmRequest request, string data, string? eventName,
        int httpStatus, LlmRetryTiming retryAfter)
    {
        var provider = request.Provider;
        JsonNode? payload;
        try { payload = JsonNode.Parse(data); }
        catch (JsonException ex)
        {
            if (eventName == "error")
                throw LlmApiErrors.FromResponsePayload(provider, $"{provider.Id} stream error", null,
                    httpStatus, retryAfter: retryAfter, fallback: data);
            throw new LlmException($"{provider.Id} returned a malformed Gemini event.", inner: ex);
        }
        if (eventName == "error" || LlmApiErrors.IsErrorPayload(payload))
        {
            throw LlmApiErrors.FromResponsePayload(provider, $"{provider.Id} stream error", payload,
                httpStatus, retryAfter: retryAfter);
        }
        return payload as JsonObject ?? throw new LlmException($"{provider.Id} returned a malformed Gemini event.");
    }

    private static void ApplyAuthentication(HttpRequestMessage message, LlmRequest request)
    {
        var official = OpenCodeRouting.IsOfficial(request.Provider);
        var key = request.Provider.ResolveApiKey();
        if (official)
        {
            message.Headers.Remove(ApiKeyHeader);
            if (!string.IsNullOrWhiteSpace(key))
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ValidatedKey(key));
            else if (message.Headers.NonValidated.Contains("Authorization")
                && !string.Equals(message.Headers.Authorization?.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase))
                throw new LlmException("The official OpenCode Gemini route requires Bearer authentication.", retryable: false);
        }
        else if (!message.Headers.NonValidated.Contains("Authorization") && !message.Headers.Contains(ApiKeyHeader)
            && !string.IsNullOrWhiteSpace(key))
        {
            message.Headers.TryAddWithoutValidation(ApiKeyHeader, ValidatedKey(key));
        }
    }

    private static string ValidatedKey(string key) => ProviderRequestHeaders.Normalize(ApiKeyHeader, key).Value;

    internal static JsonObject BuildBody(LlmRequest request)
    {
        var modelId = WireModel(request);
        var contents = new JsonArray();
        var systemParts = new JsonArray();
        if (!string.IsNullOrEmpty(request.System)) systemParts.Add((JsonNode)TextPart(request.System));
        for (var index = 0; index < request.Messages.Count; index++)
        {
            var message = request.Messages[index];
            switch (message.Role)
            {
                case ChatRole.System:
                    if (!string.IsNullOrEmpty(message.Text)) systemParts.Add((JsonNode)TextPart(message.Text));
                    break;
                case ChatRole.User:
                    var userParts = new JsonArray();
                    if (!string.IsNullOrEmpty(message.Text)) userParts.Add((JsonNode)TextPart(message.Text));
                    if (message.Images is { } images)
                        foreach (var image in images) userParts.Add((JsonNode)ImagePart(image));
                    AddContent(contents, "user", userParts);
                    break;
                case ChatRole.Assistant:
                    var calls = message.ToolCalls ?? [];
                    var modelParts = ReplayParts(request, modelId, message, calls)
                        ?? ImportParts(modelId, message, calls);
                    AddContent(contents, "model", modelParts);
                    if (calls.Count == 0) break;

                    var results = new Dictionary<string, ChatMessage>(StringComparer.Ordinal);
                    while (index + 1 < request.Messages.Count && request.Messages[index + 1].Role == ChatRole.Tool)
                    {
                        var result = request.Messages[++index];
                        if (result.ToolCallId is { } id) results.TryAdd(id, result);
                    }
                    var resultParts = new JsonArray();
                    var wireCalls = modelParts.OfType<JsonObject>().Select(p => p["functionCall"])
                        .OfType<JsonObject>().ToArray();
                    for (var i = 0; i < calls.Count; i++)
                        if (results.TryGetValue(calls[i].Id, out var result))
                            resultParts.Add((JsonNode)ResultPart(result, wireCalls[i], modelId));
                    AddContent(contents, "user", resultParts);
                    break;
            }
        }

        var body = new JsonObject { ["contents"] = contents };
        if (systemParts.Count > 0) body["systemInstruction"] = new JsonObject { ["parts"] = systemParts };
        if (request.Tools.Count > 0)
        {
            var declarations = new JsonArray();
            foreach (var tool in request.Tools)
                declarations.Add((JsonNode)new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parametersJsonSchema"] = tool.Parameters.DeepClone(),
                });
            body["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = declarations });
        }

        var generation = new JsonObject();
        if (OpenCodeRouting.ClampMaxOutput(request.Provider, request.Model, request.MaxTokens) is > 0 and var outputLimit)
            generation["maxOutputTokens"] = outputLimit;
        if (OpenCodeRouting.AllowsTemperature(request) && request.Temperature is { } temperature)
            generation["temperature"] = temperature;
        if (ThinkingConfig(request, modelId) is { } thinking) generation["thinkingConfig"] = thinking;
        if (generation.Count > 0) body["generationConfig"] = generation;
        return body;
    }

    internal static bool HasWireReasoning(LlmRequest request) => ThinkingConfig(request, WireModel(request)) is not null;

    private static JsonObject? ThinkingConfig(LlmRequest request, string modelId)
    {
        if (request.ReasoningLevel is ReasoningLevel.Auto or ReasoningLevel.Ultra
            || ModelCapabilityResolver.WasReasoningRejected(request.Provider, request.Model)) return null;
        var capabilities = ModelCapabilityResolver.ResolveReasoning(request.Provider, request.Model);
        if (capabilities.Source is not ReasoningCapabilitySource.Unknown
            && !capabilities.OrdinaryLevels.Contains(request.ReasoningLevel)) return null;

        var id = modelId.ToLowerInvariant();
        if (id.StartsWith("gemini-2.5-", StringComparison.Ordinal))
        {
            var flash = id.StartsWith("gemini-2.5-flash", StringComparison.Ordinal);
            var lite = id.StartsWith("gemini-2.5-flash-lite", StringComparison.Ordinal);
            if (!flash && !id.StartsWith("gemini-2.5-pro", StringComparison.Ordinal)) return null;
            if (request.ReasoningLevel == ReasoningLevel.None)
                return flash ? new JsonObject { ["thinkingBudget"] = 0 } : null;
            var budget = request.ReasoningLevel switch
            {
                ReasoningLevel.Minimal => 512L,
                ReasoningLevel.Low => request.ThinkingBudgetTokens / 4L,
                ReasoningLevel.Medium => request.ThinkingBudgetTokens,
                ReasoningLevel.High => request.ThinkingBudgetTokens * 2L,
                _ => 0,
            };
            return request.EnableThinking && budget > 0 ? new JsonObject
            {
                ["thinkingBudget"] = Math.Clamp(budget, lite || !flash ? 512 : 1, flash ? 24_576 : 32_768),
                ["includeThoughts"] = true,
            } : null;
        }

        if (!request.EnableThinking) return null;
        var levels = id switch
        {
            "gemini-4-carbon" or "gemini-4-argon" or "gemini-3.8-flash" or "gemini-3.1-pro-preview"
                => new[] { ReasoningLevel.Low, ReasoningLevel.Medium, ReasoningLevel.High },
            "gemini-4-neon" or "gemini-4-hydrogen"
                => [ReasoningLevel.Low, ReasoningLevel.Medium, ReasoningLevel.High, ReasoningLevel.XHigh],
            "gemini-3.6-flash" or "gemini-3.5-flash-lite" or "gemini-3.1-flash-lite" or "gemini-3-flash-preview"
                or "gemini-robotics-er-2-preview"
                => [ReasoningLevel.Minimal, ReasoningLevel.Low, ReasoningLevel.Medium, ReasoningLevel.High],
            "gemini-3.1-flash-lite-image" => [ReasoningLevel.Minimal, ReasoningLevel.High],
            "gemini-3-pro-preview" => [ReasoningLevel.Low, ReasoningLevel.High],
            _ => [],
        };
        var level = levels.Contains(request.ReasoningLevel) ? request.ReasoningLevel.ToWireValue() : null;
        return level is null ? null : new JsonObject { ["thinkingLevel"] = level, ["includeThoughts"] = true };
    }

    private static string WireModel(LlmRequest request) =>
        OpenCodeRouting.ModelId(request.Provider, request.Model);

    private static bool IsModernGemini(string modelId) => modelId.StartsWith("gemini-3", StringComparison.OrdinalIgnoreCase)
        || modelId.StartsWith("gemini-4", StringComparison.OrdinalIgnoreCase);

    private static void AddContent(JsonArray contents, string role, JsonArray parts)
    {
        if (parts.Count > 0) contents.Add((JsonNode)new JsonObject { ["role"] = role, ["parts"] = parts });
    }

    private static JsonObject TextPart(string text) => new() { ["text"] = text };

    private static JsonObject ImagePart(ChatImageAttachment image) => new()
    {
        ["inlineData"] = new JsonObject { ["mimeType"] = image.MediaType, ["data"] = image.Data },
    };

    private static JsonArray ImportParts(string modelId, ChatMessage message, IReadOnlyList<ToolCallRequest> calls)
    {
        var parts = new JsonArray();
        var text = message.AssistantHistoryText();
        if (!string.IsNullOrEmpty(text)) parts.Add((JsonNode)TextPart(text));
        foreach (var call in calls)
        {
            var part = new JsonObject { ["functionCall"] = new JsonObject
            {
                ["name"] = call.Name,
                ["args"] = ReadObject(call.ArgumentsJson) ?? new JsonObject(),
            } };
            parts.Add((JsonNode)part);
        }
        SupplyMissingCallSignature(parts, modelId);
        return parts;
    }

    private static JsonObject ResultPart(ChatMessage result, JsonObject call, string modelId)
    {
        var payload = result.ToolSuccess && result.ToolStructuredContent is JsonObject structured
            ? (JsonObject)structured.DeepClone()
            : new JsonObject
            {
                [result.ToolSuccess ? "output" : "error"] = result.ToolSuccess
                    ? result.ToolStructuredContent?.DeepClone() ?? JsonValue.Create(result.Text)
                    : JsonValue.Create(result.Text),
            };
        var response = new JsonObject { ["name"] = String(call["name"]), ["response"] = payload };
        var id = String(call["id"]);
        if (!string.IsNullOrWhiteSpace(id)) response["id"] = id;
        if (IsModernGemini(modelId) && result.Images is { Count: > 0 } images)
            response["parts"] = new JsonArray(images.Select(ImagePart).ToArray<JsonNode?>());
        return new JsonObject { ["functionResponse"] = response };
    }

    private static JsonArray? ReplayParts(LlmRequest request, string modelId, ChatMessage message,
        IReadOnlyList<ToolCallRequest> calls)
    {
        if (message.ThinkingSignature is not { } signature || !signature.StartsWith(ReplayPrefix, StringComparison.Ordinal)
            || ReadObject(signature[ReplayPrefix.Length..]) is not { } envelope
            || String(envelope["provider"]) != request.Provider.Id || String(envelope["model"]) != modelId
            || envelope["parts"] is not JsonArray parts || envelope["callIds"] is not JsonArray ids
            || ids.Count != calls.Count || !ids.Select(String).SequenceEqual(calls.Select(c => c.Id))) return null;

        // History projections can change visible text or drop a tool. Replay only when the
        // stored parts still describe this message, so projection does not resurrect old content.
        var replayText = new StringBuilder();
        var index = 0;
        foreach (var node in parts)
        {
            if (node is not JsonObject part) return null;
            if (!Flag(part["thought"]) && String(part["text"]) is { } text) replayText.Append(text);
            if (part["functionCall"] is not JsonObject call) continue;
            if (index >= calls.Count || String(call["name"]) != calls[index].Name
                || !JsonNode.DeepEquals(call["args"] ?? new JsonObject(), ReadObject(calls[index].ArgumentsJson))) return null;
            index++;
        }
        if (index != calls.Count || replayText.ToString() != message.AssistantHistoryText()) return null;
        SupplyMissingCallSignature(parts, modelId);
        return (JsonArray)parts.DeepClone();
    }

    private static void SupplyMissingCallSignature(JsonArray parts, string modelId)
    {
        if (!IsModernGemini(modelId)) return;
        var firstCall = parts.OfType<JsonObject>().FirstOrDefault(part => part["functionCall"] is JsonObject);
        if (firstCall is not null && string.IsNullOrEmpty(String(firstCall["thoughtSignature"])))
            firstCall["thoughtSignature"] = ImportedCallSignature;
    }

    private static JsonObject? ReadObject(string json)
    {
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static string? String(JsonNode? node) => OpenCodeRouting.ReadString(node);
    private static bool Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
    private static long? Count(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var count) && count >= 0 ? count : null;

    private sealed class Accumulator(LlmRequest request)
    {
        private readonly List<ToolCallRequest> _calls = [];
        private readonly JsonArray _parts = [];
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _thinking = new();
        private readonly HashSet<string> _localIds = request.Messages.SelectMany(m => m.ToolCalls ?? [])
            .Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        private readonly HashSet<string> _wireIds = new(StringComparer.Ordinal);
        private string? _finish;
        private string? _finishMessage;
        private bool _hasSignature;
        private bool _malformedCall;
        private long? _input, _cached, _candidateTokens, _thoughtTokens;

        public IEnumerable<LlmStreamEvent> Consume(JsonObject frame)
        {
            if (frame["usageMetadata"] is JsonObject usage)
            {
                _input = Count(usage["promptTokenCount"]) ?? _input;
                _cached = Count(usage["cachedContentTokenCount"]) ?? _cached;
                _candidateTokens = Count(usage["candidatesTokenCount"]) ?? _candidateTokens;
                _thoughtTokens = Count(usage["thoughtsTokenCount"]) ?? _thoughtTokens;
            }
            if (frame["promptFeedback"] is JsonObject feedback && String(feedback["blockReason"]) is { Length: > 0 } block
                && block != "BLOCK_REASON_UNSPECIFIED")
            {
                _finish = "SAFETY";
                _finishMessage = String(feedback["blockReasonMessage"]) ?? $"Gemini blocked the prompt ({block}).";
            }

            if (frame["candidates"] is not JsonArray candidates) yield break;
            var candidate = candidates.OfType<JsonObject>().FirstOrDefault(c => (Count(c["index"]) ?? 0) == 0);
            if (candidate is null) yield break;
            if (String(candidate["finishReason"]) is { Length: > 0 } finish && finish != "FINISH_REASON_UNSPECIFIED")
            {
                _finish = finish;
                _finishMessage = String(candidate["finishMessage"]);
            }
            if (candidate["content"] is not JsonObject content || content["parts"] is not JsonArray parts) yield break;
            foreach (var part in parts.OfType<JsonObject>())
            {
                var signature = String(part["thoughtSignature"]);
                JsonObject? replayPart = null;
                LlmStreamEvent? evt = null;
                if (part["functionCall"] is { } callNode)
                {
                    if (callNode is not JsonObject function || String(function["name"]) is not { Length: > 0 } name || string.IsNullOrWhiteSpace(name)
                        || function["args"] is not (null or JsonObject) || function["partialArgs"] is not null
                        || Flag(function["willContinue"]) || Flag(part["thought"]))
                    {
                        _malformedCall = true;
                        continue;
                    }
                    var wireId = String(function["id"]);
                    if (string.IsNullOrWhiteSpace(wireId)) wireId = null;
                    if (wireId is not null && !_wireIds.Add(wireId))
                    {
                        _malformedCall = true;
                        continue;
                    }
                    var args = function["args"] ?? new JsonObject();
                    var localId = wireId;
                    if (localId is null || !_localIds.Add(localId))
                    {
                        var suffix = _calls.Count;
                        do { localId = $"gemini_call_{request.Messages.Count}_{suffix++}"; }
                        while (!_localIds.Add(localId));
                    }
                    _calls.Add(new(localId, name, args.ToJsonString()));
                    replayPart = (JsonObject)part.DeepClone();
                    evt = new LlmToolCallStarted(localId, name);
                }
                else if (String(part["text"]) is { } text)
                {
                    var thought = Flag(part["thought"]);
                    (thought ? _thinking : _text).Append(text);
                    if (text.Length > 0) evt = thought ? new LlmThinkingDelta(text) : new LlmTextDelta(text);
                    // Thought summaries without signatures need not be replayed.
                    if (!thought || signature is not null) replayPart = (JsonObject)part.DeepClone();
                }
                else if (signature is not null)
                {
                    replayPart = (JsonObject)part.DeepClone();
                }

                if (replayPart is not null)
                {
                    _hasSignature |= signature is not null;
                    _parts.Add((JsonNode)replayPart);
                }
                if (evt is not null) yield return evt;
            }
        }

        public LlmCompletion Complete()
        {
            if (_finish is null)
                throw new LlmException($"{request.Provider.Id} stream ended before a Gemini finish reason.");

            var finishReason = _finish switch
            {
                "STOP" when _malformedCall => "error",
                "STOP" => _calls.Count == 0 ? "stop" : "tool_calls",
                "MAX_TOKENS" => "length",
                "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" or "IMAGE_SAFETY"
                    or "IMAGE_PROHIBITED_CONTENT" or "IMAGE_RECITATION" or "MODEL_ARMOR" => "content_filter",
                _ => "error",
            };
            var accepted = finishReason is "stop" or "tool_calls";
            var output = _candidateTokens is null && _thoughtTokens is null ? (long?)null
                : (long)Math.Min((decimal)(_candidateTokens ?? 0) + (_thoughtTokens ?? 0), long.MaxValue);
            var replay = accepted && (_hasSignature || _calls.Count > 0) ? ReplayPrefix + new JsonObject
            {
                ["provider"] = request.Provider.Id,
                ["model"] = WireModel(request),
                ["parts"] = _parts,
                ["callIds"] = new JsonArray(_calls.Select(c => (JsonNode?)JsonValue.Create(c.Id)).ToArray()),
            }.ToJsonString() : null;
            return new LlmCompletion
            {
                Text = _text.ToString(),
                Thinking = _thinking.ToString(),
                ThinkingSignature = replay,
                ToolCalls = accepted ? _calls : [],
                FinishReason = finishReason,
                ErrorMessage = finishReason is "error" or "content_filter"
                    ? _finishMessage ?? (_malformedCall ? "Gemini returned a malformed function call." : $"Gemini stopped with {_finish}.") : null,
                Usage = new TokenUsage(_input ?? 0, output ?? 0)
                {
                    CachedInputTokens = _cached ?? 0,
                    Reported = new(_input, output, _cached, ReasoningTokens: _thoughtTokens),
                },
            };
        }
    }
}
