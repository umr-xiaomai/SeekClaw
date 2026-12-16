using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Tools;

namespace SeekClaw.Runtime.Providers;

/// <summary>OpenAI Responses API transport with client-managed conversation state.</summary>
public sealed class OpenAiResponsesClient(ILlmHttpFactory httpFactory) : ILlmClient
{
    private const string ReplayPrefix = "openai-responses:";
    private const string TurnReplayPrefix = ReplayPrefix + "turn:";

    internal static bool IsTurnReplay(string? signature) =>
        signature?.StartsWith(TurnReplayPrefix, StringComparison.Ordinal) == true;

    public string Kind => "openai-responses";

    public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var provider = request.Provider;
        var endpoint = OpenCodeRouting.ResolveEndpoint(provider, request.Model);
        var http = request.SingleSend ? httpFactory.GetSingleSendClient(provider) : httpFactory.GetClient(provider);
        var body = BuildBody(request, out var persistentTurn, out var renewed);
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (provider.ResolveApiKey() is { } key && !string.IsNullOrWhiteSpace(key))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
        if (!string.IsNullOrWhiteSpace(provider.Organization))
            message.Headers.TryAddWithoutValidation("OpenAI-Organization", provider.Organization);
        ProviderRequestHeaders.Apply(message, provider, request.SessionId, request.Purpose);
        if (request.SingleSend) message.Headers.ConnectionClose = true;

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
            throw RequestTimeout(provider.Id, $"{timeout.TotalSeconds:0}s", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException($"Cannot reach {provider.Id}: {ex.Message}", inner: ex);
        }

        using (response)
        {
            async Task<string> ReadBodyAsync()
            {
                try { return await response.Content.ReadAsStringAsync(headerCts.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    throw LlmTransportErrors.ReadingResponse(provider.Id, ex);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw RequestTimeout(provider.Id, $"{timeout.TotalSeconds:0}s", ex);
                }
            }

            var statusCode = (int)response.StatusCode;
            var retryAfter = DeepSeekOptimizationPolicy.ExtractRetryAfter(response);
            if (!response.IsSuccessStatusCode)
                throw OpenCodeRouting.CreateError(provider, statusCode, await ReadBodyAsync().ConfigureAwait(false), retryAfter);

            var state = new Accumulator(request, endpoint, persistentTurn, renewed);
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (LlmApiErrors.IsJson(mediaType) || (!request.StreamResponse
                && !string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)))
            {
                var payload = ParsePayload(await ReadBodyAsync().ConfigureAwait(false), request, null, statusCode, retryAfter);
                foreach (var evt in state.Consume(payload, null, statusCode, retryAfter, buffered: true))
                    yield return evt;
                if (state.IsTerminal) yield break;
                throw MissingCompletion(provider.Id);
            }

            Stream stream;
            try { stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                throw LlmTransportErrors.ReadingResponse(provider.Id, ex);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw RequestTimeout(provider.Id, $"{timeout.TotalSeconds:0}s", ex);
            }

            var markVisionProgress = request.HasImages;
            await using (stream)
            await using (var frames = SseReader.ReadAsync(stream, timeout, ct).GetAsyncEnumerator())
            {
                while (true)
                {
                    bool hasNext;
                    try { hasNext = await frames.MoveNextAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
                    {
                        throw LlmTransportErrors.ReadingResponse(provider.Id, ex);
                    }
                    catch (Exception ex) when (ex is TimeoutException
                        || (ex is OperationCanceledException && !ct.IsCancellationRequested))
                    {
                        throw RequestTimeout(provider.Id, $"{timeout.TotalSeconds:0}s idle without activity", ex);
                    }
                    if (!hasNext) break;

                    if (markVisionProgress)
                    {
                        markVisionProgress = false;
                        yield return new LlmVisionStreamStarted();
                    }
                    var frame = frames.Current;
                    if (frame.Data.Trim() == "[DONE]") break;
                    foreach (var evt in state.Consume(ParsePayload(frame.Data, request, frame.Event, statusCode, retryAfter), frame.Event, statusCode, retryAfter))
                        yield return evt;
                    if (state.IsTerminal) yield break;
                }
            }

            throw MissingCompletion(provider.Id);
        }
    }

    internal static JsonObject BuildBody(LlmRequest request) => BuildBody(request, out _, out _);

    // Compatible gateways may serve the same model ID without the hosted clock or timing items.
    internal static bool UsesPersistentReasoning(LlmRequest request) =>
        request is { ReasoningLevel: ReasoningLevel.Ultra, UltraClock: not null, Purpose: null }
        && ModelCapabilityResolver.SupportsPersistentReasoning(request.Model)
        && OpenCodeRouting.ResolveEndpoint(request.Provider, request.Model) == "https://api.openai.com/v1/responses"
        && ReasoningLevelAdapter.OpenAiEffort(request) is not (null or "none");

    internal static bool IsPersistentRejection(LlmRequest request, LlmException failure)
    {
        if (failure.StatusCode is not (400 or 422) || !UsesPersistentReasoning(request)) return false;
        var detail = $"{failure.ErrorParameter} {failure.Message}";
        if (!detail.Contains("reasoning.experimental", StringComparison.OrdinalIgnoreCase)
            && !detail.Contains("persistent", StringComparison.OrdinalIgnoreCase)
            && !detail.Contains("configuration_update", StringComparison.OrdinalIgnoreCase)
            && !detail.Contains("clock", StringComparison.OrdinalIgnoreCase)) return false;
        return failure.ErrorCode is "unsupported_parameter" or "unknown_parameter" or "unsupported_value"
            || detail.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("not supported", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("does not support", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("not available", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("not enabled", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("unknown", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("unrecognized", StringComparison.OrdinalIgnoreCase);
    }

    private static JsonObject PersistentReasoning() => new()
    {
        ["experimental"] = new JsonObject { ["persistent"] = new JsonObject { ["deadline"] = "24h" } },
    };

    private static JsonObject Renewal() => new()
    {
        ["type"] = "configuration_update", ["reasoning"] = PersistentReasoning(),
    };

    private static JsonObject BuildBody(LlmRequest request, out string? persistentTurn, out bool renewed)
    {
        var provider = request.Provider;
        var model = request.Model;
        var modelId = OpenCodeRouting.ModelId(provider, model);
        persistentTurn = UsesPersistentReasoning(request) ? request.UltraClock?.TurnId : null;
        renewed = false;
        var input = new JsonArray();
        foreach (var message in request.Messages)
        {
            switch (message.Role)
            {
                case ChatRole.System:
                    input.Add((JsonNode)Message("system", JsonValue.Create(message.Text)!));
                    break;
                case ChatRole.User:
                    input.Add((JsonNode)Message("user", message.Images is { Count: > 0 } userImages
                        ? ImageContent(message.Text, userImages) : JsonValue.Create(message.Text)!));
                    break;
                case ChatRole.Assistant:
                    var interrupted = message.FinishReason is "error" or "cancelled";
                    if (!interrupted && ReadReplay(request, message.ThinkingSignature, persistentTurn) is { } items)
                    {
                        foreach (var item in items) input.Add(item?.DeepClone());
                        // A persistent replay already contains the original messages and function calls in order.
                        if (IsTurnReplay(message.ThinkingSignature)) break;
                    }
                    var text = message.AssistantHistoryText();
                    if (text.Length > 0)
                        input.Add((JsonNode)Message("assistant", JsonValue.Create(text)!));
                    if (!interrupted && message.ToolCalls is { Count: > 0 } calls)
                    {
                        foreach (var call in calls)
                            input.Add((JsonNode)new JsonObject
                            {
                                ["type"] = "function_call", ["call_id"] = call.Id,
                                ["name"] = call.Name, ["arguments"] = ToolArguments.Sanitize(call.ArgumentsJson),
                            });
                    }
                    break;
                case ChatRole.Tool:
                    input.Add((JsonNode)new JsonObject
                    {
                        ["type"] = "function_call_output", ["call_id"] = message.ToolCallId,
                        ["output"] = message.Images is { Count: > 0 } toolImages
                            ? ImageContent(message.Text, toolImages) : JsonValue.Create(message.Text),
                    });
                    break;
            }
        }

        var body = new JsonObject
        {
            ["model"] = modelId,
            ["input"] = input,
            ["stream"] = request.StreamResponse,
            ["store"] = false,
        };
        if (!string.IsNullOrEmpty(request.System)) body["instructions"] = request.System;
        if (OpenCodeRouting.ClampMaxOutput(provider, model, request.MaxTokens) is { } maxTokens)
            body["max_output_tokens"] = maxTokens;

        var effort = ReasoningLevelAdapter.OpenAiEffort(request);
        if (persistentTurn is not null && request.UltraClock is { } clock)
        {
            body["reasoning"] = PersistentReasoning();
            var lastDeadline = input.LastOrDefault(item => Text(item?["type"]) is "reasoning_deadline" or "configuration_update");
            if (clock.Renew
                || (DateTimeOffset.TryParse(Text(lastDeadline?["deadline"]), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var cutoff) && cutoff - clock.Now <= TimeSpan.FromHours(12)))
            {
                input.Add((JsonNode)Renewal());
                renewed = true;
            }
        }
        else if (effort is not null)
        {
            var reasoning = new JsonObject { ["effort"] = effort };
            if (effort != "none") reasoning["summary"] = "auto";
            body["reasoning"] = reasoning;
        }
        if (effort != "none" && ModelCapabilityResolver.ResolveReasoning(provider, model).OrdinaryLevels
            .Any(level => level != ReasoningLevel.None))
            body["include"] = new JsonArray("reasoning.encrypted_content");
        if (request.Temperature is { } temperature && OpenCodeRouting.AllowsTemperature(request)
            && ModelCapabilityResolver.AllowsOpenAiTemperature(model, effort))
            body["temperature"] = temperature;

        if (persistentTurn is not null || (model.Capabilities.ToolCalling && request.Tools.Count > 0))
        {
            var tools = new JsonArray();
            if (persistentTurn is not null) tools.Add((JsonNode)new JsonObject { ["type"] = "clock" });
            foreach (var tool in model.Capabilities.ToolCalling ? request.Tools : [])
                tools.Add((JsonNode)new JsonObject
                {
                    ["type"] = "function", ["name"] = tool.Name, ["description"] = tool.Description,
                    ["parameters"] = tool.Parameters.DeepClone(), ["strict"] = false,
                });
            body["tools"] = tools;
        }
        return body;
    }

    private static JsonObject Message(string role, JsonNode content) => new()
    {
        ["type"] = "message", ["role"] = role, ["content"] = content,
    };

    private static JsonArray ImageContent(string text, IReadOnlyList<ChatImageAttachment> images)
    {
        var parts = new JsonArray();
        if (text.Length > 0) parts.Add((JsonNode)new JsonObject { ["type"] = "input_text", ["text"] = text });
        foreach (var image in images)
            parts.Add((JsonNode)new JsonObject
            {
                ["type"] = "input_image", ["image_url"] = $"data:{image.MediaType};base64,{image.Data}", ["detail"] = "auto",
            });
        return parts;
    }

    internal static bool MatchesTurn(LlmRequest request, string? signature) =>
        IsTurnReplay(signature) && UsesPersistentReasoning(request)
        && signature!.StartsWith(TurnReplayPrefix + request.UltraClock!.Value.TurnId + ":", StringComparison.Ordinal);

    private static JsonArray? ReadReplay(LlmRequest request, string? signature, string? persistentTurn)
    {
        if (signature?.StartsWith(ReplayPrefix, StringComparison.Ordinal) != true) return null;
        var prefix = ReplayPrefix;
        if (IsTurnReplay(signature))
        {
            if (persistentTurn is null) return null;
            prefix = TurnReplayPrefix + persistentTurn + ":";
            if (!signature.StartsWith(prefix, StringComparison.Ordinal)) return null;
        }
        try
        {
            if (JsonNode.Parse(signature[prefix.Length..]) is JsonObject replay
                && Text(replay["provider"]) == request.Provider.Id
                && Text(replay["model"]) == OpenCodeRouting.ModelId(request.Provider, request.Model)
                && Text(replay["endpoint"]) == EndpointKey(OpenCodeRouting.ResolveEndpoint(request.Provider, request.Model)))
                return replay["items"] as JsonArray;
        }
        catch (JsonException) { }
        return null;
    }

    private static string EndpointKey(string endpoint) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));

    private static JsonObject ParsePayload(string data, LlmRequest request, string? eventName, int statusCode,
        LlmRetryTiming retryAfter)
    {
        try
        {
            if (JsonNode.Parse(data) is JsonObject payload) return payload;
        }
        catch (JsonException ex)
        {
            if (eventName == "error") throw ResponseError(request, null, statusCode, true, retryAfter, fallback: data);
            throw new LlmException($"{request.Provider.Id} returned a malformed Responses event.", retryable: true, inner: ex);
        }
        if (eventName == "error") throw ResponseError(request, null, statusCode, true, retryAfter, fallback: data);
        throw new LlmException($"{request.Provider.Id} returned an invalid Responses event.", retryable: true);
    }

    private static LlmException ResponseError(LlmRequest request, JsonObject? payload, int statusCode,
        bool retryable, LlmRetryTiming retryAfter, string? fallback = null)
    {
        var provider = request.Provider;
        var prefix = $"{provider.Id} Responses error";
        return OpenCodeRouting.IsActive(provider)
            ? LlmApiErrors.FromResponsePayload(provider, prefix, payload, statusCode, retryable, retryAfter, fallback)
            : LlmApiErrors.FromPayload(prefix, payload, statusCode, retryable, retryAfter, fallback);
    }

    private static LlmException MissingCompletion(string providerId) => new(
        $"{providerId} Responses stream ended before a terminal response event.", retryable: true);

    private static LlmException RequestTimeout(string providerId, string duration, Exception inner) =>
        new($"Request to {providerId} timed out after {duration}.", statusCode: 408, retryable: true, inner: inner);

    private static string? Text(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
    private static long? Count(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<long>(out var count) ? count : null;

    private sealed class Accumulator(LlmRequest request, string endpoint, string? persistentTurn, bool renewed)
    {
        private readonly SortedDictionary<int, OutputItem> _items = new();
        private readonly Dictionary<string, OutputItem> _itemsById = new(StringComparer.Ordinal);
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _thinking = new();
        private string ProviderId => request.Provider.Id;
        public bool IsTerminal { get; private set; }

        public IEnumerable<LlmStreamEvent> Consume(JsonObject payload, string? eventName, int statusCode,
            LlmRetryTiming retryAfter, bool buffered = false)
        {
            var type = buffered ? null : Text(payload["type"]) ?? eventName;
            var response = buffered ? payload : payload["response"] as JsonObject;
            var status = Text(response?["status"]);
            if (eventName == "error" || LlmApiErrors.IsErrorPayload(payload)
                || type == "response.failed" || status == "failed" || response?["error"] is not null)
            {
                var error = response?["error"] is not null ? response : payload;
                var details = (error?["error"] as JsonObject) ?? error;
                var code = Text(details?["code"]);
                var errorType = Text(details?["type"]);
                static bool IsPermanent(string? value) => value is "invalid_request_error" or "invalid_prompt"
                    or "invalid_api_key" or "authentication_error" or "permission_denied" or "insufficient_quota"
                    or "model_not_found" or "unsupported_parameter" or "context_length_exceeded";
                throw ResponseError(request, error, statusCode, !IsPermanent(code) && !IsPermanent(errorType), retryAfter);
            }

            var terminalStatus = status ?? type switch
            {
                "response.completed" => "completed",
                "response.incomplete" => "incomplete",
                "response.cancelled" => "cancelled",
                _ => null,
            };
            if (terminalStatus is "completed" or "incomplete" or "cancelled")
            {
                var finish = terminalStatus switch
                {
                    "completed" => "stop",
                    "cancelled" => "cancelled",
                    _ => Text((response?["incomplete_details"] as JsonObject)?["reason"]) switch
                    {
                        "max_output_tokens" => "length",
                        "content_filter" => "content_filter",
                        "reasoning_deadline_exceeded" when persistentTurn is not null => "reasoning_deadline_exceeded",
                        _ => "incomplete",
                    },
                };
                if (response?["output"] is JsonArray output)
                    for (var index = 0; index < output.Count; index++)
                        if (output[index] is JsonObject item)
                            foreach (var evt in ApplyItem(GetItem(index, Text(item["id"])), item)) yield return evt;
                IsTerminal = true;
                yield return new LlmCompleted(Complete(finish, response?["usage"] as JsonObject));
                yield break;
            }

            if (type is not ("response.output_item.added" or "response.output_item.done"
                or "response.function_call_arguments.delta" or "response.function_call_arguments.done"
                or "response.output_text.delta" or "response.output_text.done"
                or "response.refusal.delta" or "response.refusal.done"
                or "response.reasoning_text.delta" or "response.reasoning_text.done"
                or "response.reasoning_summary_text.delta" or "response.reasoning_summary_text.done")) yield break;

            var itemPayload = payload["item"] as JsonObject;
            var itemId = Text(payload["item_id"]) ?? Text(itemPayload?["id"]);
            var itemIndex = Count(payload["output_index"]);
            var slot = GetItem(itemIndex is >= 0 and <= int.MaxValue ? (int)itemIndex.Value : null, itemId);
            switch (type)
            {
                case "response.output_item.added":
                case "response.output_item.done":
                    if (itemPayload is not null)
                        foreach (var itemEvent in ApplyItem(slot, itemPayload, type == "response.output_item.done")) yield return itemEvent;
                    break;
                case "response.function_call_arguments.delta":
                    slot.IsFunctionCall = true;
                    slot.Arguments.Append(Text(payload["delta"]));
                    break;
                case "response.function_call_arguments.done":
                    slot.IsFunctionCall = true;
                    SetArguments(slot, Text(payload["arguments"]));
                    slot.Name ??= Text(payload["name"]);
                    if (Announce(slot) is { } announced) yield return announced;
                    break;
                default:
                    var (kind, partIndex, finalKey) = type switch
                    {
                        "response.reasoning_summary_text.delta" or "response.reasoning_summary_text.done"
                            => ("summary_text", "summary_index", "text"),
                        "response.reasoning_text.delta" or "response.reasoning_text.done"
                            => ("reasoning_text", "content_index", "text"),
                        "response.refusal.delta" or "response.refusal.done" => ("refusal", "content_index", "refusal"),
                        _ => ("output_text", "content_index", "text"),
                    };
                    var done = type.EndsWith(".done", StringComparison.Ordinal);
                    if (ApplyText(slot, kind, Count(payload[partIndex]) ?? 0, Text(payload[done ? finalKey : "delta"]), done) is { } evt)
                        yield return evt;
                    break;
            }
        }

        private OutputItem GetItem(int? index, string? id)
        {
            if (id is not null && _itemsById.TryGetValue(id, out var knownItem)) return knownItem;
            var key = index ?? (id is null ? 0 : _items.Count == 0 ? 0 : _items.Keys.Last() + 1);
            if (!_items.TryGetValue(key, out var slot)) _items[key] = slot = new();
            if (id is not null) _itemsById[id] = slot;
            return slot;
        }

        private IEnumerable<LlmStreamEvent> ApplyItem(OutputItem slot, JsonObject item, bool final = true)
        {
            if (persistentTurn is not null)
            {
                if (final) slot.PersistentItem = item;
                slot.Phase ??= Text(item["phase"]);
            }
            switch (Text(item["type"]))
            {
                case "function_call":
                    slot.IsFunctionCall = true;
                    if (final) slot.Status = Text(item["status"]);
                    slot.CallId ??= Text(item["call_id"]);
                    slot.Name ??= Text(item["name"]);
                    var args = Text(item["arguments"]);
                    if (final || slot.Arguments.Length == 0) SetArguments(slot, args);
                    if (Announce(slot) is { } announced) yield return announced;
                    break;
                case "message":
                case "reasoning":
                    foreach (var group in new[] { "content", "summary" })
                    {
                        if (item[group] is not JsonArray parts) continue;
                        for (var index = 0; index < parts.Count; index++)
                        {
                            if (parts[index] is not JsonObject part || Text(part["type"]) is not { } kind) continue;
                            if (ApplyText(slot, kind, index, Text(part[kind == "refusal" ? "refusal" : "text"]), snapshot: true) is { } evt)
                                yield return evt;
                        }
                    }
                    if (persistentTurn is null && final && Text(item["type"]) == "reasoning" && Text(item["id"]) is { Length: > 0 } id
                        && Text(item["encrypted_content"]) is { Length: > 0 } encrypted)
                        slot.Reasoning = new JsonObject
                        {
                            ["type"] = "reasoning", ["id"] = id, ["encrypted_content"] = encrypted,
                            ["summary"] = item["summary"]?.DeepClone() ?? new JsonArray(),
                        };
                    break;
            }
        }

        private LlmStreamEvent? ApplyText(OutputItem slot, string kind, long index, string? text, bool snapshot)
        {
            if (string.IsNullOrEmpty(text) || kind is not ("summary_text" or "reasoning_text" or "output_text" or "refusal")) return null;
            var key = (kind, index);
            if (!slot.Parts.TryGetValue(key, out var part)) slot.Parts[key] = part = new();
            if (snapshot && part.Length > 0)
            {
                // Done frames repeat the emitted prefix. Only emit any missing suffix.
                if (!text.StartsWith(part.ToString(), StringComparison.Ordinal)) return null;
                text = text[part.Length..];
            }
            if (text.Length == 0) return null;
            part.Append(text);
            if (kind is "summary_text" or "reasoning_text")
            {
                _thinking.Append(text);
                return new LlmThinkingDelta(text);
            }
            _text.Append(text);
            return new LlmTextDelta(text);
        }

        private static void SetArguments(OutputItem slot, string? args)
        {
            if (!string.IsNullOrEmpty(args)) slot.Arguments.Clear().Append(args);
        }

        private static LlmToolCallStarted? Announce(OutputItem slot)
        {
            if (slot.Announced || string.IsNullOrWhiteSpace(slot.CallId) || string.IsNullOrWhiteSpace(slot.Name)) return null;
            slot.Announced = true;
            return new LlmToolCallStarted(slot.CallId, slot.Name);
        }

        private LlmCompletion Complete(string finish, JsonObject? usage)
        {
            var calls = new List<ToolCallRequest>();
            var replay = new JsonArray();
            var persistentReplay = persistentTurn is not null && finish is "stop" or "reasoning_deadline_exceeded" or "length";
            if (persistentReplay && renewed) replay.Add((JsonNode)Renewal());
            var callIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var slot in _items.Values)
            {
                if (slot.IsFunctionCall)
                {
                    if (finish != "stop") continue;
                    if (!slot.Announced || slot.Arguments.Length == 0 || slot.Status is "incomplete" or "in_progress")
                        throw new LlmException($"{ProviderId} Responses returned an unfinished function call in a completed response.", retryable: true);
                    if (!callIds.Add(slot.CallId!))
                        throw new LlmException($"{ProviderId} Responses returned a duplicate function call ID.", retryable: true);
                    calls.Add(new ToolCallRequest(slot.CallId!, slot.Name!, slot.Arguments.ToString()));
                }
                if (persistentReplay && slot.ReplayItem() is { } item) replay.Add(item);
                else if (finish == "stop" && slot.Reasoning is not null) replay.Add((JsonNode)slot.Reasoning);
            }

            var reported = new ReportedTokenUsage(
                TotalInputTokens: Count(usage?["input_tokens"]),
                OutputTokens: Count(usage?["output_tokens"]),
                CachedInputTokens: Count((usage?["input_tokens_details"] as JsonObject)?["cached_tokens"]),
                ReasoningTokens: Count((usage?["output_tokens_details"] as JsonObject)?["reasoning_tokens"]));
            var envelope = new JsonObject
            {
                ["provider"] = ProviderId, ["model"] = OpenCodeRouting.ModelId(request.Provider, request.Model),
                ["endpoint"] = EndpointKey(endpoint), ["items"] = replay,
            };
            var prefix = persistentTurn is null ? ReplayPrefix : TurnReplayPrefix + persistentTurn + ":";
            return new LlmCompletion
            {
                Text = _text.ToString(),
                Thinking = _thinking.ToString(),
                ThinkingSignature = replay.Count == 0 ? null : prefix + envelope.ToJsonString(),
                ToolCalls = calls,
                FinishReason = calls.Count > 0 ? "tool_calls" : finish,
                Usage = new TokenUsage(reported.TotalInputTokens ?? 0, reported.OutputTokens ?? 0)
                {
                    CachedInputTokens = reported.CachedInputTokens ?? 0,
                    Reported = reported,
                },
            };
        }
    }

    private sealed class OutputItem
    {
        public bool IsFunctionCall { get; set; }
        public string? Status { get; set; }
        public string? CallId { get; set; }
        public string? Name { get; set; }
        public bool Announced { get; set; }
        public JsonObject? Reasoning { get; set; }
        public JsonObject? PersistentItem { get; set; }
        public string? Phase { get; set; }
        public StringBuilder Arguments { get; } = new();
        public Dictionary<(string Kind, long Index), StringBuilder> Parts { get; } = new();

        public JsonNode? ReplayItem()
        {
            // A terminal frame can omit the output snapshot after streaming individual parts.
            if (IsFunctionCall)
            {
                var call = PersistentItem?.DeepClone() ?? new JsonObject { ["type"] = "function_call" };
                call["call_id"] = CallId;
                call["name"] = Name;
                call["arguments"] = Arguments.ToString();
                return call;
            }
            if (PersistentItem is not null) return PersistentItem.DeepClone();
            var text = string.Concat(Parts.Where(part => part.Key.Kind is "output_text" or "refusal")
                .OrderBy(part => part.Key.Index).Select(part => part.Value.ToString()));
            if (text.Length == 0) return null;
            var message = Message("assistant", JsonValue.Create(text)!);
            if (Phase is not null) message["phase"] = Phase;
            return message;
        }
    }
}
