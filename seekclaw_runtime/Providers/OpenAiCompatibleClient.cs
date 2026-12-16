using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Tools;

namespace SeekClaw.Runtime.Providers;

/// <summary>
/// Chat Completions client for every OpenAI-compatible API
/// (OpenAI, OpenRouter, Azure OpenAI, Ollama, LM Studio, DeepSeek…).
/// </summary>
public sealed class OpenAiCompatibleClient(ILlmHttpFactory httpFactory) : ILlmClient
{
    public string Kind => "openai";

    public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var http = request.SingleSend ? httpFactory.GetSingleSendClient(request.Provider) : httpFactory.GetClient(request.Provider);
        var url = OpenCodeRouting.IsActive(request.Provider)
            ? OpenCodeRouting.ResolveEndpoint(request.Provider, request.Model)
            : LlmUrl.Join(request.Provider.BaseUrl, "chat/completions");
        var hasImages = request.HasImages;

        using var message = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(BuildBody(request).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        ApplyHeaders(message, request);
        if (request.SingleSend) message.Headers.ConnectionClose = true;

        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, request.Provider.TimeoutSeconds)));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LlmException(
                $"Request to {request.Provider.Id} timed out after {request.Provider.TimeoutSeconds}s.",
                statusCode: 408,
                retryable: true);
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException($"Cannot reach {request.Provider.Id}: {ex.Message}", inner: ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw await ApiError(response, request.Provider, headerCts.Token).ConfigureAwait(false);

            // A few compatible gateways ignore stream=false and still return SSE. In that
            // case use the normal streaming parser instead of waiting for the event stream
            // to close and then trying to parse the whole payload as JSON.
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            var isEventStream = string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
            if (!isEventStream && (hasImages || LlmApiErrors.IsJson(mediaType)))
            {
                string body;
                try { body = await response.Content.ReadAsStringAsync(headerCts.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    throw LlmTransportErrors.ReadingResponse(request.Provider.Id, ex);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new LlmException(
                        $"Request to {request.Provider.Id} timed out after {request.Provider.TimeoutSeconds}s.",
                        statusCode: 408,
                        retryable: true);
                }
                JsonNode? node;
                try { node = JsonNode.Parse(body); }
                catch (JsonException ex)
                {
                    throw new LlmException($"{request.Provider.Id} returned an invalid non-streaming response.", inner: ex);
                }

                var completion = DeepSeekOptimizationPolicy.ValidateCompletion(
                    ParseCompletion(node, request.Provider.Id, request, (int)response.StatusCode, DeepSeekOptimizationPolicy.ExtractRetryAfter(response)), request);
                if (completion.Thinking.Length > 0) yield return new LlmThinkingDelta(completion.Thinking);
                foreach (var call in completion.ToolCalls)
                    yield return new LlmToolCallStarted(call.Id, call.Name);
                if (completion.Text.Length > 0) yield return new LlmTextDelta(completion.Text);
                yield return new LlmCompleted(completion);
                yield break;
            }

            var idleTimeout = DeepSeekOptimizationPolicy.Applies(request)
                ? DeepSeekOptimizationPolicy.GetStreamIdleTimeout(request.Provider)
                : TimeSpan.FromSeconds(Math.Max(1, request.Provider.TimeoutSeconds));

            var acc = new Accumulator();
            var sawTerminalFrame = false;
            Stream stream;
            try { stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                throw LlmTransportErrors.ReadingResponse(request.Provider.Id, ex);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new LlmException(
                    $"Request to {request.Provider.Id} timed out after {request.Provider.TimeoutSeconds}s.",
                    statusCode: 408,
                    retryable: true);
            }

            var markVisionProgress = hasImages;
            await using (stream)
            await using (var events = SseReader.ReadAsync(stream, idleTimeout, ct).GetAsyncEnumerator())
            {
                while (true)
                {
                    bool hasNext;
                    try { hasNext = await events.MoveNextAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (sawTerminalFrame && (ex is HttpRequestException or HttpIOException))
                    {
                        // finish_reason already commits the model output. A connection
                        // closing before optional usage/[DONE] must not replay that output.
                        break;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
                    {
                        throw LlmTransportErrors.ReadingResponse(request.Provider.Id, ex);
                    }
                    catch (TimeoutException ex)
                    {
                        throw new LlmException(
                            $"Request to {request.Provider.Id} timed out after {idleTimeout.TotalSeconds:0}s idle without activity.",
                            statusCode: 408,
                            retryable: true,
                            inner: ex);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new LlmException(
                            $"Request to {request.Provider.Id} timed out after {idleTimeout.TotalSeconds:0}s idle without activity.",
                            statusCode: 408,
                            retryable: true);
                    }
                    if (!hasNext) break;

                    if (markVisionProgress)
                    {
                        markVisionProgress = false;
                        yield return new LlmVisionStreamStarted();
                    }
                    var sse = events.Current;
                    if (sse.Data == "[DONE]")
                    {
                        sawTerminalFrame = true;
                        break;
                    }

                    JsonNode? node;
                    try { node = JsonNode.Parse(sse.Data); }
                    catch (JsonException ex)
                    {
                        if (sse.Event == "error" && OpenCodeRouting.IsActive(request.Provider))
                            throw LlmApiErrors.FromResponsePayload(request.Provider, $"{request.Provider.Id} stream error", null,
                                (int)response.StatusCode, retryable: true, retryAfter: DeepSeekOptimizationPolicy.ExtractRetryAfter(response),
                                fallback: sse.Data);
                        throw new LlmException(
                            $"{request.Provider.Id} returned a malformed streaming event.",
                            retryable: true,
                            inner: ex);
                    }

                    if (sse.Event == "error" || LlmApiErrors.IsErrorPayload(node))
                        throw LlmApiErrors.FromResponsePayload(request.Provider, $"{request.Provider.Id} stream error",
                            node, (int)response.StatusCode, retryable: true, retryAfter: DeepSeekOptimizationPolicy.ExtractRetryAfter(response));
                    foreach (var evt in acc.Consume(node)) yield return evt;
                    if (acc.SawFinishReason) sawTerminalFrame = true;
                }
            }

            if (!sawTerminalFrame)
            {
                throw new LlmException(
                    $"{request.Provider.Id} stream ended before a completion frame ([DONE] or finish_reason).",
                    retryable: true);
            }

            yield return new LlmCompleted(DeepSeekOptimizationPolicy.ValidateCompletion(acc.Build(request), request));
        }
    }

    internal static LlmCompletion ParseCompletion(JsonNode? root, string providerId, LlmRequest? request = null, int? status = null, LlmRetryTiming retryAfter = default)
    {
        // Some gateways answer with a JSON array or scalar (e.g. a raw error body); the
        // indexer below would otherwise throw "The node must be of type 'JsonObject'.".
        if (root is not JsonObject obj)
            throw new LlmException($"{providerId} returned an invalid non-streaming response.", retryable: false);
        if (LlmApiErrors.IsErrorPayload(obj))
            throw request is not null && status is { } statusCode
                ? LlmApiErrors.FromResponsePayload(request.Provider, $"{providerId} returned an error", obj, statusCode, retryAfter: retryAfter)
                : LlmApiErrors.FromPayload($"{providerId} returned an error", obj, status);

        var choice = obj["choices"]?.AsArray().FirstOrDefault();
        var message = choice?["message"];
        if (message is null)
            throw new LlmException($"{providerId} returned no completion choices.", retryable: false);

        var text = ExtractContentText(message["content"]);
        var thinking = message["reasoning_content"]?.GetValue<string>()
                       ?? message["reasoning"]?.GetValue<string>()
                       ?? "";
        var calls = new List<ToolCallRequest>();
        if (message["tool_calls"] is JsonArray toolCalls)
        {
            var usedIds = new HashSet<string>(
                toolCalls.OfType<JsonObject>()
                    .Select(c => c["id"]?.GetValue<string>())
                    .Where(s => !string.IsNullOrWhiteSpace(s))!,
                StringComparer.Ordinal);
            foreach (var item in toolCalls)
            {
                if (item is not JsonObject call) continue;
                var function = call["function"] as JsonObject;
                var name = function?["name"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                var rawId = call["id"]?.GetValue<string>();
                string id;
                if (!string.IsNullOrWhiteSpace(rawId))
                {
                    id = rawId;
                }
                else
                {
                    var n = calls.Count;
                    do { id = $"call_{n++}"; } while (!usedIds.Add(id));
                }
                var rawArgs = function?["arguments"]?.GetValue<string>() ?? "{}";
                calls.AddRange(ExpandToolCalls(id, name, rawArgs));
            }
        }

        var usage = ReadReportedUsage(root?["usage"] as JsonObject);

        return new LlmCompletion
        {
            Text = text,
            Thinking = thinking,
            ToolCalls = calls,
            FinishReason = choice?["finish_reason"]?.GetValue<string>() ?? "",
            Usage = NormalizeUsage(usage, request),
        };
    }

    private static ReportedTokenUsage ReadReportedUsage(JsonObject? usage, ReportedTokenUsage? previous = null) => new(
        usage?["prompt_tokens"]?.GetValue<long>() ?? previous?.TotalInputTokens,
        usage?["completion_tokens"]?.GetValue<long>() ?? previous?.OutputTokens,
        usage?["prompt_cache_hit_tokens"]?.GetValue<long>()
            ?? usage?["cached_tokens"]?.GetValue<long>()
            ?? (usage?["prompt_tokens_details"] as JsonObject)?["cached_tokens"]?.GetValue<long>()
            ?? previous?.CachedInputTokens,
        ReasoningTokens: (usage?["completion_tokens_details"] as JsonObject)?["reasoning_tokens"]?.GetValue<long>()
            ?? previous?.ReasoningTokens);

    private static TokenUsage NormalizeUsage(ReportedTokenUsage reported, LlmRequest? request)
    {
        var input = reported.TotalInputTokens ?? 0;
        var cached = reported.CachedInputTokens ?? 0;
        var disjointInput = request is not null ? DeepSeekOptimizationPolicy.DisjointInputTokens(input, cached, request) : input;
        // OpenAI-compatible usage.prompt_tokens already includes cached tokens.
        return new(disjointInput, reported.OutputTokens ?? 0)
        {
            TotalInputTokens = input,
            CachedInputTokens = cached,
            Reported = reported,
        };
    }

    private static string ExtractContentText(JsonNode? content)
    {
        if (content is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        if (content is not JsonArray parts) return "";
        return string.Concat(parts
            .OfType<JsonObject>()
            .Where(part => part["type"]?.GetValue<string>() is "text" or "output_text")
            .Select(part => part["text"]?.GetValue<string>() ?? ""));
    }

    private static void ApplyHeaders(HttpRequestMessage message, LlmRequest request)
    {
        var provider = request.Provider;
        var key = provider.ResolveApiKey();
        if (!string.IsNullOrWhiteSpace(key))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (!string.IsNullOrWhiteSpace(provider.Organization))
            message.Headers.TryAddWithoutValidation("OpenAI-Organization", provider.Organization);
        DeepSeekOptimizationPolicy.ApplyHeaders(message, request);
        ProviderRequestHeaders.Apply(message, provider, request.SessionId, request.Purpose);
    }

    internal static JsonObject BuildBody(LlmRequest request)
    {
        var messages = new JsonArray();
        if (!string.IsNullOrEmpty(request.System))
            messages.Add((JsonNode)new JsonObject { ["role"] = "system", ["content"] = request.System });

        foreach (var msg in request.Messages)
        {
            switch (msg.Role)
            {
                case ChatRole.User:
                    messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = UserContent(msg) });
                    break;

                case ChatRole.Assistant:
                    var assistant = new JsonObject { ["role"] = "assistant", ["content"] = msg.AssistantHistoryText() };
                    // DeepSeek reasoners continue a truncated thinking phase only when the
                    // previous reasoning_content is passed back; the opt-in policy drops it for
                    // pure text turns to avoid paying for ignored tokens.
                    if (msg.FinishReason is not ("error" or "cancelled")
                        && DeepSeekOptimizationPolicy.ShouldPassBackOpenAiReasoning(request, msg))
                        assistant["reasoning_content"] = msg.Thinking;
                    if (msg.ToolCalls is { Count: > 0 })
                    {
                        var calls = new JsonArray();
                        foreach (var call in msg.ToolCalls)
                            calls.Add((JsonNode)new JsonObject
                            {
                                ["id"] = call.Id,
                                ["type"] = "function",
                                ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = ToolArguments.Sanitize(call.ArgumentsJson) },
                            });
                        assistant["tool_calls"] = calls;
                    }
                    messages.Add((JsonNode)assistant);
                    break;

                case ChatRole.Tool:
                    if (msg.Images is { Count: > 0 })
                    {
                        var parts = new JsonArray
                        {
                            (JsonNode)new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = DeepSeekOptimizationPolicy.ToolResultContent(msg.Text, request),
                            }
                        };
                        foreach (var image in msg.Images)
                        {
                            parts.Add((JsonNode)new JsonObject
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new JsonObject
                                {
                                    ["url"] = $"data:{image.MediaType};base64,{image.Data}",
                                    ["detail"] = "auto",
                                },
                            });
                        }
                        messages.Add((JsonNode)new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = msg.ToolCallId,
                            ["content"] = parts,
                        });
                    }
                    else
                    {
                        messages.Add((JsonNode)new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = msg.ToolCallId,
                            ["content"] = DeepSeekOptimizationPolicy.ToolResultContent(msg.Text, request),
                        });
                    }
                    break;
            }
        }

        var body = new JsonObject
        {
            ["model"] = OpenCodeRouting.ModelId(request.Provider, request.Model),
            ["messages"] = messages,
            // Vision gateways are not consistent about emitting a complete SSE response.
            // Use a normal JSON response for image turns; text-only turns retain streaming.
            ["stream"] = request.StreamResponse,
        };

        if (body["stream"]?.GetValue<bool>() == true)
            body["stream_options"] = new JsonObject { ["include_usage"] = true };

        if (DeepSeekOptimizationPolicy.ThinkingWire(request) is { } thinkingWire)
            body["thinking"] = thinkingWire;

        // Reasoning models count thinking toward the completion budget; the modern
        // max_completion_tokens parameter covers it (max_tokens is rejected by OpenAI
        // reasoning endpoints). DeepSeek and other compatible gateways keep max_tokens.
        var useMaxCompletionTokens = ModelCapabilityResolver.HasCompletionTokenBudget(request.Provider, request.Model);
        if (OpenCodeRouting.ClampMaxOutput(request.Provider, request.Model, request.MaxTokens) is { } maxTokens)
            body[useMaxCompletionTokens ? "max_completion_tokens" : "max_tokens"] = maxTokens;
        var effort = ReasoningLevelAdapter.OpenAiEffort(request);
        if (request.Temperature is { } temperature && (OpenCodeRouting.IsActive(request.Provider)
                ? OpenCodeRouting.AllowsTemperature(request) : ModelCapabilityResolver.AllowsOpenAiTemperature(request.Model, effort)))
            body["temperature"] = temperature;
        if (effort is not null)
            body["reasoning_effort"] = effort;

        if (request.Model.Capabilities.ToolCalling && request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools)
                tools.Add((JsonNode)new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = tool.Parameters.DeepClone(),
                    },
                });
            body["tools"] = tools;
        }

        return body;
    }

    private static JsonNode UserContent(ChatMessage message)
    {
        if (message.Images is not { Count: > 0 }) return JsonValue.Create(message.Text)!;

        var content = new JsonArray();
        if (!string.IsNullOrWhiteSpace(message.Text))
            content.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = message.Text });
        foreach (var image in message.Images)
            content.Add((JsonNode)new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject
                {
                    ["url"] = $"data:{image.MediaType};base64,{image.Data}",
                    ["detail"] = "auto",
                },
            });
        return content;
    }

    private static async Task<LlmException> ApiError(HttpResponseMessage response, ProviderConfig provider, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var body = "";
        try { body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false); }
        catch { /* body unavailable */ }

        return OpenCodeRouting.CreateError(provider, status, body, DeepSeekOptimizationPolicy.ExtractRetryAfter(response));
    }

    internal static string ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "(empty body)";
        try
        {
            if (JsonNode.Parse(body) is not JsonObject root) return Truncate(body);
            // Gateways differ: {"error":{"message":"..."}} or {"error":"plain text"} or {"message":"..."}.
            if (root["error"] is JsonObject errorObject
                && errorObject["message"] is JsonValue errorMessage
                && errorMessage.TryGetValue<string>(out var nested))
                return nested;
            if (root["error"] is JsonValue flatError && flatError.TryGetValue<string>(out var flat))
                return flat;
            if (root["message"] is JsonValue message && message.TryGetValue<string>(out var topLevel))
                return topLevel;
        }
        catch (JsonException) { }
        return Truncate(body);
    }

    private static string Truncate(string body) => body.Length > 400 ? body[..400] : body;

    private static IEnumerable<ToolCallRequest> ExpandToolCalls(string id, string name, string rawArgs)
    {
        var parts = ToolArguments.SplitConcatenatedJsonObjects(rawArgs);
        if (parts.Count <= 1)
        {
            yield return new ToolCallRequest(id, name, parts.Count == 1 && parts[0].Length > 0 ? parts[0] : "{}");
            yield break;
        }

        for (var i = 0; i < parts.Count; i++)
        {
            var callId = i == 0 ? id : $"{id}_{i + 1}";
            yield return new ToolCallRequest(callId, name, parts[i]);
        }
    }

    /// <summary>Accumulates streaming deltas into a full completion.</summary>
    internal sealed class Accumulator
    {
        private const int RepetitionMinLength = 10;
        private const int RepetitionMaxLength = 120;
        private const int RepetitionWindowChars = 2048;
        private const int RepetitionMinTotalChars = 320;
        private const int RepetitionMinRepeats = 10;
        private const int RepetitionCheckStride = 128;

        private readonly StringBuilder _text = new();
        private readonly StringBuilder _thinking = new();
        private readonly Dictionary<int, (string Id, string Name, StringBuilder Args)> _toolCalls = [];
        private readonly Dictionary<int, int> _activeSlotAliases = [];
        private int _nextTextRepetitionCheck = 512;
        private int _nextThinkingRepetitionCheck = 512;
        private ReportedTokenUsage _usage = new();
        private string _finishReason = "";

        public bool SawFinishReason => _finishReason.Length > 0;

        public IEnumerable<LlmStreamEvent> Consume(JsonNode? chunk)
        {
            // Non-object SSE payloads (arrays, scalars, blank lines) are not valid
            // chat.completion.chunk frames; skip them instead of throwing.
            if (chunk is not JsonObject frame) yield break;
            if (frame["usage"] is JsonObject usage)
                _usage = ReadReportedUsage(usage, _usage);

            if (frame["choices"] is not JsonArray { Count: > 0 } choices) yield break;
            var choice = choices[0];

            if (choice?["finish_reason"]?.GetValue<string>() is { Length: > 0 } finish)
                _finishReason = finish;

            if (choice?["delta"] is not JsonObject delta) yield break;

            // DeepSeek-style reasoning channel on OpenAI-compatible APIs.
            if (delta["reasoning_content"]?.GetValue<string>() is { Length: > 0 } reasoning)
            {
                _thinking.Append(reasoning);
                if (_thinking.Length >= _nextThinkingRepetitionCheck)
                {
                    _nextThinkingRepetitionCheck = _thinking.Length + RepetitionCheckStride;
                    if (HasDegenerateRepetition(_thinking, out _))
                        throw new LlmException("Model stream entered a degenerate repetition loop.", retryable: true);
                }
                yield return new LlmThinkingDelta(reasoning);
            }

            if (delta["content"]?.GetValue<string>() is { Length: > 0 } content)
            {
                _text.Append(content);
                if (_text.Length >= _nextTextRepetitionCheck)
                {
                    _nextTextRepetitionCheck = _text.Length + RepetitionCheckStride;
                    if (HasDegenerateRepetition(_text, out _))
                        throw new LlmException("Model stream entered a degenerate repetition loop.", retryable: true);
                }
                yield return new LlmTextDelta(content);
            }

            if (delta["tool_calls"] is JsonArray toolCalls)
            {
                foreach (var callNode in toolCalls)
                {
                    if (callNode is not JsonObject call) continue;
                    var rawIndex = call["index"]?.GetValue<int>() ?? 0;
                    var slot = _activeSlotAliases.GetValueOrDefault(rawIndex, rawIndex);

                    var id = call["id"]?.GetValue<string>();
                    var name = call["function"]?["name"]?.GetValue<string>();
                    var args = call["function"]?["arguments"]?.GetValue<string>();

                    if (_toolCalls.TryGetValue(slot, out var entry))
                    {
                        // Some relay gateways reuse index 0 for every parallel tool call.
                        // Move to a fresh slot when a distinct call id or a new tool name
                        // arrives after an already-complete JSON argument object.
                        var idConflict = !string.IsNullOrEmpty(id)
                            && !string.IsNullOrEmpty(entry.Id)
                            && !string.Equals(id, entry.Id, StringComparison.Ordinal);
                        var nameConflict = !string.IsNullOrEmpty(name)
                            && !string.IsNullOrEmpty(entry.Name)
                            && entry.Args.Length > 0
                            && ToolArguments.StartsCompleteJsonObject(entry.Args.ToString())
                            && (!string.Equals(name, entry.Name, StringComparison.Ordinal) || !string.IsNullOrEmpty(args));
                        if (idConflict || nameConflict)
                        {
                            slot = AllocateNextSlot(slot);
                            _activeSlotAliases[rawIndex] = slot;
                            entry = ("", "", new StringBuilder());
                            _toolCalls[slot] = entry;
                        }
                    }
                    else
                    {
                        entry = ("", "", new StringBuilder());
                        _toolCalls[slot] = entry;
                    }

                    var announce = entry.Name.Length == 0 && !string.IsNullOrEmpty(name);
                    _toolCalls[slot] = (
                        string.IsNullOrEmpty(id) ? entry.Id : id,
                        string.IsNullOrEmpty(name) ? entry.Name : name,
                        entry.Args.Append(args ?? ""));

                    if (announce)
                        yield return new LlmToolCallStarted(_toolCalls[slot].Id, name!);
                }
            }
        }

        private int AllocateNextSlot(int start)
        {
            var candidate = Math.Max(start + 1, _toolCalls.Count);
            while (_toolCalls.ContainsKey(candidate)) candidate++;
            return candidate;
        }

        internal static bool HasDegenerateRepetition(StringBuilder sb, out string repeatedSample)
        {
            repeatedSample = "";
            if (sb.Length < RepetitionMinTotalChars) return false;

            var windowLen = Math.Min(sb.Length, RepetitionWindowChars);
            var tail = sb.ToString(sb.Length - windowLen, windowLen);

            for (var period = RepetitionMinLength; period <= RepetitionMaxLength; period++)
            {
                var minRepeats = Math.Max(RepetitionMinRepeats, (RepetitionMinTotalChars + period - 1) / period);
                var needed = period * minRepeats;
                if (tail.Length < needed) break;

                var pattern = tail.AsSpan(tail.Length - period, period);
                if (!HasEnoughDistinctNonWhitespaceChars(pattern, 4)) continue;

                var matched = true;
                for (var k = 1; k < minRepeats; k++)
                {
                    if (!tail.AsSpan(tail.Length - (k + 1) * period, period).SequenceEqual(pattern))
                    {
                        matched = false;
                        break;
                    }
                }

                if (matched)
                {
                    repeatedSample = pattern.ToString();
                    return true;
                }
            }

            return false;
        }

        private static bool HasEnoughDistinctNonWhitespaceChars(ReadOnlySpan<char> span, int required)
        {
            Span<char> seen = stackalloc char[required];
            var count = 0;
            foreach (var ch in span)
            {
                if (char.IsWhiteSpace(ch)) continue;
                var exists = false;
                for (var i = 0; i < count; i++)
                {
                    if (seen[i] == ch)
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists)
                {
                    seen[count++] = ch;
                    if (count >= required) return true;
                }
            }
            return false;
        }

        public LlmCompletion Build(LlmRequest? request = null)
        {

            var usedIds = new HashSet<string>(
                _toolCalls.Values.Select(v => v.Id).Where(s => !string.IsNullOrWhiteSpace(s)),
                StringComparer.Ordinal);
            var toolCallList = new List<ToolCallRequest>();
            foreach (var kv in _toolCalls.OrderBy(kv => kv.Key))
            {
                if (string.IsNullOrWhiteSpace(kv.Value.Name)) continue;
                string id;
                if (!string.IsNullOrWhiteSpace(kv.Value.Id))
                {
                    id = kv.Value.Id;
                }
                else
                {
                    var n = kv.Key;
                    do { id = $"call_{n++}"; } while (!usedIds.Add(id));
                }
                toolCallList.AddRange(ExpandToolCalls(
                    id,
                    kv.Value.Name,
                    kv.Value.Args.Length == 0 ? "{}" : kv.Value.Args.ToString()));
            }

            return new LlmCompletion
            {
                Text = _text.ToString(),
                Thinking = _thinking.ToString(),
                ToolCalls = toolCallList,
                Usage = NormalizeUsage(_usage, request),
                FinishReason = _finishReason,
            };
        }
    }
}
