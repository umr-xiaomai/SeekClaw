using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Tests;

public sealed class GeminiClientTests
{
    private const string Stop = """{"candidates":[{"finishReason":"STOP"}]}""";
    private static readonly ChatImageAttachment Image = new("img", "example.png", "image/png", "AA==", 1);

    [Theory]
    [InlineData("https://opencode.ai/zen/go/v1", "/inference/go/google/v1beta", true)]
    [InlineData("https://opencode.ai/zen/v1", "/inference/google/v1beta", true)]
    [InlineData("https://gemini.example/v1beta", "/v1beta", false)]
    public async Task StreamsWithTheEndpointAndAuthenticationForItsProvider(string url, string route, bool managed)
    {
        var request = Request(url, managed ? "test/gemini-4-argon" : "gemini-4-argon") with
        {
            SessionId = "local-session",
            Messages = [ChatMessage.User("Look", [Image])],
            MaxTokens = 200,
        };
        request.Provider.Headers = new() { ["X-Test-Session"] = "$SESSION_ID" };
        if (managed) request.Provider.Headers["X-Goog-Api-Key"] = "not-for-managed-routes";
        using var handler = new FakeHandler(async (message, ct) =>
        {
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.Equal($"{route}/models/gemini-4-argon:streamGenerateContent?alt=sse", message.RequestUri!.PathAndQuery);
            Assert.Contains(message.Headers.Accept, x => x.MediaType == "text/event-stream");
            if (managed)
            {
                Assert.Equal("Bearer", message.Headers.Authorization?.Scheme);
                Assert.Equal("fake-key", message.Headers.Authorization?.Parameter);
                Assert.False(message.Headers.Contains("x-goog-api-key"));
                Assert.Equal(message.Headers.GetValues("x-opencode-session"), message.Headers.GetValues("X-Test-Session"));
            }
            else
            {
                Assert.Null(message.Headers.Authorization);
                Assert.Equal("fake-key", Assert.Single(message.Headers.GetValues("x-goog-api-key")));
                Assert.False(message.Headers.Contains("x-opencode-session"));
            }
            var body = JsonNode.Parse(await message.Content!.ReadAsStringAsync(ct))!;
            Assert.Null(body["model"]);
            Assert.Null(body["generationConfig"]!["temperature"]);
            Assert.Equal(200, body["generationConfig"]!["maxOutputTokens"]!.GetValue<int>());
            Assert.Equal("image/png", body["contents"]![0]!["parts"]![1]!["inlineData"]!["mimeType"]!.GetValue<string>());
            return Sse("""
                : keepalive

                data: {"candidates":[{"index":0,"content":{"parts":[{"thought":true,"text":"plan"}]}}],
                data: "usageMetadata":{"promptTokenCount":20,"cachedContentTokenCount":8}}

                data: {"candidates":[{"index":0,"content":{"parts":[{"text":"Hi"}]}},{"index":1,"content":{"parts":[{"text":"ignored"}]}}]}

                data: {"candidates":[{"index":0,"content":{"parts":[{"text":"!"}]},"finishReason":"STOP"}]}

                data: {"usageMetadata":{"candidatesTokenCount":2,"thoughtsTokenCount":5}}
                """);
        });
        var events = await ReadAsync(handler, request);
        Assert.Equal(["Hi", "!"], events.OfType<LlmTextDelta>().Select(e => e.Text));
        Assert.Equal("plan", Assert.Single(events.OfType<LlmThinkingDelta>()).Text);
        var completion = Assert.IsType<LlmCompleted>(events[^1]).Completion;
        Assert.Equal("Hi!", completion.Text);
        Assert.Equal("plan", completion.Thinking);
        Assert.Equal("stop", completion.FinishReason);
        Assert.Equal(20, completion.Usage.TotalInputTokens);
        Assert.Equal(8, completion.Usage.CachedInputTokens);
        Assert.Equal(7, completion.Usage.OutputTokens);
        Assert.Equal(5, completion.Usage.Reported!.ReasoningTokens);
    }

    [Fact]
    public async Task ReplaysSignedParallelCallsAndSequentialCallsWithOriginalIdsAndParts()
    {
        var request = Request("https://opencode.ai/zen/go/v1") with
        {
            System = "Run the requested tools",
            Tools = [new("lookup", "Look up an item", new JsonObject { ["type"] = "object" })],
        };
        const string first = """
            {"candidates":[{"content":{"parts":[{"text":"checking"},
              {"functionCall":{"name":"lookup","args":{"item":"a"}},"thoughtSignature":"c2lnMQ=="}]}}]}
            """;
        const string second = """
            {"candidates":[{"content":{"parts":[
              {"functionCall":{"name":"lookup","args":{"item":"b"},"id":"remote-b"}}]},"finishReason":"STOP"}]}
            """;
        using var handler = new FakeHandler((_, _) => Task.FromResult(Frames(first, second)));
        var events = await ReadAsync(handler, request);
        var completion = Assert.IsType<LlmCompleted>(events[^1]).Completion;
        Assert.Equal("tool_calls", completion.FinishReason);
        var calls = completion.ToolCalls;
        Assert.Equal(2, calls.Count);
        Assert.NotEmpty(calls[0].Id);
        Assert.NotEqual(calls[0].Id, calls[1].Id);
        Assert.Equal("remote-b", calls[1].Id);
        Assert.Equal("a", JsonNode.Parse(calls[0].ArgumentsJson)!["item"]!.GetValue<string>());
        Assert.Equal(calls.Select(c => c.Id), events.OfType<LlmToolCallStarted>().Select(e => e.Id));
        var repeated = Assert.IsType<LlmCompleted>((await ReadAsync(handler, request))[^1]).Completion;
        Assert.Equal(calls[0].Id, repeated.ToolCalls[0].Id);

        var afterParallel = request with
        {
            Messages = [.. request.Messages, Assistant(completion),
                ChatMessage.ToolResult(calls[1].Id, "lookup", "unavailable", false),
                ChatMessage.ToolResult(calls[0].Id, "lookup", "found", true, images: [Image])],
        };
        using var nextHandler = new FakeHandler(async (message, ct) =>
        {
            var body = JsonNode.Parse(await message.Content!.ReadAsStringAsync(ct))!;
            Assert.Equal("Run the requested tools", body["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>());
            Assert.Equal("object", body["tools"]![0]!["functionDeclarations"]![0]!["parametersJsonSchema"]!["type"]!.GetValue<string>());
            var contents = body["contents"]!.AsArray();
            Assert.Equal(3, contents.Count);
            Assert.Equal("model", contents[1]!["role"]!.GetValue<string>());
            var parts = contents[1]!["parts"]!.AsArray();
            Assert.Equal("checking", parts[0]!["text"]!.GetValue<string>());
            Assert.Equal("c2lnMQ==", parts[1]!["thoughtSignature"]!.GetValue<string>());
            Assert.Null(parts[1]!["functionCall"]!["id"]);
            Assert.Null(parts[2]!["thoughtSignature"]);
            Assert.Equal("remote-b", parts[2]!["functionCall"]!["id"]!.GetValue<string>());
            Assert.Equal("user", contents[2]!["role"]!.GetValue<string>());
            var results = contents[2]!["parts"]!.AsArray();
            Assert.Equal(2, results.Count);
            var result = results[0]!["functionResponse"]!;
            Assert.Null(result["id"]);
            Assert.Equal("found", result["response"]!["output"]!.GetValue<string>());
            Assert.Equal("AA==", result["parts"]![0]!["inlineData"]!["data"]!.GetValue<string>());
            Assert.Equal("remote-b", results[1]!["functionResponse"]!["id"]!.GetValue<string>());
            Assert.Equal("unavailable", results[1]!["functionResponse"]!["response"]!["error"]!.GetValue<string>());
            return Frames("""
                {"candidates":[{"content":{"parts":[{"functionCall":{"name":"lookup"},"thoughtSignature":"c2lnMg=="}]},"finishReason":"STOP"}]}
                """);
        });
        var sequential = Assert.IsType<LlmCompleted>((await ReadAsync(nextHandler, afterParallel))[^1]).Completion;
        var next = Assert.Single(sequential.ToolCalls);
        Assert.NotEqual(calls[0].Id, next.Id);
        var finalBody = GeminiClient.BuildBody(afterParallel with
        {
            Messages = [.. afterParallel.Messages, Assistant(sequential), ChatMessage.ToolResult(next.Id, "lookup", "done", true)],
        });
        Assert.Equal("c2lnMQ==", finalBody["contents"]![1]!["parts"]![1]!["thoughtSignature"]!.GetValue<string>());
        Assert.Equal("c2lnMg==", finalBody["contents"]![3]!["parts"]![0]!["thoughtSignature"]!.GetValue<string>());
    }

    [Fact]
    public async Task ManagedArgonContinuationReplaysTheEntireModelTurnAndExactResponseId()
    {
        var request = Request("https://opencode.ai/inference/go/openai/v1") with
        {
            System = "Connection test.", SessionId = "test-session", MaxTokens = 600, ReasoningLevel = ReasoningLevel.Auto,
            Tools = [new("get_verification_code", "Returns the test code", new JsonObject
            {
                ["type"] = "object", ["properties"] = new JsonObject { ["test"] = new JsonObject { ["type"] = "string" } },
                ["required"] = new JsonArray("test"), ["additionalProperties"] = false,
            })],
        };
        const string expectedModelTurn = """
            {"role":"model","parts":[{"thoughtSignature":"++//dGVzdA==","functionCall":{"id":"call_0123456789012345678",
              "name":"get_verification_code","args":{"test":"connection"}}},{"text":""}]}
            """;
        const string expectedResult = """
            {"role":"user","parts":[{"functionResponse":{"name":"get_verification_code","id":"call_0123456789012345678",
              "response":{"output":"VZ7P"}}}]}
            """;
        JsonObject? initialBody = null;
        var sends = 0;
        using var handler = new FakeHandler(async (message, ct) =>
        {
            var body = JsonNode.Parse(await message.Content!.ReadAsStringAsync(ct))!.AsObject();
            if (++sends == 1)
            {
                initialBody = body;
                return Frames($$"""
                    {"candidates":[{"content":{{expectedModelTurn}},"finishReason":"STOP"}]}
                    """);
            }
            var expected = (JsonObject)initialBody!.DeepClone();
            expected["contents"]!.AsArray().Add(JsonNode.Parse(expectedModelTurn));
            expected["contents"]!.AsArray().Add(JsonNode.Parse(expectedResult));
            Assert.True(JsonNode.DeepEquals(expected, body), $"Unexpected continuation body: {body}");
            Assert.Equal(JsonNode.Parse(expectedModelTurn)!.ToJsonString(), body["contents"]![1]!.ToJsonString());
            return Frames("""
                {"candidates":[{"content":{"parts":[{"text":"VZ7P"}]},"finishReason":"STOP"}]}
                """);
        });
        var first = Assert.IsType<LlmCompleted>((await ReadAsync(handler, request))[^1]).Completion;
        var call = Assert.Single(first.ToolCalls);
        var assistant = Assistant(first);
        assistant.ModelRef = $"{request.Provider.Id}/{request.Model.Id}";
        var followUp = request with
        {
            Messages = [.. request.Messages, assistant, ChatMessage.ToolResult(call.Id, call.Name, "VZ7P", true)],
        };
        Assert.Equal("VZ7P", Assert.IsType<LlmCompleted>((await ReadAsync(handler, followUp))[^1]).Completion.Text);
    }

    [Fact]
    public async Task ReplaysCallsWhenTheGatewayOmittedBothTheIdAndTheSignature()
    {
        var request = Request("https://gemini.example/v1beta");
        using var handler = new FakeHandler((_, _) => Task.FromResult(Frames("""
            {"candidates":[{"content":{"parts":[{"functionCall":{"name":"lookup"}}]},"finishReason":"STOP"}]}
            """)));
        var completion = Assert.IsType<LlmCompleted>((await ReadAsync(handler, request))[^1]).Completion;
        var call = Assert.Single(completion.ToolCalls);
        var body = GeminiClient.BuildBody(request with
        {
            Messages = [.. request.Messages, Assistant(completion), ChatMessage.ToolResult(call.Id, call.Name, "found", true)],
        });
        var part = body["contents"]![1]!["parts"]![0]!;
        Assert.Null(part["functionCall"]!["id"]);
        Assert.Null(part["functionCall"]!["args"]);
        Assert.Equal("skip_thought_signature_validator", Encoding.UTF8.GetString(
            Convert.FromBase64String(part["thoughtSignature"]!.GetValue<string>())));
        Assert.Null(body["contents"]![2]!["parts"]![0]!["functionResponse"]!["id"]);
    }

    [Fact]
    public async Task ReplaysSignatureOnItsEmptyTextPartAndDoesNotSendUnsignedThoughtSummaries()
    {
        var request = Request("https://gemini.example/v1beta");
        using var handler = new FakeHandler((_, _) => Task.FromResult(Frames("""
            {"candidates":[{"content":{"parts":[{"thought":true,"text":"private summary"},{"text":"Answer"}]}}]}
            """, """
            {"candidates":[{"content":{"parts":[{"text":"","thoughtSignature":"c2ln"}]},"finishReason":"STOP"}]}
            """)));
        var result = Assert.IsType<LlmCompleted>((await ReadAsync(handler, request))[^1]).Completion;
        var body = GeminiClient.BuildBody(request with { Messages = [.. request.Messages, Assistant(result), ChatMessage.User("Next")] });
        var parts = body["contents"]![1]!["parts"]!.AsArray();
        Assert.Equal(2, parts.Count);
        Assert.Equal("Answer", parts[0]!["text"]!.GetValue<string>());
        Assert.Equal("", parts[1]!["text"]!.GetValue<string>());
        Assert.Equal("c2ln", parts[1]!["thoughtSignature"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("gemini-4-argon", ReasoningLevel.Medium, "medium")]
    [InlineData("gemini-4-argon", ReasoningLevel.Minimal, null)]
    [InlineData("gemini-4-argon", ReasoningLevel.Ultra, null)]
    [InlineData("gemini-4-argon", ReasoningLevel.Auto, null)]
    [InlineData("gemini-4-argon", ReasoningLevel.XHigh, null)]
    [InlineData("gemini-4-hydrogen", ReasoningLevel.XHigh, "xhigh")]
    [InlineData("gemini-2.0-flash", ReasoningLevel.High, null)]
    public void SendsOnlySupportedReasoningOptions(string model, ReasoningLevel level, string? wireLevel)
    {
        var request = Request("https://gemini.example/v1beta", model) with { ReasoningLevel = level, EnableThinking = true };
        var body = GeminiClient.BuildBody(request);
        var config = body["generationConfig"]?["thinkingConfig"];
        Assert.Equal(config is not null, GeminiClient.HasWireReasoning(request));
        if (wireLevel is null) Assert.Null(config);
        else
        {
            Assert.Equal(wireLevel, config!["thinkingLevel"]!.GetValue<string>());
            Assert.True(config["includeThoughts"]!.GetValue<bool>());
        }
    }

    [Fact]
    public void ClampsManagedMaxOutputAndHonorsCatalogTemperatureSupport()
    {
        var request = Request("https://opencode.ai/zen/go/v1") with { MaxTokens = 5000, Temperature = 0.25 };
        request.Model.DetectedMaxOutput = 1024;
        request.Model.CatalogCapabilities = new() { OpenCodePlan = "go", TemperatureSupported = false };
        var generation = GeminiClient.BuildBody(request)["generationConfig"]!;
        Assert.Equal(1024, generation["maxOutputTokens"]!.GetValue<int>());
        Assert.Null(generation["temperature"]);
    }

    [Fact]
    public async Task GenericProxyCanSupplyOnlyExplicitBearerAuth()
    {
        var request = Request("https://gemini.example/v1beta");
        request.Provider.Headers = new() { ["Authorization"] = "Bearer proxy-key" };
        using var handler = new FakeHandler((message, _) =>
        {
            Assert.Equal("proxy-key", message.Headers.Authorization?.Parameter);
            Assert.False(message.Headers.Contains("x-goog-api-key"));
            return Task.FromResult(Frames(Stop));
        });
        await ReadAsync(handler, request);
    }

    [Theory]
    [InlineData("MAX_TOKENS", "length")]
    [InlineData("SAFETY", "content_filter")]
    [InlineData("MALFORMED_FUNCTION_CALL", "error")]
    public async Task NonSuccessfulFinishDoesNotReleaseToolCalls(string wire, string neutral)
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Frames($$$"""
            {"candidates":[{"content":{"parts":[{"text":"partial"},{"functionCall":{"name":"write"}}]},"finishReason":"{{{wire}}}"}]}
            """)));
        var events = await ReadAsync(handler, Request("https://gemini.example/v1beta"));
        var completion = Assert.IsType<LlmCompleted>(events[^1]).Completion;
        Assert.Equal(neutral, completion.FinishReason);
        Assert.Equal("partial", completion.Text);
        Assert.Empty(completion.ToolCalls);
        Assert.Null(completion.ThinkingSignature);
    }

    [Fact]
    public async Task MissingFinishFrameIsRetryableAndDoesNotComplete()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Frames("""
            {"candidates":[{"content":{"parts":[{"functionCall":{"name":"write"}}]}}]}
            """, "[DONE]")));
        var error = await Assert.ThrowsAsync<LlmException>(() => ReadAsync(handler, Request("https://gemini.example/v1beta")));
        Assert.True(error.Retryable);
        Assert.Contains("finish reason", error.Message);
    }

    [Fact]
    public async Task NormalizesHttpAndEmbeddedGatewayErrors()
    {
        const string quota = """{"error":{"code":429,"message":"usage quota exhausted"}}""";
        var request = Request("https://opencode.ai/zen/go/v1");
        foreach (var stream in new[] { false, true })
        {
            using var handler = new FakeHandler((_, _) =>
            {
                var response = stream ? Frames(quota) : new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(quota, Encoding.UTF8, "application/json"),
                };
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
                return Task.FromResult(response);
            });
            var error = await Assert.ThrowsAsync<LlmException>(() => ReadAsync(handler, request));
            Assert.Equal(429, error.StatusCode);
            Assert.Equal(OpenCodeRouting.QuotaCode, error.ErrorCode);
            Assert.Equal(TimeSpan.FromSeconds(7), error.RetryAfter);
            Assert.False(error.Retryable);
        }
    }

    [Fact]
    public async Task ClassifiesPlaintextGatewayErrorFrames()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Sse("event: error\ndata: MissingSessionID\n\n")));
        var error = await Assert.ThrowsAsync<LlmException>(
            () => ReadAsync(handler, Request("https://opencode.ai/zen/go/v1")));
        Assert.Equal("opencode_go_session", error.ErrorCode);
        Assert.False(error.Retryable);
    }

    [Fact]
    public async Task RejectsIncompleteArgumentsEvenIfTheProviderSendsStop()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Frames("""
            {"candidates":[{"content":{"parts":[{"functionCall":{"name":"write","willContinue":true}}]},"finishReason":"STOP"}]}
            """)));
        var completion = Assert.IsType<LlmCompleted>(Assert.Single(await ReadAsync(handler, Request("https://gemini.example/v1beta")))).Completion;
        Assert.Equal("error", completion.FinishReason);
        Assert.Empty(completion.ToolCalls);
    }

    [Fact]
    public async Task ReadsPromptBlocksFromJsonFallback()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"promptFeedback":{"blockReason":"SAFETY","blockReasonMessage":"Prompt blocked"}}""",
                Encoding.UTF8, "application/json"),
        }));
        var completion = Assert.IsType<LlmCompleted>(Assert.Single(await ReadAsync(handler, Request("https://gemini.example/v1beta")))).Completion;
        Assert.Equal("content_filter", completion.FinishReason);
        Assert.Equal("Prompt blocked", completion.ErrorMessage);
    }

    private static ChatMessage Assistant(LlmCompletion completion) => new()
    {
        Role = ChatRole.Assistant, Text = completion.Text, Thinking = completion.Thinking,
        ThinkingSignature = completion.ThinkingSignature, ToolCalls = completion.ToolCalls, FinishReason = completion.FinishReason,
    };

    private static LlmRequest Request(string url, string model = "gemini-4-argon") => new()
    {
        Provider = new() { Id = "test", Kind = "gemini", BaseUrl = url, ApiKey = "fake-key" },
        Model = new() { Id = model },
        Messages = [ChatMessage.User("Hello")],
    };

    private static HttpResponseMessage Frames(params string[] payloads) => Sse(string.Concat(payloads.Select(payload =>
        string.Join('\n', payload.Split('\n').Select(line => "data: " + line)) + "\n\n")));

    private static HttpResponseMessage Sse(string contents) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(contents, Encoding.UTF8, "text/event-stream"),
    };

    private static async Task<List<LlmStreamEvent>> ReadAsync(HttpMessageHandler handler, LlmRequest request)
    {
        using var http = new HttpClient(handler, disposeHandler: false);
        var client = new GeminiClient(new Factory(http));
        var events = new List<LlmStreamEvent>();
        await foreach (var evt in client.StreamAsync(request, CancellationToken.None)) events.Add(evt);
        return events;
    }

    private sealed class Factory(HttpClient client) : ILlmHttpFactory
    {
        public HttpClient GetClient(ProviderConfig provider) => client;
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
