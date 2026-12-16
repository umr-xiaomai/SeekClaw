using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Tests;

public sealed class OpenAiResponsesClientTests
{
    [Theory]
    [InlineData("https://opencode.ai/zen/v1", "zen", "https://opencode.ai/inference/openai/v1/responses")]
    [InlineData("https://opencode.ai/zen/go/v1", "go", "https://opencode.ai/inference/go/openai/v1/responses")]
    public async Task SendsRoutedStatelessRequestWithManagedHeaders(string baseUrl, string plan, string expectedEndpoint)
    {
        var request = Request() with { SessionId = "local-session", MaxTokens = 99_000, Temperature = 0.7, SingleSend = true };
        request.Provider.BaseUrl = baseUrl;
        request.Provider.Kind = "openai";
        request.Provider.ApiKey = "fixture-key";
        request.Provider.Headers = new()
        {
            ["authorization"] = "Bearer ignored-fixture",
            ["X-Context"] = "$SESSION_ID",
            ["X-OpenCode-Session"] = "ignored-session",
        };
        request.Model.Id = "sample/gpt-sample";
        request.Model.DetectedMaxOutput = 1200;
        request.Model.CatalogCapabilities = new()
        {
            Protocol = "openai-responses", OpenCodePlan = plan, OpenCodeDialect = "openai-responses",
            SupportsReasoning = true, SupportedReasoningLevels = [ReasoningLevel.Low, ReasoningLevel.XHigh],
            TemperatureSupported = false,
        };
        request = request with { ReasoningLevel = ReasoningLevel.Ultra };
        using var http = new MockHttp(Sse("""{"type":"response.completed","response":{"status":"completed"}}"""));
        var client = new OpenAiResponsesClient(http);

        Assert.Equal("openai-responses", client.Kind);
        Assert.IsType<LlmCompleted>(Assert.Single(await Collect(client, request)));
        Assert.Equal(expectedEndpoint, http.Endpoint);
        Assert.Equal(HttpMethod.Post, http.Method);
        Assert.True(http.UsedSingleSend);
        Assert.True(http.ConnectionClose);
        Assert.Equal("Bearer fixture-key", http.Auth);
        Assert.StartsWith("ses_", http.OpenCodeSession);
        Assert.Equal(http.OpenCodeSession, http.ContextHeader);
        Assert.StartsWith("SeekClaw/", http.UserAgent);
        var body = Assert.IsType<JsonObject>(http.Body);
        Assert.Equal("gpt-sample", body["model"]!.GetValue<string>());
        Assert.Equal(1200, body["max_output_tokens"]!.GetValue<int>());
        Assert.Equal("xhigh", body["reasoning"]!["effort"]!.GetValue<string>());
        Assert.Equal("auto", body["reasoning"]!["summary"]!.GetValue<string>());
        Assert.Equal("reasoning.encrypted_content", body["include"]![0]!.GetValue<string>());
        Assert.False(body["store"]!.GetValue<bool>());
        Assert.True(body["stream"]!.GetValue<bool>());
        Assert.False(body.ContainsKey("temperature"));
        Assert.False(body.ContainsKey("top_p"));
        Assert.False(body.ContainsKey("previous_response_id"));
    }

    [Theory]
    [InlineData(ReasoningLevel.Auto)]
    [InlineData(ReasoningLevel.Ultra)]
    [InlineData(ReasoningLevel.High)]
    public void OmitsUnsupportedReasoningAndUnsetSampling(ReasoningLevel level)
    {
        var request = Request() with { ReasoningLevel = level };

        var body = OpenAiResponsesClient.BuildBody(request);

        foreach (var key in new[] { "reasoning", "include", "temperature", "top_p", "max_output_tokens", "previous_response_id" })
            Assert.False(body.ContainsKey(key), key);
        Assert.Equal(0.25, OpenAiResponsesClient.BuildBody(request with { Temperature = 0.25 })["temperature"]!.GetValue<double>());
    }

    private static LlmRequest UltraRequest()
    {
        var request = Request() with
        {
            ReasoningLevel = ReasoningLevel.Ultra,
            UltraClock = new("turn-1", DateTimeOffset.Parse("2026-12-07T14:00:00Z"), DateTimeOffset.Parse("2026-12-08T14:00:00Z")),
            Tools = [new ToolDefinition("invoke_subagent", "Delegate", new JsonObject { ["type"] = "object" })],
        };
        request.Provider.BaseUrl = "https://api.openai.com/v1";
        request.Model.Id = "gpt-6.3-astra";
        return request;
    }

    [Fact]
    public void PersistentReasoningIsOnlyForDirectSupportedUltraTurns()
    {
        var request = UltraRequest();
        var body = OpenAiResponsesClient.BuildBody(request);
        Assert.Equal("24h", body["reasoning"]!["experimental"]!["persistent"]!["deadline"]!.GetValue<string>());
        Assert.Null(body["reasoning"]!["effort"]);
        Assert.Equal("clock", body["tools"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("invoke_subagent", body["tools"]![1]!["name"]!.GetValue<string>());
        Assert.Equal("reasoning.encrypted_content", body["include"]![0]!.GetValue<string>());
        Assert.False(body["store"]!.GetValue<bool>());
        Assert.False(body.ContainsKey("temperature"));

        void CheckOrdinary(LlmRequest ordinary, string effort)
        {
            var ordinaryBody = OpenAiResponsesClient.BuildBody(ordinary);
            Assert.Equal(effort, ordinaryBody["reasoning"]!["effort"]!.GetValue<string>());
            Assert.Null(ordinaryBody["reasoning"]!["experimental"]);
            Assert.DoesNotContain(ordinaryBody["tools"]!.AsArray(), tool => tool!["type"]!.GetValue<string>() == "clock");
        }
        CheckOrdinary(request with { UltraClock = null }, "max");
        CheckOrdinary(request with { Purpose = "compaction" }, "max");
        CheckOrdinary(request with { ReasoningLevel = ReasoningLevel.High }, "high");
        CheckOrdinary(request with { Model = new ModelConfig { Id = "gpt-6.2-astra" } }, "max");
        request.Provider.BaseUrl = "https://gateway.invalid/v1";
        CheckOrdinary(request, "max");
    }

    [Fact]
    public async Task PersistentReplayKeepsTimingCallsAndPhasesWithinOneTurnAndRenewsAfterToolOutput()
    {
        var request = UltraRequest();
        const string output = """
            [{"type":"reasoning_deadline","id":"rd_1","deadline":"2026-12-08T14:00:00Z","reason":"activated"},
             {"type":"current_time_reminder","id":"ctr_1","current_time":"2026-12-07T14:00:00Z"},
             {"type":"clock_call","id":"cc_1","call_id":"clock_1"},
             {"type":"clock_call_output","id":"cco_1","call_id":"clock_1","output":"2026-12-07T14:00:00Z"},
             {"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"opaque"},
             {"type":"message","phase":"commentary","id":"msg_1","role":"assistant","content":[{"type":"output_text","text":"Inspect"}]},
             {"type":"function_call","id":"fc_1","call_id":"call_1","name":"invoke_subagent","arguments":"{}"}]
            """;
        using var first = new MockHttp(Sse($$$"""{"type":"response.completed","response":{"status":"completed","output":{{{output}}}}}"""));
        var completion = Completion(await Collect(new OpenAiResponsesClient(first), request));
        Assert.Equal("call_1", Assert.Single(completion.ToolCalls).Id);
        var assistant = ChatMessage.Assistant(completion.Text);
        assistant.ThinkingSignature = completion.ThinkingSignature;
        assistant.ToolCalls = completion.ToolCalls;
        var followUp = request with
        {
            Messages = [..request.Messages, assistant, ChatMessage.ToolResult("call_1", "invoke_subagent", "Report", true)],
        };
        var input = OpenAiResponsesClient.BuildBody(followUp)["input"]!.AsArray();
        var expected = JsonNode.Parse(output)!.AsArray();
        Assert.Equal(expected.Count + 2, input.Count);
        for (var index = 0; index < expected.Count; index++)
            Assert.True(JsonNode.DeepEquals(expected[index], input[index + 1]));
        Assert.Equal("function_call_output", input[^1]!["type"]!.GetValue<string>());
        var clock = request.UltraClock!.Value;
        var renewed = followUp with { UltraClock = clock with { Now = clock.Now.AddHours(12) } };
        var nextInput = OpenAiResponsesClient.BuildBody(renewed)["input"]!.AsArray();
        Assert.Equal("configuration_update", nextInput[^1]!["type"]!.GetValue<string>());
        Assert.Equal("24h", nextInput[^1]!["reasoning"]!["experimental"]!["persistent"]!["deadline"]!.GetValue<string>());
        Assert.Equal("function_call_output", nextInput[^2]!["type"]!.GetValue<string>());
        var anotherTurn = followUp with { UltraClock = clock with { TurnId = "turn-2" } };
        Assert.Null(assistant.StoredThinkingSignature);
        Assert.True(ContextRequestBudget.Estimate(followUp).EstimatedInputTokens > ContextRequestBudget.Estimate(anotherTurn).EstimatedInputTokens);
        var anchor = ContextRequestBudget.CaptureAnchor(followUp, new TokenUsage(500, 30) { Reported = new(500, 30) });
        Assert.True(ContextRequestBudget.Estimate(followUp, anchor).UsedAnchor);
        Assert.False(ContextRequestBudget.Estimate(anotherTurn, anchor).UsedAnchor);
        foreach (var other in new[] { anotherTurn, followUp with { ReasoningLevel = ReasoningLevel.High } })
        {
            var ordinary = OpenAiResponsesClient.BuildBody(other)["input"]!.AsArray();
            Assert.Equal(new[] { "message", "message", "function_call", "function_call_output" },
                ordinary.Select(item => item!["type"]!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task PersistentStreamCanReplayCallsAndMessagesWithoutAFinalSnapshot()
    {
        var request = UltraRequest();
        using var http = new MockHttp(Sse(
            """{"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning_deadline","id":"rd_1","deadline":"2026-12-08T14:00:00Z"}}""",
            """{"type":"response.output_item.added","output_index":1,"item":{"type":"message","id":"msg_1","role":"assistant","phase":"commentary"}}""",
            """{"type":"response.output_text.delta","output_index":1,"delta":"Inspect"}""",
            """{"type":"response.output_item.added","output_index":2,"item":{"type":"function_call","call_id":"call_1","name":"invoke_subagent","arguments":""}}""",
            """{"type":"response.function_call_arguments.delta","output_index":2,"delta":"{}"}""",
            """{"type":"response.completed","response":{"status":"completed"}}"""));
        var completion = Completion(await Collect(new OpenAiResponsesClient(http), request));
        Assert.Equal("call_1", Assert.Single(completion.ToolCalls).Id);
        var assistant = ChatMessage.Assistant(completion.Text);
        assistant.ThinkingSignature = completion.ThinkingSignature;
        assistant.ToolCalls = completion.ToolCalls;
        var followUp = request with
        {
            Messages = [..request.Messages, assistant, ChatMessage.ToolResult("call_1", "invoke_subagent", "Report", true)],
        };
        var input = OpenAiResponsesClient.BuildBody(followUp)["input"]!.AsArray();
        Assert.Equal(new[] { "message", "reasoning_deadline", "message", "function_call", "function_call_output" },
            input.Select(item => item!["type"]!.GetValue<string>()));
        Assert.Equal("commentary", input[2]!["phase"]!.GetValue<string>());
        Assert.Equal("Inspect", input[2]!["content"]!.GetValue<string>());
        Assert.Equal("{}", input[3]!["arguments"]!.GetValue<string>());
        Assert.Equal("call_1", input[3]!["call_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task PersistentExpiryDiscardsPartialCallsAndPreservesTheRenewalInOrder()
    {
        var request = UltraRequest();
        using var http = new MockHttp(Sse(
            """{"type":"response.incomplete","response":{"status":"incomplete","incomplete_details":{"reason":"reasoning_deadline_exceeded"},"output":[{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"opaque"},{"type":"function_call","status":"incomplete","call_id":"partial","name":"write_file","arguments":"{"}]}}"""));
        var expired = Completion(await Collect(new OpenAiResponsesClient(http), request));
        Assert.Equal("reasoning_deadline_exceeded", expired.FinishReason);
        Assert.Empty(expired.ToolCalls);
        var message = new ChatMessage { Role = ChatRole.Assistant, ThinkingSignature = expired.ThinkingSignature, FinishReason = expired.FinishReason };
        var followUp = request with { Messages = [..request.Messages, message], UltraClock = request.UltraClock!.Value with { Renew = true } };
        var input = OpenAiResponsesClient.BuildBody(followUp)["input"]!.AsArray();
        Assert.Equal(new[] { "message", "reasoning", "configuration_update" }, input.Select(item => item!["type"]!.GetValue<string>()));
        using var resumed = new MockHttp(Sse(
            """{"type":"response.completed","response":{"status":"completed","output":[{"type":"reasoning_deadline","id":"rd_2","reason":"updated","deadline":"2026-12-08T14:00:00Z"}]}}"""));
        var success = Completion(await Collect(new OpenAiResponsesClient(resumed), followUp));
        var after = new ChatMessage { Role = ChatRole.Assistant, ThinkingSignature = success.ThinkingSignature, FinishReason = success.FinishReason };
        var replay = OpenAiResponsesClient.BuildBody(request with { Messages = [..followUp.Messages, after] })["input"]!.AsArray();
        Assert.Equal(new[] { "message", "reasoning", "configuration_update", "reasoning_deadline" },
            replay.Select(item => item!["type"]!.GetValue<string>()));
    }

    [Fact]
    public async Task StreamsTextReasoningAndUsageWithoutRepeatingSnapshots()
    {
        using var http = new MockHttp(Sse(
            """{"type":"response.reasoning_summary_text.delta","item_id":"rs_a","output_index":0,"summary_index":0,"delta":"Check"}""",
            """{"type":"response.reasoning_summary_text.done","item_id":"rs_a","output_index":0,"summary_index":0,"text":"Check facts"}""",
            """{"type":"response.output_text.delta","item_id":"msg_a","output_index":1,"content_index":0,"delta":"Hel"}""",
            """{"type":"response.output_text.delta","item_id":"msg_a","output_index":1,"content_index":0,"delta":"lo"}""",
            """{"type":"response.output_text.done","item_id":"msg_a","output_index":1,"content_index":0,"text":"Hello"}""",
            """
            {"type":"response.completed","response":{"id":"resp_should_not_replay","status":"completed","output":[
              {"type":"reasoning","id":"rs_a","encrypted_content":"fixture_encrypted","summary":[{"type":"summary_text","text":"Check facts"}]},
              {"type":"message","id":"msg_a","content":[{"type":"output_text","text":"Hello"}]}],
              "usage":{"input_tokens":110,"output_tokens":17,"input_tokens_details":{"cached_tokens":90},"output_tokens_details":{"reasoning_tokens":8}}}}
            """,
            // Completion ends the read even if the gateway keeps the connection open or sends a late frame.
            """{"type":"error","message":"late frame"}"""));

        var events = await Collect(new OpenAiResponsesClient(http), Request());

        Assert.Collection(events,
            evt => Assert.Equal(new LlmThinkingDelta("Check"), evt),
            evt => Assert.Equal(new LlmThinkingDelta(" facts"), evt),
            evt => Assert.Equal(new LlmTextDelta("Hel"), evt),
            evt => Assert.Equal(new LlmTextDelta("lo"), evt),
            evt => Assert.IsType<LlmCompleted>(evt));
        var completion = Completion(events);
        Assert.Equal("Hello", completion.Text);
        Assert.Equal("Check facts", completion.Thinking);
        Assert.Equal("stop", completion.FinishReason);
        Assert.Equal(110, completion.Usage.InputTokens);
        Assert.Equal(110, completion.Usage.TotalInputTokens);
        Assert.Equal(17, completion.Usage.OutputTokens);
        Assert.Equal(90, completion.Usage.CachedInputTokens);
        Assert.Equal(8, completion.Usage.Reported!.ReasoningTokens);
        Assert.NotNull(completion.ThinkingSignature);
    }

    [Fact]
    public async Task ReplaysToolCallsAndResultsAcrossModelsWithSameModelEncryptedReasoning()
    {
        using var first = new MockHttp(Sse(
            """{"type":"response.output_item.added","output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"unfinished"}}""",
            """{"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"finished"}}""",
            """{"type":"response.output_item.added","output_index":2,"item":{"type":"function_call","id":"fc_b","call_id":"call_b","name":"read_second","arguments":""}}""",
            """{"type":"response.output_item.added","output_index":1,"item":{"type":"function_call","id":"fc_a","call_id":"call_a","name":"read_first","arguments":""}}""",
            """{"type":"response.function_call_arguments.delta","item_id":"fc_a","output_index":1,"delta":"{\"path\":"}""",
            """{"type":"response.function_call_arguments.delta","item_id":"fc_b","delta":"{}"}""",
            """{"type":"response.function_call_arguments.delta","item_id":"fc_a","output_index":1,"delta":"\"entry\"}"}""",
            """{"type":"response.function_call_arguments.done","item_id":"fc_a","output_index":1,"arguments":"{\"path\":\"entry\"}"}""",
            """{"type":"response.completed","response":{"id":"resp_1","status":"completed"}}"""));
        var request = Request();
        var events = await Collect(new OpenAiResponsesClient(first), request);
        var completion = Completion(events);
        Assert.Equal(new[] { new LlmToolCallStarted("call_b", "read_second"), new LlmToolCallStarted("call_a", "read_first") },
            events.OfType<LlmToolCallStarted>());
        Assert.Equal("tool_calls", completion.FinishReason);
        Assert.Equal(new[] { new ToolCallRequest("call_a", "read_first", "{\"path\":\"entry\"}"), new ToolCallRequest("call_b", "read_second", "{}") },
            completion.ToolCalls);

        var parameters = JsonNode.Parse("""{"type":"object"}""")!.AsObject();
        var followUp = request with
        {
            System = "instructions fixture",
            Tools = [new ToolDefinition("read_first", "fixture description", parameters)],
            Messages = [
                new ChatMessage { Role = ChatRole.System, Text = "additional context" },
                ChatMessage.User("Inspect the files"),
                new ChatMessage { Role = ChatRole.Assistant, Text = "I will inspect them", ToolCalls = completion.ToolCalls, ThinkingSignature = completion.ThinkingSignature },
                ChatMessage.ToolResult("call_a", "read_first", "entry contents", true),
                ChatMessage.ToolResult("call_b", "read_second", "file missing", false),
            ],
        };
        using var second = new MockHttp(Sse("""
            {"type":"response.completed","response":{"status":"completed","output":[{"id":"msg_result","type":"message","content":[{"type":"output_text","text":"One file found"}]}]}}
            """));
        var next = Completion(await Collect(new OpenAiResponsesClient(second), followUp));
        Assert.Equal("One file found", next.Text);
        var body = second.Body!;
        Assert.Equal("instructions fixture", body["instructions"]!.GetValue<string>());
        Assert.False(body.ContainsKey("previous_response_id"));
        var tool = body["tools"]![0]!;
        Assert.Equal("read_first", tool["name"]!.GetValue<string>());
        Assert.Equal("function", tool["type"]!.GetValue<string>());
        Assert.False(tool["strict"]!.GetValue<bool>());
        Assert.Equal("object", tool["parameters"]!["type"]!.GetValue<string>());
        Assert.Null(parameters.Parent);
        var input = body["input"]!.AsArray();
        Assert.Equal("system", input[0]!["role"]!.GetValue<string>());
        Assert.Equal("user", input[1]!["role"]!.GetValue<string>());
        Assert.Equal("reasoning", input[2]!["type"]!.GetValue<string>());
        Assert.Equal("finished", input[2]!["encrypted_content"]!.GetValue<string>());
        Assert.Equal("I will inspect them", input[3]!["content"]!.GetValue<string>());
        Assert.Equal("function_call", input[4]!["type"]!.GetValue<string>());
        Assert.Equal("call_a", input[4]!["call_id"]!.GetValue<string>());
        Assert.False(input[4]!.AsObject().ContainsKey("id"));
        Assert.Equal("function_call_output", input[6]!["type"]!.GetValue<string>());
        Assert.Equal("call_a", input[6]!["call_id"]!.GetValue<string>());
        Assert.Equal("entry contents", input[6]!["output"]!.GetValue<string>());
        Assert.Equal("file missing", input[7]!["output"]!.GetValue<string>());

        var switched = OpenAiResponsesClient.BuildBody(followUp with { Model = new ModelConfig { Id = "different-model" } });
        Assert.Equal(input.Where(item => item!["type"]!.GetValue<string>() != "reasoning").Select(item => item!.ToJsonString()),
            switched["input"]!.AsArray().Select(item => item!.ToJsonString()));
    }

    [Fact]
    public async Task SupportsVisionInUserMessagesAndToolOutputsWithJsonFallback()
    {
        var image = new ChatImageAttachment("fixture", "sample.png", "image/png", "YWJjZA==", 4);
        var request = Request() with
        {
            Messages = [
                ChatMessage.User("User image", [image]),
                new ChatMessage { Role = ChatRole.Assistant, ToolCalls = [new("call_screen", "screenshot", "{}")] },
                ChatMessage.ToolResult("call_screen", "screenshot", "Tool image", true, images: [image]),
            ],
        };
        using var http = new MockHttp("""
            {"object":"response","status":"completed","output":[{"type":"message","id":"msg_1","content":[{"type":"output_text","text":"Image described"}]}]}
            """, "application/json");

        var events = await Collect(new OpenAiResponsesClient(http), request);

        Assert.False(http.Body!["stream"]!.GetValue<bool>());
        var input = http.Body["input"]!.AsArray();
        Assert.Equal("User image", input[0]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("input_image", input[0]!["content"]![1]!["type"]!.GetValue<string>());
        Assert.Equal("data:image/png;base64,YWJjZA==", input[0]!["content"]![1]!["image_url"]!.GetValue<string>());
        Assert.Equal("Tool image", input[2]!["output"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("data:image/png;base64,YWJjZA==", input[2]!["output"]![1]!["image_url"]!.GetValue<string>());
        Assert.Equal(new LlmTextDelta("Image described"), events[0]);
        Assert.Equal("Image described", Completion(events).Text);
    }

    [Fact]
    public async Task UsesConfiguredAuthorizationHeaderWhenApiKeyIsAbsentAndMarksVisionStreamProgress()
    {
        var request = Request() with { Messages = [ChatMessage.User("", [new("fixture", "a.png", "image/png", "YWJj", 3)])] };
        request.Provider.Headers = new() { ["Authorization"] = "Bearer header-fixture" };
        using var http = new MockHttp("event: response.completed\ndata: {\"response\":{\"status\":\"completed\"}}\n\n");

        var events = await Collect(new OpenAiResponsesClient(http), request);

        Assert.Equal("Bearer header-fixture", http.Auth);
        Assert.IsType<LlmVisionStreamStarted>(events[0]);
        Assert.Equal("stop", Completion(events).FinishReason);
    }

    [Theory]
    [InlineData("incomplete", "max_output_tokens", "length")]
    [InlineData("incomplete", "content_filter", "content_filter")]
    [InlineData("incomplete", "future_reason", "incomplete")]
    [InlineData("cancelled", null, "cancelled")]
    public async Task MapsTerminalStatusAndWithholdsUnfinishedTools(string status, string? reason, string expected)
    {
        var terminal = new JsonObject
        {
            ["type"] = $"response.{status}",
            ["response"] = new JsonObject
            {
                ["status"] = status, ["incomplete_details"] = new JsonObject { ["reason"] = reason },
            },
        };
        using var http = new MockHttp(Sse(
            """{"type":"response.output_text.delta","output_index":0,"content_index":0,"delta":"Partial"}""",
            """{"type":"response.output_item.added","output_index":1,"item":{"type":"function_call","id":"fc_unfinished","call_id":"call_unfinished","name":"test","arguments":""}}""",
            """{"type":"response.function_call_arguments.delta","output_index":1,"delta":"{"}""",
            terminal.ToJsonString()));

        var completion = Completion(await Collect(new OpenAiResponsesClient(http), Request()));

        Assert.Equal(expected, completion.FinishReason);
        Assert.Equal("Partial", completion.Text);
        Assert.Empty(completion.ToolCalls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("data: [DONE]\n\n")]
    public async Task TreatsStreamWithoutTerminalResponseAsTruncated(string ending)
    {
        using var http = new MockHttp(Sse("""{"type":"response.output_text.delta","output_index":0,"content_index":0,"delta":"Partial"}""") + ending);
        await using var events = new OpenAiResponsesClient(http).StreamAsync(Request(), default).GetAsyncEnumerator();

        Assert.True(await events.MoveNextAsync());
        Assert.Equal(new LlmTextDelta("Partial"), events.Current);
        var error = await Assert.ThrowsAsync<LlmException>(async () => await events.MoveNextAsync());
        Assert.True(error.Retryable);
        Assert.Contains("terminal response", error.Message);
    }

    [Fact]
    public async Task HttpDateRetryAfterRetainsTheDeadlineAfterReadingTheErrorBody()
    {
        var deadline = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60);
        using var http = new MockHttp("Per-minute quota exceeded.", "text/plain", HttpStatusCode.TooManyRequests)
        {
            RetryAt = deadline,
            DelayBody = true,
        };
        var error = await Assert.ThrowsAsync<LlmException>(() => Collect(new OpenAiResponsesClient(http), Request()));
        Assert.Equal(429, error.StatusCode);
        Assert.Equal(deadline, error.RetryAt);
        Assert.True(error.Retryable);
    }

    [Fact]
    public async Task PreservesHttpAndStreamingErrors()
    {
        var request = Request();
        using var httpError = new MockHttp("""{"error":{"code":"rate_limit_exceeded","message":"budget busy"}}""",
            "application/json", HttpStatusCode.TooManyRequests)
        {
            RetryAfter = TimeSpan.FromSeconds(4),
        };
        var rateLimit = await Assert.ThrowsAsync<LlmException>(() => Collect(new OpenAiResponsesClient(httpError), request));
        Assert.Equal("rate_limit_exceeded", rateLimit.ErrorCode);
        Assert.Equal(429, rateLimit.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(4), rateLimit.RetryAfter);
        Assert.True(rateLimit.Retryable);
        Assert.Contains("budget busy", rateLimit.Message);

        using var failedFrame = new MockHttp(Sse("""
            {"type":"response.failed","response":{"status":"failed","error":{"code":"context_length_exceeded","message":"input is too long"}}}
            """));
        var failed = await Assert.ThrowsAsync<LlmException>(() => Collect(new OpenAiResponsesClient(failedFrame), request));
        Assert.True(LlmApiErrors.IsContextOverflow(failed));
        Assert.Contains("input is too long", failed.Message);

        using var errorEvent = new MockHttp("event: error\ndata: {\"type\":\"error\",\"code\":\"invalid_prompt\",\"message\":\"bad input\",\"param\":\"input\"}\n\n");
        var invalid = await Assert.ThrowsAsync<LlmException>(() => Collect(new OpenAiResponsesClient(errorEvent), request));
        Assert.False(invalid.Retryable);
        Assert.Equal("input", invalid.ErrorParameter);
        Assert.Contains("bad input", invalid.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClassifiesOpenCodeGoQuotaErrorsFromEitherTransport(bool streaming)
    {
        var request = Request();
        request.Provider.BaseUrl = "https://opencode.ai/inference/go/openai/v1";
        const string payload = """{"error":{"status_code":429,"code":"quota_exceeded","message":"weekly limit reached"}}""";
        using var http = streaming
            ? new MockHttp($"event: error\ndata: {payload}\n\n")
            : new MockHttp(payload, "application/json", HttpStatusCode.TooManyRequests);

        var error = await Assert.ThrowsAsync<LlmException>(() => Collect(new OpenAiResponsesClient(http), request));

        Assert.Equal("opencode_go_quota", error.ErrorCode);
        Assert.Equal(429, error.StatusCode);
        Assert.False(error.Retryable);
        Assert.Contains("weekly limit reached", error.Message);
    }

    [Fact]
    public async Task RejectsACompletedStreamThatOmitsToolArguments()
    {
        using var http = new MockHttp(Sse(
            """{"type":"response.output_item.added","output_index":0,"item":{"type":"function_call","call_id":"call_1","name":"write","arguments":""}}""",
            """{"type":"response.completed","response":{"status":"completed"}}"""));

        var error = await Assert.ThrowsAsync<LlmException>(() => Collect(new OpenAiResponsesClient(http), Request()));

        Assert.Contains("unfinished function call", error.Message);
        Assert.True(error.Retryable);
    }

    private static LlmRequest Request() => new()
    {
        Provider = new ProviderConfig { Id = "sample", Kind = "openai-responses", BaseUrl = "https://mock.invalid/v1" },
        Model = new ModelConfig { Id = "sample-model", Capabilities = new() { ToolCalling = true } },
        Messages = [ChatMessage.User("Hello")],
    };

    private static async Task<List<LlmStreamEvent>> Collect(ILlmClient client, LlmRequest request)
    {
        var events = new List<LlmStreamEvent>();
        await foreach (var evt in client.StreamAsync(request, default)) events.Add(evt);
        return events;
    }

    private static LlmCompletion Completion(IEnumerable<LlmStreamEvent> events) => Assert.Single(events.OfType<LlmCompleted>()).Completion;

    private static string Sse(params string[] payloads) => string.Concat(payloads.Select(payload =>
        string.Concat(payload.Replace("\r", "").Split('\n').Select(line => $"data: {line}\n")) + "\n"));

    private sealed class MockHttp : HttpMessageHandler, ILlmHttpFactory
    {
        private readonly HttpClient _client;
        private readonly string _payload;
        private readonly string _mediaType;
        private readonly HttpStatusCode _status;
        public JsonObject? Body { get; private set; }
        public string? Endpoint { get; private set; }
        public string? Auth { get; private set; }
        public HttpMethod? Method { get; private set; }
        public string? OpenCodeSession { get; private set; }
        public string? ContextHeader { get; private set; }
        public string? UserAgent { get; private set; }
        public bool UsedSingleSend { get; private set; }
        public bool? ConnectionClose { get; private set; }
        public TimeSpan? RetryAfter { get; init; }
        public DateTimeOffset? RetryAt { get; init; }
        public bool DelayBody { get; init; }

        public MockHttp(string payload, string mediaType = "text/event-stream", HttpStatusCode status = HttpStatusCode.OK)
        {
            _payload = payload;
            _mediaType = mediaType;
            _status = status;
            _client = new HttpClient(this, disposeHandler: false);
        }

        public HttpClient GetClient(ProviderConfig provider) => _client;
        public HttpClient GetSingleSendClient(ProviderConfig provider)
        {
            UsedSingleSend = true;
            return _client;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Endpoint = request.RequestUri!.AbsoluteUri;
            Method = request.Method;
            Auth = Header(request, "Authorization");
            OpenCodeSession = Header(request, "X-OpenCode-Session");
            ContextHeader = Header(request, "X-Context");
            UserAgent = Header(request, "User-Agent");
            ConnectionClose = request.Headers.ConnectionClose;
            Body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            return new HttpResponseMessage(_status)
            {
                Content = DelayBody ? new DelayedContent(_payload, _mediaType) : new StringContent(_payload, Encoding.UTF8, _mediaType),
                Headers = { RetryAfter = RetryAt is { } date ? new RetryConditionHeaderValue(date)
                    : RetryAfter is { } retry ? new RetryConditionHeaderValue(retry) : null },
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _client.Dispose();
            base.Dispose(disposing);
        }

        private static string? Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? Assert.Single(values) : null;
    }

    private sealed class DelayedContent(string content, string mediaType) : StringContent(content, Encoding.UTF8, mediaType)
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            await Task.Delay(50, ct);
            await base.SerializeToStreamAsync(stream, context, ct);
        }
    }
}
