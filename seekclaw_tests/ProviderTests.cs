using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Tools;

namespace SeekClaw.Tests;

public sealed class ProviderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "seekclaw-tests", Guid.NewGuid().ToString("N"));
    private readonly ConfigStore _store;
    private readonly ModelRegistry _registry;

    public ProviderTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new ConfigStore(Path.Combine(_dir, "config.json"), Path.Combine(_dir, "state.json"));
        // The first-run seed now ships code-defined defaults; drop them so these tests
        // exercise exactly the isolated provider set they declare below.
        _store.Config.Providers.Clear();
        _store.Config.Providers.AddRange(
        [
            new ProviderConfig
            {
                Id = "alpha", Kind = "openai", BaseUrl = "https://alpha.test", Priority = 0,
                Models =
                [
                    new ModelConfig { Id = "big", Alias = "smart", ContextWindow = 200_000 },
                    new ModelConfig { Id = "small", Tags = ["fast"] },
                ],
            },
            new ProviderConfig
            {
                Id = "beta", Kind = "anthropic", BaseUrl = "https://beta.test", Priority = 1,
                Models = [new ModelConfig { Id = "big" }, new ModelConfig { Id = "tiny" }],
            },
            new ProviderConfig
            {
                Id = "off", Kind = "openai", BaseUrl = "https://off.test", Enabled = false,
                Models = [new ModelConfig { Id = "hidden" }],
            },
        ]);
        _registry = new ModelRegistry(_store);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private ProviderManager NewManager(ILlmHttpFactory? httpFactory = null, CircuitBreaker? breaker = null) => new(
        _store, _registry,
        new LlmClientFactory([]),
        httpFactory ?? new LlmHttpFactory(),
        new UsageTracker(new EventBus(), Path.Combine(_dir, "usage.jsonl")),
        new EventBus(),
        breaker);

    [Fact]
    public async Task FetchModels_ReadsOpenAiDataAndDeduplicatesIds()
    {
        var ids = await NewManager(new StubHttpFactory(
            """{"data":[{"id":"new-model"},{"id":"new-model"},{"id":"other"}]}""")).FetchModelsAsync(
                _store.Config.Providers[0], "https://models.test/catalog");

        Assert.Equal(["new-model", "other"], ids);
    }

    [Fact]
    public async Task FetchModelDetails_ResolvesProviderMetadata_AndFallsBackWithoutGuessing()
    {
        var models = await NewManager(new StubHttpFactory(
            """{"data":[{"id":"rich","context_length":250000,"top_provider":{"max_completion_tokens":32000}},{"id":"plain"},{"id":"invalid","context_length":-5,"max_output_tokens":0}]}"""))
            .FetchModelDetailsAsync(_store.Config.Providers[0]);
        var rich = models.Single(m => m.Id == "rich");
        Assert.True(rich.ContextWindowAuto);
        Assert.Equal(250000, rich.EffectiveContextWindow);
        Assert.Equal(32000, rich.EffectiveMaxOutput);
        rich.ContextWindowAuto = false;
        rich.ContextWindow = 64000;
        Assert.Equal(64000, rich.EffectiveContextWindow);
        foreach (var model in models.Where(m => m.Id != "rich"))
        {
            Assert.Null(model.DetectedContextWindow);
            Assert.Equal(512_000, model.EffectiveContextWindow);
            Assert.Equal(128_000, model.EffectiveMaxOutput);
        }
        Assert.Equal(2, _store.Config.Providers[0].Models.Count); // Discovery never imports or saves.
    }

    [Fact]
    public void AutomaticLimitsAndLegacyVisionFlags_RoundTripWithManualOverrides()
    {
        var model = _store.Config.Providers[0].Models[0];
        model.ContextWindow = 64000;
        model.ContextWindowAuto = true;
        model.DetectedContextWindow = 512000;
        model.MaxOutputAuto = false;
        model.MaxOutput = 16384;
        model.Capabilities.Vision = false; // Old configuration files cannot disable image input.
        _store.Save();
        _store.Reload();
        model = _store.Config.Providers[0].Models[0];
        Assert.True(model.ContextWindowAuto);
        Assert.Equal(512000, model.EffectiveContextWindow);
        Assert.False(model.MaxOutputAuto);
        Assert.Equal(16384, model.EffectiveMaxOutput);
        Assert.True(model.Capabilities.Vision);
        model.ContextWindowAuto = false;
        Assert.Equal(64000, model.EffectiveContextWindow); // Auto mode never overwrites the manual override.
    }

    [Fact]
    public void Registry_ResolvesQualifiedRef_Alias_AndUniqueBareId()
    {
        Assert.Equal("alpha/big", _registry.Resolve("alpha/big")!.Ref);
        Assert.Equal("alpha/big", _registry.Resolve("smart")!.Ref);
        Assert.Equal("beta/tiny", _registry.Resolve("tiny")!.Ref);
        Assert.Null(_registry.Resolve("big"));      // ambiguous across providers
        Assert.Null(_registry.Resolve("unknown"));
    }

    [Fact]
    public void Registry_All_SkipsDisabledProviders_UnlessRequested()
    {
        Assert.DoesNotContain(_registry.All(), m => m.Provider.Id == "off");
        Assert.Contains(_registry.All(includeDisabledProviders: true), m => m.Provider.Id == "off");
    }

    [Fact]
    public void Registry_Search_MatchesRefAliasAndTags()
    {
        Assert.Contains(_registry.Search("smart"), m => m.Ref == "alpha/big");
        Assert.Contains(_registry.Search("fast"), m => m.Ref == "alpha/small");
        Assert.Contains(_registry.Search("beta/"), m => m.Provider.Id == "beta");
    }

    [Fact]
    public void AnthropicBody_GroupsAllToolResultsIntoTheImmediateUserMessage()
    {
        var assistant = new ChatMessage
        {
            Role = ChatRole.Assistant,
            ToolCalls =
            [
                new ToolCallRequest("c1", "read_file", "{}"),
                new ToolCallRequest("c2", "list_files", "{}"),
            ],
        };
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "deepseek", Kind = "anthropic", BaseUrl = "https://example.test" },
            Model = new ModelConfig { Id = "deepseek-model" },
            Messages =
            [
                ChatMessage.User("inspect"),
                assistant,
                ChatMessage.ToolResult("c1", "read_file", "one", true),
                ChatMessage.ToolResult("c2", "list_files", "two", true),
            ],
        };

        var messages = AnthropicClient.BuildBody(request)["messages"]!.AsArray();
        Assert.Equal(3, messages.Count);
        var results = messages[2]!["content"]!.AsArray();
        Assert.Equal(2, results.Count);
        Assert.Equal(["c1", "c2"], results.Select(item => item!["tool_use_id"]!.GetValue<string>()));
    }

    [Fact]
    public void OpenAiBody_MapsMultipleImagesToImageUrlContentParts()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "openai", Kind = "openai", BaseUrl = "https://example.test/v1" },
            Model = new ModelConfig { Id = "vision-model" },
            Messages =
            [
                ChatMessage.User("比较这两张图片",
                [
                    new ChatImageAttachment("first", "first.png", "image/png", "AQID", 3),
                    new ChatImageAttachment("second", "second.webp", "image/webp", "BAUG", 3),
                ]),
            ],
        };

        var body = OpenAiCompatibleClient.BuildBody(request);
        var content = body["messages"]![0]!["content"]!.AsArray();
        Assert.Equal(3, content.Count);
        Assert.Equal("text", content[0]!["type"]!.GetValue<string>());
        Assert.Equal("比较这两张图片", content[0]!["text"]!.GetValue<string>());
        Assert.Equal("image_url", content[1]!["type"]!.GetValue<string>());
        Assert.Equal("data:image/png;base64,AQID",
            content[1]!["image_url"]!["url"]!.GetValue<string>());
        Assert.Equal("data:image/webp;base64,BAUG",
            content[2]!["image_url"]!["url"]!.GetValue<string>());
        Assert.False(body["stream"]!.GetValue<bool>());
        Assert.Null(body["stream_options"]);
    }

    [Fact]
    public void OpenAiBody_DeepSeekAssistantThinking_SendsReasoningContentBack()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "deepseek", Kind = "openai", BaseUrl = "https://api.deepseek.com" },
            Model = new ModelConfig { Id = "deepseek-v4-flash" },
            Messages =
            [
                ChatMessage.User("go"),
                new ChatMessage { Role = ChatRole.Assistant, Text = "", Thinking = "previous thinking" },
            ],
        };

        var body = OpenAiCompatibleClient.BuildBody(request);
        var assistant = body["messages"]![1]!;
        Assert.Equal("assistant", assistant["role"]!.GetValue<string>());
        Assert.Equal("previous thinking", assistant["reasoning_content"]!.GetValue<string>());
    }

    [Fact]
    public void OpenAiBody_NonDeepSeekAssistantThinking_OmitsReasoningContent()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "openai", Kind = "openai", BaseUrl = "https://example.test/v1" },
            Model = new ModelConfig { Id = "gpt" },
            Messages =
            [
                ChatMessage.User("go"),
                new ChatMessage { Role = ChatRole.Assistant, Text = "", Thinking = "private thinking" },
            ],
        };

        var body = OpenAiCompatibleClient.BuildBody(request);
        Assert.Null(body["messages"]![1]!["reasoning_content"]);
    }

    [Fact]
    public void OpenAiBody_ReasoningModel_UsesMaxCompletionTokens()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "openai", Kind = "openai", BaseUrl = "https://api.openai.com/v1" },
            Model = new ModelConfig
            {
                Id = "gpt-5.5",
                MaxOutput = 128_000,
                Capabilities = new ModelCapabilities { Reasoning = true },
            },
            Messages = [ChatMessage.User("hi")],
            MaxTokens = 128_000,
        };

        var body = OpenAiCompatibleClient.BuildBody(request);
        Assert.Equal(128_000, body["max_completion_tokens"]!.GetValue<int>());
        Assert.Null(body["max_tokens"]);
    }

    [Fact]
    public void OpenAiBody_DeepSeekReasoningFlag_KeepsMaxTokens()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "deepseek", Kind = "openai", BaseUrl = "https://api.deepseek.com" },
            Model = new ModelConfig
            {
                Id = "deepseek-v4-flash",
                MaxOutput = 8_192,
                Capabilities = new ModelCapabilities { Reasoning = true },
            },
            Messages = [ChatMessage.User("hi")],
            MaxTokens = 8_192,
        };

        var body = OpenAiCompatibleClient.BuildBody(request);
        Assert.Equal(8_192, body["max_tokens"]!.GetValue<int>());
        Assert.Null(body["max_completion_tokens"]);
    }


    [Fact]
    public void OpenAiBody_DeepSeekOptimization_ToolTurnKeepsReasoningContent()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "deepseek", Kind = "openai", BaseUrl = "https://api.deepseek.com" },
            Model = new ModelConfig { Id = "deepseek-v4-flash" },
            OptimizeDeepSeek = true,
            Messages =
            [
                ChatMessage.User("go"),
                new ChatMessage
                {
                    Role = ChatRole.Assistant,
                    Text = "",
                    Thinking = "previous thinking",
                    ToolCalls = [new ToolCallRequest("call_1", "read_file", "{}")],
                },
            ],
        };

        var body = OpenAiCompatibleClient.BuildBody(request);
        var assistant = body["messages"]![1]!;
        Assert.Equal("previous thinking", assistant["reasoning_content"]!.GetValue<string>());
    }

    [Fact]
    public void OpenAiBody_DeepSeekOptimization_DropsTextOnlyReasoningContentAndKeepsToolCallReasoning()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "deepseek", Kind = "openai", BaseUrl = "https://api.deepseek.com" },
            Model = new ModelConfig { Id = "deepseek-v4-flash" },
            OptimizeDeepSeek = true,
            Messages =
            [
                ChatMessage.User("go"),
                new ChatMessage
                {
                    Role = ChatRole.Assistant,
                    Text = "",
                    Thinking = "tool thinking",
                    ToolCalls = [new ToolCallRequest("c1", "bash", """{"cmd":"ls"}""")],
                },
                ChatMessage.ToolResult("c1", "bash", "ok", true),
                new ChatMessage { Role = ChatRole.Assistant, Text = "done", Thinking = "previous thinking" },
            ],
        };

        var body = OpenAiCompatibleClient.BuildBody(request);
        Assert.Equal("tool thinking", body["messages"]![1]!["reasoning_content"]!.GetValue<string>());
        Assert.Null(body["messages"]![3]!["reasoning_content"]);
    }

    [Fact]
    public void OpenAiBody_DeepSeekOptimization_AddsThinkingWireAndEmptyToolFallback()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "deepseek", Kind = "openai", BaseUrl = "https://api.deepseek.com" },
            Model = new ModelConfig { Id = "deepseek-v4-flash" },
            OptimizeDeepSeek = true,
            EnableThinking = true,
            Messages =
            [
                ChatMessage.User("go"),
                ChatMessage.ToolResult("call_1", "bash", "", true),
            ],
        };

        var body = OpenAiCompatibleClient.BuildBody(request);
        Assert.Equal("enabled", body["thinking"]!["type"]!.GetValue<string>());
        Assert.Equal("(no output)", body["messages"]![1]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void OpenAiBody_DeepSeekOptimization_DisabledPreservesLegacyPassback()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "deepseek", Kind = "openai", BaseUrl = "https://api.deepseek.com" },
            Model = new ModelConfig { Id = "deepseek-v4-flash" },
            Messages =
            [
                ChatMessage.User("go"),
                new ChatMessage { Role = ChatRole.Assistant, Text = "", Thinking = "previous thinking" },
            ],
        };

        var body = OpenAiCompatibleClient.BuildBody(request);
        Assert.Equal("previous thinking", body["messages"]![1]!["reasoning_content"]!.GetValue<string>());
    }

    [Fact]
    public async Task SseReader_SlidingIdleWatchdog_AllowsLongStreamWithActivity()
    {
        var clock = new FakeTimeProvider();
        using var stream = new TimedSseStream(clock,
            (TimeSpan.FromMilliseconds(100), "data: chunk1\n\n"),
            (TimeSpan.FromMilliseconds(100), "data: chunk2\n\n"),
            (TimeSpan.FromMilliseconds(100), "data: chunk3\n\n"));

        var messages = new List<string>();
        await foreach (var msg in SseReader.ReadAsync(stream, TimeSpan.FromMilliseconds(250), clock))
        {
            messages.Add(msg.Data);
        }

        Assert.Equal(["chunk1", "chunk2", "chunk3"], messages);
    }

    [Fact]
    public async Task SseReader_SlidingIdleWatchdog_TimesOutWhenIdleExceedsThreshold()
    {
        var clock = new FakeTimeProvider();
        using var stream = new TimedSseStream(clock,
            (TimeSpan.Zero, "data: first\n\n"),
            (TimeSpan.FromMilliseconds(101), "data: late\n\n"));

        var messages = new List<string>();
        var error = await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            await foreach (var msg in SseReader.ReadAsync(stream, TimeSpan.FromMilliseconds(100), clock))
            {
                messages.Add(msg.Data);
            }
        });

        Assert.Single(messages);
        Assert.Equal("first", messages[0]);
        Assert.Contains("0.1s", error.Message);
    }

    [Fact]
    public async Task SseReader_SlidingIdleWatchdog_CommentsResetIdleTimeout()
    {
        var clock = new FakeTimeProvider();
        using var stream = new TimedSseStream(clock,
            (TimeSpan.Zero, "data: hello\n\n"),
            (TimeSpan.FromMilliseconds(80), ": keep-alive\n\n"),
            (TimeSpan.FromMilliseconds(80), "data: world\n\n"));

        var messages = new List<string>();
        await foreach (var msg in SseReader.ReadAsync(stream, TimeSpan.FromMilliseconds(120), clock))
        {
            messages.Add(msg.Data);
        }

        Assert.Equal(["hello", "world"], messages);
    }

    [Fact]
    public async Task SseReader_SlidingIdleWatchdog_DoesNotCountConsumerProcessingTime()
    {
        var clock = new FakeTimeProvider();
        using var stream = new TimedSseStream(clock,
            (TimeSpan.Zero, "data: first\n\n"),
            (TimeSpan.FromMilliseconds(50), "data: second\n\n"));
        await using var events = SseReader.ReadAsync(stream, TimeSpan.FromMilliseconds(100), clock).GetAsyncEnumerator();

        Assert.True(await events.MoveNextAsync());
        Assert.Equal("first", events.Current.Data);
        clock.Advance(TimeSpan.FromHours(1));

        Assert.True(await events.MoveNextAsync());
        Assert.Equal("second", events.Current.Data);
        Assert.False(await events.MoveNextAsync());
    }

    [Fact]
    public async Task SseReader_SlidingIdleWatchdog_ResetsOnPartialLineActivity()
    {
        var clock = new FakeTimeProvider();
        using var stream = new TimedSseStream(clock,
            (TimeSpan.FromMilliseconds(80), "data: a long "),
            (TimeSpan.FromMilliseconds(80), "fragmented "),
            (TimeSpan.FromMilliseconds(80), "message\n\n"));

        var messages = new List<string>();
        await foreach (var msg in SseReader.ReadAsync(stream, TimeSpan.FromMilliseconds(100), clock))
            messages.Add(msg.Data);

        Assert.Equal(["a long fragmented message"], messages);
    }

    [Fact]
    public async Task SseReader_SlidingIdleWatchdog_CancelsPendingTransportRead()
    {
        var clock = new FakeTimeProvider();
        var pipe = new System.IO.Pipelines.Pipe();
        using var stream = pipe.Reader.AsStream();
        await using var events = SseReader.ReadAsync(stream, TimeSpan.FromSeconds(1), clock).GetAsyncEnumerator();
        var pending = events.MoveNextAsync().AsTask();
        Assert.False(pending.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<TimeoutException>(() => pending).WaitAsync(TimeSpan.FromSeconds(10));
        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task SseReader_SlidingIdleWatchdog_PreservesCallerCancellation()
    {
        var clock = new FakeTimeProvider();
        using var cancellation = new CancellationTokenSource();
        using var stream = new TimedSseStream(clock, (TimeSpan.Zero, "data: first\n\ndata: buffered\n\n"));
        await using var events = SseReader.ReadAsync(stream, TimeSpan.FromSeconds(1), clock, cancellation.Token).GetAsyncEnumerator();

        Assert.True(await events.MoveNextAsync());
        cancellation.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await events.MoveNextAsync());
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task SseReader_DisabledIdleWatchdog_AllowsLongIdleGaps(int timeoutMilliseconds)
    {
        var clock = new FakeTimeProvider();
        using var stream = new TimedSseStream(clock, (TimeSpan.FromHours(1), "data: late\n\n"));

        var messages = new List<string>();
        await foreach (var msg in SseReader.ReadAsync(stream, TimeSpan.FromMilliseconds(timeoutMilliseconds), clock))
            messages.Add(msg.Data);

        Assert.Equal(["late"], messages);
    }

    [Fact]
    public void DeepSeekOptimization_StreamIdleTimeout_IsAtLeast300Seconds()
    {
        var providerDefault = new ProviderConfig { Id = "deepseek", TimeoutSeconds = 60 };
        var timeout = DeepSeekOptimizationPolicy.GetStreamIdleTimeout(providerDefault);
        Assert.Equal(TimeSpan.FromSeconds(300), timeout);

        var providerLong = new ProviderConfig { Id = "deepseek", TimeoutSeconds = 600 };
        var timeoutLong = DeepSeekOptimizationPolicy.GetStreamIdleTimeout(providerLong);
        Assert.Equal(TimeSpan.FromSeconds(600), timeoutLong);
    }

    [Fact]
    public void DeepSeekOptimization_DisjointInputTokens_CalculatesAccurately()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "deepseek", Kind = "openai", BaseUrl = "https://api.deepseek.com" },
            Model = new ModelConfig { Id = "deepseek-chat" },
            OptimizeDeepSeek = true,
            Messages = [ChatMessage.User("test")],
        };

        // prompt_tokens = 1000, cached_tokens = 800 -> disjoint input = 200
        var disjoint = DeepSeekOptimizationPolicy.DisjointInputTokens(1000, 800, request);
        Assert.Equal(200, disjoint);

        // When optimization disabled, preserves prompt_tokens as-is
        var requestDisabled = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "deepseek", Kind = "openai", BaseUrl = "https://api.deepseek.com" },
            Model = new ModelConfig { Id = "deepseek-chat" },
            OptimizeDeepSeek = false,
            Messages = [ChatMessage.User("test")],
        };
        var disjointDisabled = DeepSeekOptimizationPolicy.DisjointInputTokens(1000, 800, requestDisabled);
        Assert.Equal(1000, disjointDisabled);
    }

    [Fact]
    public void OpenAiCompletion_DeepSeekOptimization_SetsDisjointInputTokens()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "deepseek", Kind = "openai", BaseUrl = "https://api.deepseek.com" },
            Model = new ModelConfig { Id = "deepseek-chat" },
            OptimizeDeepSeek = true,
            Messages = [ChatMessage.User("test")],
        };

        var responseJson = JsonNode.Parse("""
            {
                "choices": [{ "message": { "role": "assistant", "content": "hello" }, "finish_reason": "stop" }],
                "usage": {
                    "prompt_tokens": 1200,
                    "completion_tokens": 50,
                    "prompt_cache_hit_tokens": 1000
                }
            }
            """);

        var completion = OpenAiCompatibleClient.ParseCompletion(responseJson, "deepseek", request);
        Assert.Equal(200, completion.Usage.InputTokens);
        Assert.Equal(1200, completion.Usage.TotalInputTokens);
        Assert.Equal(1000, completion.Usage.CachedInputTokens);
        Assert.Equal(50, completion.Usage.OutputTokens);
    }

    [Fact]
    public void AnthropicBody_MapsMultipleImagesToBase64ContentParts()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "anthropic", Kind = "anthropic", BaseUrl = "https://example.test" },
            Model = new ModelConfig { Id = "vision-model" },
            Messages =
            [
                ChatMessage.User("分别描述",
                [
                    new ChatImageAttachment("first", "first.jpg", "image/jpeg", "AQID", 3),
                    new ChatImageAttachment("second", "second.gif", "image/gif", "BAUG", 3),
                ]),
            ],
        };

        var body = AnthropicClient.BuildBody(request);
        var content = body["messages"]![0]!["content"]!.AsArray();
        Assert.Equal(3, content.Count);
        Assert.Equal("image", content[0]!["type"]!.GetValue<string>());
        Assert.Equal("image/jpeg", content[0]!["source"]!["media_type"]!.GetValue<string>());
        Assert.Equal("AQID", content[0]!["source"]!["data"]!.GetValue<string>());
        Assert.Equal("image/gif", content[1]!["source"]!["media_type"]!.GetValue<string>());
        Assert.Equal("text", content[2]!["type"]!.GetValue<string>());
        Assert.Equal("分别描述", content[2]!["text"]!.GetValue<string>());
        Assert.False(body["stream"]!.GetValue<bool>());
    }

    [Fact]
    public void OpenAiNonStreamingResponse_ParsesVisionTextThinkingToolsAndUsage()
    {
        var response = System.Text.Json.Nodes.JsonNode.Parse("""
            {
              "choices": [{
                "finish_reason": "stop",
                "message": {
                  "content": "图中是一只猫。",
                  "reasoning_content": "检查图像主体",
                  "tool_calls": [{"id":"call_1","function":{"name":"lookup","arguments":"{\"q\":\"cat\"}"}}]
                }
              }],
              "usage": {"prompt_tokens": 120, "completion_tokens": 18, "prompt_tokens_details": {"cached_tokens": 20}}
            }
            """);

        var completion = OpenAiCompatibleClient.ParseCompletion(response, "vision");

        Assert.Equal("图中是一只猫。", completion.Text);
        Assert.Equal("检查图像主体", completion.Thinking);
        Assert.Equal("stop", completion.FinishReason);
        Assert.Equal("lookup", Assert.Single(completion.ToolCalls).Name);
        Assert.Equal(120, completion.Usage.TotalInputTokens);
        Assert.Equal(20, completion.Usage.CachedInputTokens);
        Assert.Equal(18, completion.Usage.OutputTokens);
    }

    [Fact]
    public void AnthropicNonStreamingResponse_ParsesVisionTextThinkingToolsAndUsage()
    {
        var response = System.Text.Json.Nodes.JsonNode.Parse("""
            {
              "type": "message",
              "content": [
                {"type":"thinking","thinking":"检查图像主体"},
                {"type":"text","text":"图中是一只猫。"},
                {"type":"tool_use","id":"tool_1","name":"lookup","input":{"q":"cat"}}
              ],
              "stop_reason": "end_turn",
              "usage": {"input_tokens": 120, "output_tokens": 18, "cache_read_input_tokens": 20}
            }
            """);

        var completion = AnthropicClient.ParseCompletion(response, "vision");

        Assert.Equal("图中是一只猫。", completion.Text);
        Assert.Equal("检查图像主体", completion.Thinking);
        Assert.Equal("end_turn", completion.FinishReason);
        Assert.Equal("lookup", Assert.Single(completion.ToolCalls).Name);
        Assert.Equal(120, completion.Usage.InputTokens);
        Assert.Equal(140, completion.Usage.TotalInputTokens);
        Assert.Equal(20, completion.Usage.CachedInputTokens);
        Assert.Equal(18, completion.Usage.OutputTokens);
    }

    [Fact]
    public async Task OpenAiVisionResponse_FallsBackToSse_WhenGatewayIgnoresStreamFalse()
    {
        const string body = """
            data: {"choices":[{"delta":{"content":"图像已读取。"},"finish_reason":"stop"}]}

            data: [DONE]

            """;
        var client = new OpenAiCompatibleClient(new StubHttpFactory(body, "text/event-stream"));
        var request = VisionRequest("openai");
        LlmCompletion? completion = null;

        await foreach (var evt in client.StreamAsync(request, CancellationToken.None))
            if (evt is LlmCompleted done) completion = done.Completion;

        Assert.NotNull(completion);
        Assert.Equal("图像已读取。", completion.Text);
        Assert.Equal("stop", completion.FinishReason);
    }

    [Fact]
    public async Task AnthropicVisionResponse_FallsBackToSse_WhenGatewayIgnoresStreamFalse()
    {
        const string body = """
            event: message_start
            data: {"type":"message_start","message":{"usage":{"input_tokens":5}}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"图像已读取。"}}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}

            event: message_stop
            data: {"type":"message_stop"}

            """;
        var client = new AnthropicClient(new StubHttpFactory(body, "text/event-stream"));
        var request = VisionRequest("anthropic");
        LlmCompletion? completion = null;

        await foreach (var evt in client.StreamAsync(request, CancellationToken.None))
            if (evt is LlmCompleted done) completion = done.Completion;

        Assert.NotNull(completion);
        Assert.Equal("图像已读取。", completion.Text);
        Assert.Equal("end_turn", completion.FinishReason);
    }

    [Fact]
    public void AnthropicBody_AddsCacheCheckpoints_ToStableSystemAndTools()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "anthropic", Kind = "anthropic", BaseUrl = "https://example.test" },
            Model = new ModelConfig
            {
                Id = "model",
                Capabilities = new ModelCapabilities { ToolCalling = true },
            },
            System = "stable system prompt",
            Messages = [ChatMessage.User("hello")],
            Tools =
            [
                new ToolDefinition("read_file", "Read a file", new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "object",
                }),
            ],
        };

        var body = AnthropicClient.BuildBody(request);
        var system = body["system"]!.AsArray();
        Assert.Equal("ephemeral", system[0]!["cache_control"]!["type"]!.GetValue<string>());
        var tools = body["tools"]!.AsArray();
        Assert.Equal("ephemeral", tools[0]!["cache_control"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void AnthropicBody_CacheCheckpoints_CanBeDisabledForCompatibleEndpoints()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig
            {
                Id = "compatible",
                Kind = "anthropic",
                BaseUrl = "https://example.test",
                PromptCaching = false,
            },
            Model = new ModelConfig { Id = "model" },
            System = "system prompt",
            Messages = [ChatMessage.User("hello")],
        };

        var body = AnthropicClient.BuildBody(request);
        Assert.Equal("system prompt", body["system"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(ReasoningLevel.XHigh)]
    [InlineData(ReasoningLevel.Ultra)]
    public void DeepSeek_LegacyXHighAndUltra_MapToMax(ReasoningLevel requested)
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig
            {
                Id = "deepseek",
                Kind = "openai",
                BaseUrl = "https://api.deepseek.test/v1",
            },
            Model = new ModelConfig
            {
                Id = "deepseek-v4-pro",
            },
            Messages = [ChatMessage.User("think")],
            ReasoningLevel = requested,
            EnableThinking = true,
        };

        var ordinary = ModelCapabilityResolver.ResolveReasoning(request.Provider, request.Model).OrdinaryLevels;
        Assert.Equal([ReasoningLevel.None, ReasoningLevel.Low, ReasoningLevel.High, ReasoningLevel.Max], ordinary);
        Assert.Equal(ReasoningLevel.Max,
            ReasoningLevelAdapter.Normalize(request.Provider, request.Model, requested));
        Assert.Equal("max",
            OpenAiCompatibleClient.BuildBody(request)["reasoning_effort"]?.GetValue<string>());
    }

    [Theory]
    [InlineData(ReasoningLevel.None, ReasoningLevel.Auto)]
    [InlineData(ReasoningLevel.Low, ReasoningLevel.Low)]
    [InlineData(ReasoningLevel.Medium, ReasoningLevel.Low)]
    [InlineData(ReasoningLevel.Max, ReasoningLevel.High)]
    [InlineData(ReasoningLevel.XHigh, ReasoningLevel.High)]
    [InlineData(ReasoningLevel.Ultra, ReasoningLevel.High)]
    public void ReasoningNormalization_UsesNearestLevelInExactSet(ReasoningLevel requested, ReasoningLevel expected)
    {
        var provider = new ProviderConfig { Id = "gateway" };
        var model = new ModelConfig
        {
            Id = "gpt-5",
            Capabilities = new ModelCapabilities
            {
                SupportedReasoningLevels = [ReasoningLevel.Ultra, ReasoningLevel.High, ReasoningLevel.Low],
            },
        };

        model.CatalogCapabilities = new() { SupportsReasoning = false };
        Assert.Equal(new[] { ReasoningLevel.Ultra, ReasoningLevel.High, ReasoningLevel.Low },
            model.Capabilities.SupportedReasoningLevels);
        Assert.Equal(expected, ReasoningLevelAdapter.Normalize(provider, model, requested));
    }

    [Fact]
    public void DeepSeek_UsesExactLevelsAndRetainsFamilyWireValues()
    {
        var provider = new ProviderConfig { Id = "deepseek" };
        var model = new ModelConfig
        {
            Id = "deepseek-reasoner",
            Capabilities = new ModelCapabilities
            {
                SupportedReasoningLevels = [ReasoningLevel.Low, ReasoningLevel.Ultra],
            },
        };
        var request = new LlmRequest
        {
            Provider = provider,
            Model = model,
            Messages = [ChatMessage.User("think")],
            OptimizeDeepSeek = true,
            EnableThinking = true,
            ReasoningLevel = ReasoningLevel.Medium,
            MaxTokens = 16_384,
        };

        Assert.Equal(ReasoningLevel.Low, ReasoningLevelAdapter.Normalize(provider, model, request.ReasoningLevel));
        var openAi = OpenAiCompatibleClient.BuildBody(request);
        Assert.Equal("low", openAi["reasoning_effort"]!.GetValue<string>());
        Assert.Equal(16_384, openAi["max_tokens"]!.GetValue<int>());
        Assert.Equal("low", AnthropicClient.BuildBody(request)["output_config"]!["effort"]!.GetValue<string>());

        provider.ReasoningEffortMap = new() { ["max"] = "max" };
        model.Capabilities.SupportedReasoningLevels = [];
        Assert.Empty(model.Capabilities.SupportedReasoningLevels);
        openAi = OpenAiCompatibleClient.BuildBody(request);
        Assert.False(openAi.ContainsKey("reasoning_effort"));
        Assert.False(openAi.ContainsKey("thinking"));
        var anthropic = AnthropicClient.BuildBody(request);
        Assert.False(anthropic.ContainsKey("output_config"));
        Assert.False(anthropic.ContainsKey("thinking"));
    }

    [Fact]
    public void OpenAiReasoning_UsesProviderMapping_AfterModelCapabilityNormalization()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig
            {
                Id = "custom",
                Kind = "openai",
                BaseUrl = "https://example.test/v1",
                ReasoningEffortMap = new Dictionary<string, string> { ["max"] = "provider-extreme", ["ultra"] = "invalid" },
            },
            Model = new ModelConfig
            {
                Id = "reasoner",
                Capabilities = new ModelCapabilities
                {
                    SupportedReasoningLevels = [ReasoningLevel.XHigh, ReasoningLevel.Max],
                },
            },
            Messages = [ChatMessage.User("think")],
            ReasoningLevel = ReasoningLevel.Ultra,
        };

        Assert.Equal("provider-extreme",
            OpenAiCompatibleClient.BuildBody(request)["reasoning_effort"]!.GetValue<string>());
    }

    [Fact]
    public void AnthropicReasoning_MapsNeutralLevelToBudget()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "anthropic", Kind = "anthropic", BaseUrl = "https://example.test" },
            Model = new ModelConfig
            {
                Id = "claude",
                MaxOutput = 64_000,
                Capabilities = new ModelCapabilities
                {
                    SupportedReasoningLevels = [ReasoningLevel.High, ReasoningLevel.Max],
                },
            },
            Messages = [ChatMessage.User("think")],
            EnableThinking = true,
            ThinkingBudgetTokens = 4_096,
            ReasoningLevel = ReasoningLevel.High,
        };

        var body = AnthropicClient.BuildBody(request);
        Assert.Equal(8_192, body["thinking"]!["budget_tokens"]!.GetValue<int>());
    }

    [Fact]
    public void CapabilityResolver_InfersFamilyLevels_AndIsConservativeForUnknownModels()
    {
        var gateway = new ProviderConfig { Id = "gw", Kind = "openai", BaseUrl = "https://gw.test/v1" };
        var anthropic = new ProviderConfig { Id = "anthropic", Kind = "anthropic", BaseUrl = "https://api.anthropic.com" };
        var deepseek = new ProviderConfig { Id = "deepseek", Kind = "openai", BaseUrl = "https://api.deepseek.com" };

        Assert.Equal([ReasoningLevel.None, ReasoningLevel.Low, ReasoningLevel.Medium, ReasoningLevel.High],
            Resolve(gateway, "gpt-5.1"));
        Assert.Equal([ReasoningLevel.Low, ReasoningLevel.Medium, ReasoningLevel.High],
            Resolve(gateway, "o3"));
        Assert.Contains(ReasoningLevel.Max, Resolve(anthropic, "claude-sonnet-4-5"));
        Assert.Empty(Resolve(gateway, "claude-sonnet-4-5"));
        Assert.Equal([ReasoningLevel.None, ReasoningLevel.Low, ReasoningLevel.High, ReasoningLevel.Max],
            Resolve(deepseek, "deepseek-v4-pro"));
        Assert.Equal([ReasoningLevel.Minimal, ReasoningLevel.Low, ReasoningLevel.Medium, ReasoningLevel.High],
            Resolve(gateway, "gemini-2.5-pro"));
        Assert.Empty(Resolve(gateway, "gpt-5-unverified"));
        Assert.Empty(Resolve(gateway, "mystery-model"));

        static IReadOnlyList<ReasoningLevel> Resolve(ProviderConfig provider, string id) =>
            ModelCapabilityResolver.ResolveReasoning(provider, new ModelConfig { Id = id }).OrdinaryLevels;
    }

    [Fact]
    public async Task FetchModelDetails_PersistsCatalogDeclarationsSeparately()
    {
        var models = await NewManager(new StubHttpFactory("""
            {"data":[{"id":"gpt-5.2"},{"id":"vendor-model","supported_parameters":["tools",{},"reasoning"]},
               {"id":"deepseek-v4-pro","effort":{"supported_levels":["low","high","max"],"default_level":"high"}},
               {"id":"custom","capabilities":{"reasoning":{"supported_levels":["max","high","xhigh","ultra"],"default":"high"}}},
               {"id":"plain-model"}]}
            """)).FetchModelDetailsAsync(_store.Config.Providers[0]);

        var provider = _store.Config.Providers[0];
        var gpt = models.Single(model => model.Id == "gpt-5.2");
        Assert.Contains(ReasoningLevel.XHigh, ModelCapabilityResolver.ResolveReasoning(provider, gpt).OrdinaryLevels);
        var vendor = models.Single(model => model.Id == "vendor-model");
        Assert.True(vendor.CatalogCapabilities!.SupportsReasoning);
        Assert.Empty(ModelCapabilityResolver.ResolveReasoning(provider, vendor).OrdinaryLevels);
        Assert.Null(vendor.SubAgentEnabled);
        var deepSeek = models.Single(model => model.Id == "deepseek-v4-pro");
        Assert.Equal([ReasoningLevel.None, ReasoningLevel.Low, ReasoningLevel.High, ReasoningLevel.Max],
            ModelCapabilityResolver.ResolveReasoning(provider, deepSeek).OrdinaryLevels);
        Assert.Equal(ReasoningLevel.High, ModelCapabilityResolver.ResolveChildDefault(provider, deepSeek));
        var custom = models.Single(model => model.Id == "custom");
        Assert.Null(custom.Capabilities.SupportedReasoningLevels);
        Assert.Equal([ReasoningLevel.High, ReasoningLevel.XHigh, ReasoningLevel.Max],
            ModelCapabilityResolver.ResolveReasoning(provider, custom).OrdinaryLevels);
        Assert.Equal(ReasoningLevel.High, ModelCapabilityResolver.ResolveChildDefault(provider, custom));
        Assert.Null(models.Single(model => model.Id == "plain-model").CatalogCapabilities);
    }

    [Fact]
    public void OpenAiBody_ClampsFamilyLevelsAndOmitsEffortForUnknownModels()
    {
        var provider = new ProviderConfig { Id = "gw", Kind = "openai", BaseUrl = "https://gw.test/v1" };

        var gpt = new ModelConfig { Id = "gpt-5.1" };
        var reasoningBody = OpenAiCompatibleClient.BuildBody(new LlmRequest
        {
            Provider = provider,
            Model = gpt,
            Messages = [ChatMessage.User("hi")],
            ReasoningLevel = ReasoningLevel.Ultra,
        });
        Assert.Equal("high", reasoningBody["reasoning_effort"]!.GetValue<string>());

        var unknown = new ModelConfig { Id = "mystery-model" };
        var plainBody = OpenAiCompatibleClient.BuildBody(new LlmRequest
        {
            Provider = provider,
            Model = unknown,
            Messages = [ChatMessage.User("hi")],
            ReasoningLevel = ReasoningLevel.High,
        });
        Assert.Null(plainBody["reasoning_effort"]);
    }

    [Fact]
    public void OpenAiBody_XaiGrok_UsesBinaryEffortLadder()
    {
        var provider = new ProviderConfig { Id = "xai", Kind = "openai", BaseUrl = "https://api.x.ai/v1" };
        var model = new ModelConfig { Id = "grok-3-mini" };
        Assert.Equal([ReasoningLevel.Low, ReasoningLevel.High], ModelCapabilityResolver.ResolveReasoning(provider, model).OrdinaryLevels);

        var body = OpenAiCompatibleClient.BuildBody(new LlmRequest
        {
            Provider = provider,
            Model = model,
            Messages = [ChatMessage.User("hi")],
            ReasoningLevel = ReasoningLevel.Ultra,
        });

        Assert.Equal("high", body["reasoning_effort"]!.GetValue<string>());
    }

    [Fact]
    public void OpenAiBody_ExplicitProviderMap_RequiresAConfirmedModelCapability()
    {
        var provider = new ProviderConfig
        {
            Id = "gw",
            Kind = "openai",
            BaseUrl = "https://gw.test/v1",
            ReasoningEffortMap = new Dictionary<string, string> { ["high"] = "high" },
        };
        var model = new ModelConfig { Id = "mystery-model" };
        var body = OpenAiCompatibleClient.BuildBody(new LlmRequest
        {
            Provider = provider,
            Model = model,
            Messages = [ChatMessage.User("hi")],
            ReasoningLevel = ReasoningLevel.High,
        });
        Assert.False(body.ContainsKey("reasoning_effort"));
    }

    [Fact]
    public void AnthropicReasoning_LongThinkingUsesNearlyTheWholeOutputWindow()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "anthropic", Kind = "anthropic", BaseUrl = "https://example.test" },
            Model = new ModelConfig
            {
                Id = "claude",
                MaxOutput = 64_000,
                Capabilities = new ModelCapabilities
                {
                    SupportedReasoningLevels = [ReasoningLevel.High, ReasoningLevel.Max],
                },
            },
            Messages = [ChatMessage.User("think")],
            EnableThinking = true,
            ThinkingBudgetTokens = 16_384,
            ReasoningLevel = ReasoningLevel.Ultra,
        };

        var body = AnthropicClient.BuildBody(request);
        // 16_384 × 16 would be 262_144; the budget is capped only by max_tokens minus a
        // small answer reserve, so a long reasoning phase is never cut off at half.
        Assert.Equal(64_000 - 4_096, body["thinking"]!["budget_tokens"]!.GetValue<int>());
    }

    [Fact]
    public void AnthropicReasoning_SmallOutputWindow_StillReservesRoomForAnswer()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "anthropic", Kind = "anthropic", BaseUrl = "https://example.test" },
            Model = new ModelConfig
            {
                Id = "claude-small",
                MaxOutput = 8_192,
                Capabilities = new ModelCapabilities
                {
                    SupportedReasoningLevels = [ReasoningLevel.High],
                },
            },
            Messages = [ChatMessage.User("think")],
            EnableThinking = true,
            ThinkingBudgetTokens = 16_384,
            ReasoningLevel = ReasoningLevel.High,
        };

        var body = AnthropicClient.BuildBody(request);
        // min(16_384 × 2, 8_192 - 2_048) → 6_144
        Assert.Equal(6_144, body["thinking"]!["budget_tokens"]!.GetValue<int>());
    }

    [Fact]
    public void Candidates_WorkspaceOverride_BeatsConfig_ThenFallback()
    {
        _store.Config.Provider = "alpha";
        _store.Config.Model = "small";
        _store.Config.Routing.Fallback = ["beta/tiny"];

        var manager = NewManager();
        var workspace = new WorkspaceConfig { Model = "alpha/big" };

        var chain = manager.BuildCandidates(workspace).Select(m => m.Ref).ToList();
        Assert.Equal(["alpha/big", "alpha/small", "beta/tiny"], chain);

        // Without the workspace override the config model leads.
        chain = manager.BuildCandidates(null).Select(m => m.Ref).ToList();
        Assert.Equal(["alpha/small", "beta/tiny"], chain);
    }

    [Fact]
    public void Candidates_FallBackToAllModels_WhenNothingConfigured()
    {
        var manager = NewManager();
        var chain = manager.BuildCandidates(null);
        Assert.NotEmpty(chain);
        Assert.Equal("alpha/big", chain[0].Ref); // provider priority order
    }

    [Fact]
    public void CircuitBreaker_Opens_AfterThreshold_AndRecovers()
    {
        var retry = new RetryConfig { CircuitBreakThreshold = 2, CircuitCooldownSeconds = 60 };
        var breaker = new CircuitBreaker(retry);

        Assert.False(breaker.IsOpen("x/y"));
        breaker.RecordFailure("x/y");
        Assert.False(breaker.IsOpen("x/y"));
        breaker.RecordFailure("x/y");
        Assert.True(breaker.IsOpen("x/y"));

        breaker.RecordSuccess("x/y");
        Assert.False(breaker.IsOpen("x/y"));
    }

    [Fact]
    public void BuildCandidates_RespectsInjectedSharedCircuitBreaker()
    {
        // The daemon injects one process-wide breaker into every turn runtime; an
        // opened circuit must be respected by a manager built around that breaker.
        var breaker = new CircuitBreaker(new RetryConfig { CircuitBreakThreshold = 1, CircuitCooldownSeconds = 60 });
        breaker.RecordFailure("alpha/big");

        var candidates = NewManager(breaker: breaker).BuildCandidates();

        Assert.DoesNotContain(candidates, candidate => candidate.Ref == "alpha/big");
        Assert.Contains(candidates, candidate => candidate.Ref == "beta/big");
    }

    [Fact]
    public void Di_LastWins_WhenDaemonOverridesHttpFactoryAndBreaker()
    {
        // The daemon registers process-wide instances AFTER AddSeekClawRuntime; the
        // container must resolve those instances for the turn runtime's providers.
        var breaker = new CircuitBreaker(new RetryConfig { CircuitBreakThreshold = 1, CircuitCooldownSeconds = 60 });
        breaker.RecordFailure("alpha/big");

        var services = new ServiceCollection()
            .AddSeekClawRuntime()
            .AddSingleton<IConfigStore>(_store)
            .AddSingleton(new SeekClawDatabase(Path.Combine(_dir, "di.db")))
            .AddSingleton<ILlmHttpFactory>(new LlmHttpFactory())
            .AddSingleton(breaker)
            .BuildServiceProvider();

        var manager = services.GetRequiredService<IProviderManager>();
        Assert.DoesNotContain(manager.BuildCandidates(), candidate => candidate.Ref == "alpha/big");
        Assert.Contains(manager.BuildCandidates(), candidate => candidate.Ref == "beta/big");
    }

    [Fact]
    public void ComputeCost_UsesPerMillionPricing()
    {
        var model = new ModelConfig { InputPricePerMTok = 3, OutputPricePerMTok = 15 };
        var cost = ProviderManager.ComputeCost(model, new TokenUsage(1_000_000, 200_000));
        Assert.Equal(3m + 3m, cost); // 3 for input + 15*0.2 for output
    }

    [Fact]
    public void UsageTracker_Records_AndAggregates()
    {
        var tracker = new UsageTracker(new EventBus(), Path.Combine(_dir, "usage.jsonl"));
        tracker.Record(new UsageEntry { Provider = "p", Model = "m", InputTokens = 100, TotalInputTokens = 140, CachedInputTokens = 40, OutputTokens = 50, Cost = 0.01m, ElapsedMs = 120, Success = true });
        tracker.Record(new UsageEntry { Provider = "p", Model = "m", InputTokens = 200, TotalInputTokens = 260, CachedInputTokens = 60, OutputTokens = 100, Cost = 0.02m, ElapsedMs = 80, Success = false });

        var aggregate = Assert.Single(tracker.Aggregate());
        Assert.Equal(2, aggregate.Calls);
        Assert.Equal(1, aggregate.Failures);
        Assert.Equal(300, aggregate.InputTokens);
        Assert.Equal(400, aggregate.TotalInputTokens);
        Assert.Equal(100, aggregate.CachedInputTokens);
        Assert.Equal(150, aggregate.OutputTokens);
        Assert.Equal(0.03m, aggregate.Cost);
        Assert.Equal(0.5, aggregate.SuccessRate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamAsync_ReasoningParameterRejection_RetriesAndDoesNotRewriteConfiguration(bool exactLevels)
    {
        var store = _store;
        store.Config.Routing.Retry.MaxAttempts = 1;
        store.Config.Provider = "alpha";
        store.Config.Model = "big";
        var model = store.Config.Providers[0].Models[0];
        store.Config.Providers[0].BaseUrl = $"https://{Guid.NewGuid():N}.test/v1";
        model.Id = "gpt-5.1"; // A verified rule must be used for the coarse legacy declaration.
        store.Config.Model = model.Id;
        model.Capabilities = exactLevels
            ? new ModelCapabilities
            {
                SupportedReasoningLevels = [ReasoningLevel.Low, ReasoningLevel.High],
                DefaultReasoningLevel = ReasoningLevel.High,
                JsonMode = true,
            }
            : new ModelCapabilities
            {
                Thinking = true,
                Reasoning = true,
                MaxReasoningLevel = ReasoningLevel.High,
                JsonMode = true,
            };

        store.Save();
        var client = new RejectReasoningOnceClient();
        var manager = NewManagerWithClients(store, _registry, Path.Combine(_dir, "usage-reasoning.jsonl"), client);
        var request = new LlmRequest
        {
            Provider = store.Config.Providers[0],
            Model = model,
            Messages = [ChatMessage.User("hi")],
            ReasoningLevel = ReasoningLevel.High,
        };

        var text = "";
        var ex = await Record.ExceptionAsync(async () =>
        {
            await foreach (var evt in manager.StreamAsync(_ => request, null, CancellationToken.None))
                if (evt is LlmCompleted done) text = done.Completion.Text;
        });

        Assert.Null(ex);
        Assert.Equal("ok", text);
        Assert.Equal(2, client.Calls);
        Assert.Equal(ReasoningCapabilitySource.Rejected, ModelCapabilityResolver.ResolveReasoning(request.Provider, model).Source);
        store.Reload();
        var reloadedProvider = store.Config.FindProvider("alpha")!;
        var reloadedModel = reloadedProvider.Models[0];
        var persisted = reloadedModel.Capabilities;
        Assert.Equal(model.Capabilities.SupportedReasoningLevels, persisted.SupportedReasoningLevels);
        Assert.Equal(model.Capabilities.DefaultReasoningLevel, persisted.DefaultReasoningLevel);
        Assert.Equal(model.Capabilities.Reasoning, persisted.Reasoning);
        Assert.Equal(model.Capabilities.Thinking, persisted.Thinking);
        Assert.True(persisted.JsonMode);
        var isolatedManager = NewManagerWithClients(store, new ModelRegistry(store), Path.Combine(_dir, "usage-isolated.jsonl"), client);
        await foreach (var _ in isolatedManager.StreamAsync(candidate => request with
            { Provider = candidate.Provider, Model = candidate.Model }, null, CancellationToken.None)) { }
        Assert.Equal(3, client.Calls);
        Assert.Equal(ReasoningCapabilitySource.BuiltIn,
            ModelCapabilityResolver.ResolveReasoning(reloadedProvider, new ModelConfig { Id = "gpt-5.2" }).Source);
        var differentEndpoint = new ProviderConfig { Id = reloadedProvider.Id, BaseUrl = "https://another.test/v1" };
        Assert.NotEqual(ReasoningCapabilitySource.Rejected, ModelCapabilityResolver.ResolveReasoning(differentEndpoint, reloadedModel).Source);
        ModelCapabilityResolver.ClearReasoningRejections(reloadedProvider, reloadedModel.Id);
        Assert.Equal("high", ReasoningLevelAdapter.OpenAiEffort(request with { Provider = reloadedProvider, Model = reloadedModel }));
    }

    [Fact]
    public async Task StreamAsync_ContinuesPastNonRetryableFallbackFailure()
    {
        var store = _store;
        store.Config.Routing.Retry.MaxAttempts = 1;
        store.Config.Routing.Fallback = ["beta/tiny", "gamma/ok"];
        store.Config.Provider = "alpha";
        store.Config.Model = "big";
        store.Config.Providers.Add(new ProviderConfig
        {
            Id = "gamma", Kind = "gamma", BaseUrl = "https://gamma.test", Priority = 2,
            Models = [new ModelConfig { Id = "ok" }],
        });

        var manager = NewManagerWithClients(
            store, _registry, Path.Combine(_dir, "usage2.jsonl"),
            new StubLlmClient("openai", new LlmException("local server failed", 500, retryable: true)),
            new StubLlmClient("anthropic", new LlmException("HTTP 401: x-api-key header is required", 401, retryable: false)),
            new StubLlmClient("gamma", null, new LlmCompleted(new LlmCompletion { Text = "ok" })));

        var request = new LlmRequest
        {
            Provider = store.Config.Providers[0],
            Model = store.Config.Providers[0].Models[0],
            Messages = [ChatMessage.User("hi")],
        };

        var text = "";
        var ex = await Record.ExceptionAsync(async () =>
        {
            await foreach (var evt in manager.StreamAsync(_ => request, null, CancellationToken.None))
                if (evt is LlmCompleted done) text = done.Completion.Text;
        });

        // A non-retryable rejection by a fallback candidate must not abort the chain:
        // the working third candidate still completes the stream.
        Assert.Null(ex);
        Assert.Equal("ok", text);
    }

    [Fact]
    public async Task StreamAsync_AllCandidatesFailed_AggregatesEveryModelError()
    {
        var store = _store;
        store.Config.Routing.Retry.MaxAttempts = 1;
        store.Config.Routing.Fallback = ["beta/tiny"];
        store.Config.Provider = "alpha";
        store.Config.Model = "big";

        var manager = NewManagerWithClients(
            store, _registry, Path.Combine(_dir, "usage3.jsonl"),
            new StubLlmClient("openai", new LlmException("local server exploded", 500, retryable: true)),
            new StubLlmClient("anthropic", new LlmException("HTTP 401: x-api-key header is required", 401, retryable: false)));

        var request = new LlmRequest
        {
            Provider = store.Config.Providers[0],
            Model = store.Config.Providers[0].Models[0],
            Messages = [ChatMessage.User("hi")],
        };

        var ex = await Record.ExceptionAsync(async () =>
        {
            await foreach (var _ in manager.StreamAsync(_ => request, null, CancellationToken.None)) { }
        });

        // The final error must explain every attempted model, the active model first,
        // instead of surfacing only the last fallback's confusing 401.
        var aggregate = Assert.IsType<LlmException>(ex);
        Assert.Contains("alpha/big", aggregate.Message);
        Assert.Contains("local server exploded", aggregate.Message);
        Assert.Contains("beta/tiny", aggregate.Message);
        Assert.Contains("HTTP 401: x-api-key header is required", aggregate.Message);
    }

    [Fact]
    public async Task StreamAsync_FailoverDisabled_StopsAfterActiveModelFails()
    {
        var store = _store;
        store.Config.Routing.FailoverEnabled = false;
        store.Config.Routing.Retry.MaxAttempts = 1;
        store.Config.Routing.Fallback = ["beta/tiny"];
        store.Config.Provider = "alpha";
        store.Config.Model = "big";

        var alpha = new StubLlmClient("openai", new LlmException("local server exploded", 500, retryable: true));
        var beta = new StubLlmClient("anthropic", new LlmException("HTTP 401: x-api-key header is required", 401, retryable: false));
        var manager = NewManagerWithClients(store, _registry, Path.Combine(_dir, "usage5.jsonl"), alpha, beta);

        var request = new LlmRequest
        {
            Provider = store.Config.Providers[0],
            Model = store.Config.Providers[0].Models[0],
            Messages = [ChatMessage.User("hi")],
        };

        var ex = await Record.ExceptionAsync(async () =>
        {
            await foreach (var _ in manager.StreamAsync(_ => request, null, CancellationToken.None)) { }
        });

        // With failover disabled only the active model is tried; the turn stops with the
        // real error and the fallback provider is never contacted.
        Assert.NotNull(ex);
        Assert.Equal("local server exploded", ex.Message);
        Assert.Equal(1, alpha.Calls);
        Assert.Equal(0, beta.Calls);
    }

    [Fact]
    public async Task StreamAsync_ActiveModelNonRetryableError_SurfacesImmediately()
    {
        var store = _store;
        store.Config.Routing.Retry.MaxAttempts = 1;
        store.Config.Routing.Fallback = ["beta/tiny"];
        store.Config.Provider = "alpha";
        store.Config.Model = "big";

        var manager = NewManagerWithClients(
            store, _registry, Path.Combine(_dir, "usage4.jsonl"),
            new StubLlmClient("openai", new LlmException("HTTP 401: bad key", 401, retryable: false)),
            new StubLlmClient("anthropic", new LlmException("HTTP 401: x-api-key header is required", 401, retryable: false)));

        var request = new LlmRequest
        {
            Provider = store.Config.Providers[0],
            Model = store.Config.Providers[0].Models[0],
            Messages = [ChatMessage.User("hi")],
        };

        var ex = await Record.ExceptionAsync(async () =>
        {
            await foreach (var _ in manager.StreamAsync(_ => request, null, CancellationToken.None)) { }
        });

        // A non-retryable failure of the model the user actually selected is the real
        // problem; it must be reported directly instead of being hidden by failover.
        Assert.NotNull(ex);
        Assert.Equal("HTTP 401: bad key", ex.Message);
    }

    [Fact]
    public void BuildCandidates_FailoverDisabled_DoesNotSwitchWhenActiveCircuitIsOpen()
    {
        _store.Config.Provider = "alpha";
        _store.Config.Model = "big";
        _store.Config.Routing.Fallback = ["beta/tiny"];
        _store.Config.Routing.FailoverEnabled = false;

        var breaker = new CircuitBreaker(new RetryConfig { CircuitBreakThreshold = 1, CircuitCooldownSeconds = 60 });
        breaker.RecordFailure("alpha/big");

        var candidates = NewManager(breaker: breaker).BuildCandidates();

        var single = Assert.Single(candidates);
        Assert.Equal("alpha/big", single.Ref);
    }

    [Theory]
    [InlineData("openai", 400, "application/json", false)]
    [InlineData("anthropic", 400, "application/json", false)]
    [InlineData("openai", 200, "application/json", false)]
    [InlineData("anthropic", 200, "application/json", false)]
    [InlineData("openai", 200, "text/event-stream", true)]
    [InlineData("anthropic", 200, "text/event-stream", true)]
    public async Task StreamPreparedAsync_SurfacesStructuredOverflowBeforeAnyRetryOrFailover(
        string protocol, int status, string mediaType, bool sse)
    {
        var active = _store.Config.Providers[0];
        active.Kind = protocol;
        var fallback = _store.Config.Providers[1];
        fallback.Kind = protocol == "openai" ? "anthropic" : "openai";
        _store.Config.Provider = active.Id;
        _store.Config.Model = "big";
        _store.Config.Routing.Fallback = ["beta/tiny"];
        _store.Config.Routing.Retry.MaxAttempts = 3;
        var payload = """
            {"type":"error","error":{"code":"context_length_exceeded","type":"invalid_request_error","param":"messages","message":"A provider-specific diagnostic."}}
            """;
        using var http = new CountingResponseFactory(status, mediaType, sse ? $"event: error\ndata: {payload}\n\n" : payload);
        ILlmClient adapter = protocol == "openai" ? new OpenAiCompatibleClient(http) : new AnthropicClient(http);
        var other = new StubLlmClient(fallback.Kind, null, new LlmCompleted(new LlmCompletion { Text = "unexpected" }));
        var manager = NewManagerWithClients(_store, _registry, Path.Combine(_dir, "overflow.jsonl"), adapter, other);
        var prepared = new List<string>();
        var ex = await Assert.ThrowsAsync<LlmContextOverflowException>(async () =>
        {
            await foreach (var _ in manager.StreamPreparedAsync(async (candidate, ct) =>
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                prepared.Add(candidate.Ref);
                return TestRequest(candidate);
            }, null, CancellationToken.None)) { }
        });

        Assert.Equal("alpha/big", ex.Candidate.Ref);
        Assert.Equal("context_length_exceeded", ex.ErrorCode);
        Assert.Equal("invalid_request_error", ex.ErrorType);
        Assert.Equal("messages", ex.ErrorParameter);
        Assert.Equal(status, ex.StatusCode);
        Assert.False(ex.Retryable);
        Assert.Equal(["alpha/big"], prepared);
        Assert.Equal(1, http.Calls);
        Assert.Equal(0, other.Calls);
    }

    [Theory]
    [InlineData("{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"prompt is too long: 201000 tokens > 200000 maximum\"}}", true)]
    [InlineData("{\"error\":{\"message\":\"This model's maximum context length is 8192 tokens. However, you requested 9000 tokens.\"}}", true)]
    [InlineData("{\"error\":{\"code\":\"invalid_request_error\",\"message\":\"Option 'context window' is unavailable.\"}}", false)]
    [InlineData("{\"error\":{\"message\":\"Too many tokens per minute.\"}}", false)]
    [InlineData("{\"error\":{\"message\":\"Request body is too large.\"}}", false)]
    public void ContextOverflowClassification_UsesSpecificLimitEvidence(string body, bool expected)
    {
        var error = LlmApiErrors.FromBody("test", 400, body, null);
        Assert.Equal(expected, LlmApiErrors.IsContextOverflow(error));
    }

    [Fact]
    public async Task StreamPreparedAsync_PreparesActualFallbackCandidateAndPropagatesItsOverflow()
    {
        _store.Config.Provider = "alpha";
        _store.Config.Model = "big";
        _store.Config.Routing.Fallback = ["beta/tiny"];
        _store.Config.Routing.Retry.MaxAttempts = 1;
        var alpha = new StubLlmClient("openai", new LlmException("transport unavailable"));
        var beta = new StubLlmClient("anthropic", new LlmException("overflow", 400) { ErrorCode = "context_length_exceeded" });
        var manager = NewManagerWithClients(_store, _registry, Path.Combine(_dir, "fallback.jsonl"), alpha, beta);
        var prepared = new List<(string Ref, int Window)>();
        var ex = await Assert.ThrowsAsync<LlmContextOverflowException>(async () =>
        {
            await foreach (var _ in manager.StreamPreparedAsync(async (candidate, ct) =>
            {
                await Task.Yield();
                prepared.Add((candidate.Ref, candidate.Capacity.ContextWindow));
                return TestRequest(candidate);
            }, null, CancellationToken.None)) { }
        });
        Assert.Equal([("alpha/big", 200_000), ("beta/tiny", 512_000)], prepared);
        Assert.Equal("beta/tiny", ex.Candidate.Ref);
        Assert.Equal(1, alpha.Calls);
        Assert.Equal(1, beta.Calls);
    }

    [Fact]
    public async Task StreamAsync_RetriesWhenRetryAfterDeadlineHasAlreadyElapsed()
    {
        _store.Config.Provider = "alpha";
        _store.Config.Model = "big";
        _store.Config.Routing.FailoverEnabled = false;
        _store.Config.Routing.Retry.MaxAttempts = 2;
        _store.Config.Routing.Retry.MaxDelaySeconds = 1;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(-1);
        var error = new LlmException("Rate limited", 429) { RetryAfter = TimeSpan.FromSeconds(30), RetryAt = deadline };
        var client = new StubLlmClient("openai", error);
        var manager = NewManagerWithClients(_store, _registry, Path.Combine(_dir, "retry-deadline.jsonl"), client);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var failure = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in manager.StreamAsync(TestRequest, null, cancellation.Token)) { }
        });
        Assert.Same(error, failure);
        Assert.Equal(2, client.Calls);
    }

    [Theory]
    [InlineData(400, "Unsupported parameter: reasoning_effort")]
    [InlineData(503, "retryable transport error")]
    public async Task StreamSingleAsync_UsesPinnedSingleSendWithoutCorrectionOrRetry(int status, string message)
    {
        var provider = _store.Config.Providers[0];
        provider.BaseUrl = $"https://{Guid.NewGuid():N}.test/v1";
        var model = provider.Models[0];
        model.Capabilities.SupportedReasoningLevels = [ReasoningLevel.High];
        var pinned = new ModelInfo(provider, model);
        _store.Config.Routing.Fallback = ["beta/tiny"];
        _store.Config.Routing.Retry.MaxAttempts = 3;
        using var http = new CountingResponseFactory(status, "application/json", new JsonObject
        {
            ["error"] = new JsonObject { ["message"] = message },
        }.ToJsonString());
        var fallback = new StubLlmClient("anthropic");
        var manager = NewManagerWithClients(_store, _registry, Path.Combine(_dir, "single.jsonl"), new OpenAiCompatibleClient(http), fallback);
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in manager.StreamSingleAsync(pinned, TestRequest(pinned), CancellationToken.None)) { }
        });
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(1, http.Calls);
        Assert.Equal(1, http.SingleSendClients);
        Assert.True(http.ConnectionClose);
        Assert.Equal(0, fallback.Calls);
        Assert.Equal(ReasoningCapabilitySource.Manual, ModelCapabilityResolver.ResolveReasoning(provider, model).Source);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task StreamSingleAsync_DoesNotFollowRedirectsOnTheWire(string protocol)
    {
        using var server = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var provider = _store.Config.Providers[0];
        provider.Kind = protocol;
        provider.BaseUrl = $"http://127.0.0.1:{port}/v1";
        var pinned = new ModelInfo(provider, provider.Models[0]);
        using var http = new LlmHttpFactory();
        ILlmClient adapter = protocol == "openai" ? new OpenAiCompatibleClient(http) : new AnthropicClient(http);
        var manager = NewManagerWithClients(_store, _registry, Path.Combine(_dir, "redirect.jsonl"), adapter);
        var reply = RespondAsync();
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in manager.StreamSingleAsync(pinned, TestRequest(pinned), timeout.Token)) { }
        });
        Assert.Equal(307, error.StatusCode);
        await reply;
        Assert.False(server.Pending());

        async Task RespondAsync()
        {
            using var socket = await server.AcceptTcpClientAsync(timeout.Token);
            using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, false, leaveOpen: true);
            Assert.StartsWith("POST /v1/", await reader.ReadLineAsync(timeout.Token));
            var contentLength = 0;
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } header)
                if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    contentLength = int.Parse(header.AsSpan("Content-Length:".Length));
            var body = new char[contentLength];
            Assert.Equal(contentLength, await reader.ReadBlockAsync(body, timeout.Token));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 307 Temporary Redirect\r\nLocation: /second-send\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), timeout.Token);
        }
    }

    private static LlmRequest TestRequest(ModelInfo candidate) => new()
    {
        Provider = candidate.Provider, Model = candidate.Model, Messages = [ChatMessage.User("test")],
        ReasoningLevel = ReasoningLevel.High,
    };

    private sealed class CountingResponseFactory(int status, string mediaType, string body) : ILlmHttpFactory, IDisposable
    {
        private readonly ResponseHandler _handler = new(status, mediaType, body);
        public int Calls => _handler.Calls;
        public bool? ConnectionClose => _handler.ConnectionClose;
        public int SingleSendClients { get; private set; }
        public HttpClient GetClient(ProviderConfig provider) => new(_handler, disposeHandler: false);
        public HttpClient GetSingleSendClient(ProviderConfig provider)
        {
            SingleSendClients++;
            return GetClient(provider);
        }

        public void Dispose() => _handler.Dispose();

        private sealed class ResponseHandler(int status, string mediaType, string body) : HttpMessageHandler
        {
            public int Calls { get; private set; }
            public bool? ConnectionClose { get; private set; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Calls++;
                ConnectionClose = request.Headers.ConnectionClose;
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
                {
                    Content = new StringContent(body, Encoding.UTF8, mediaType),
                });
            }
        }
    }

    private static ProviderManager NewManagerWithClients(
        ConfigStore store,
        ModelRegistry registry,
        string usageFile,
        params ILlmClient[] clients) => new(
        store,
        registry,
        new LlmClientFactory(clients),
        new LlmHttpFactory(),
        new UsageTracker(new EventBus(), usageFile),
        new EventBus());

    private sealed class StubLlmClient(string kind, LlmException? error = null, params LlmStreamEvent[] events) : ILlmClient
    {
        public int Calls { get; private set; }

        public string Kind => kind;

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            Calls++;
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            if (error is not null) throw error;
            foreach (var evt in events) yield return evt;
        }
    }

    /// <summary>Rejects the first request with a reasoning 400, then verifies the retry dropped it.</summary>
    private sealed class RejectReasoningOnceClient : ILlmClient
    {
        public int Calls { get; private set; }

        public string Kind => "openai";

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            Calls++;
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            var body = OpenAiCompatibleClient.BuildBody(request);
            if (Calls == 1)
            {
                Assert.Equal("high", body["reasoning_effort"]!.GetValue<string>());
                throw new LlmException(
                    "alpha returned HTTP 400: Unsupported parameter: reasoning_effort", 400, retryable: false);
            }

            Assert.False(body.ContainsKey("reasoning_effort"));
            yield return new LlmCompleted(new LlmCompletion { Text = "ok" });
        }
    }

[Fact]
    public void ToolArguments_ParsesValidJsonUnchanged()
    {
        var raw = """{"path": "a.txt", "content": "hello"}""";
        var (obj, json) = ToolArguments.Parse(raw);
        Assert.NotNull(obj);
        Assert.Equal(raw, json);
    }

    [Fact]
    public void ToolArguments_RepairsTruncatedJson()
    {
        // Cut off mid-string by the output-token cap.
        var (obj, json) = ToolArguments.Parse("""{"path": "a.txt", "content": "hello""");
        Assert.NotNull(obj);
        Assert.Equal("hello", obj!["content"]!.GetValue<string>());

        // Cut off mid-object with an open brace.
        var (obj2, json2) = ToolArguments.Parse("""{"a": {"b": 1""");
        Assert.NotNull(obj2);
        Assert.Equal(1, obj2!["a"]!["b"]!.GetValue<int>());
    }

    [Fact]
    public void ToolArguments_ExtractsBalancedObjectFromTrailingText()
    {
        var (obj, json) = ToolArguments.Parse("""{"a": 1} and some trailing notes""");
        Assert.NotNull(obj);
        Assert.Equal("""{"a": 1}""", json);
    }

    [Fact]
    public void ToolArguments_Unrecoverable_ReturnsEmptyObject()
    {
        var (obj, json) = ToolArguments.Parse("this is not json at all");
        Assert.Null(obj);
        Assert.Equal("{}", json);
        Assert.Equal("{}", ToolArguments.Sanitize("not json"));
        Assert.Equal("{}", ToolArguments.Sanitize(""));
    }

    [Fact]
    public void ExtractErrorMessage_HandlesStringErrorsAndNonObjectBodies()
    {
        Assert.Equal("plain message", OpenAiCompatibleClient.ExtractErrorMessage("""{"error": "plain message"}"""));
        Assert.Equal("nested", OpenAiCompatibleClient.ExtractErrorMessage("""{"error": {"message": "nested"}}"""));
        Assert.Equal("top", OpenAiCompatibleClient.ExtractErrorMessage("""{"message": "top"}"""));
        // A JSON array body must not throw "The node must be of type 'JsonObject'.".
        Assert.StartsWith("[", OpenAiCompatibleClient.ExtractErrorMessage("""["not","an","object"]"""));
    }

    [Fact]
    public void ParseCompletion_NonObjectRoot_ThrowsCleanLlmException()
    {
        var ex = Assert.Throws<LlmException>(() =>
            OpenAiCompatibleClient.ParseCompletion(JsonNode.Parse("""[1, 2]"""), "local"));
        Assert.Contains("invalid non-streaming response", ex.Message);
    }

    [Fact]
    public async Task StreamAsync_SkipsNonObjectSseFrames()
    {
        // Some gateways emit non-object frames (arrays, scalars) in the event stream;
        // they must be skipped instead of aborting the turn with a JsonNode type error.
        var body = "data: [1, 2]\n\ndata: \"scalar\"\n\ndata: [DONE]\n\n";
        var client = new OpenAiCompatibleClient(new StubHttpFactory(body, "text/event-stream"));
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "local", Kind = "openai", BaseUrl = "https://example.test", TimeoutSeconds = 10 },
            Model = new ModelConfig { Id = "m" },
            Messages = [ChatMessage.User("hi")],
        };

        LlmCompletion? completion = null;
        var ex = await Record.ExceptionAsync(async () =>
        {
            await foreach (var evt in client.StreamAsync(request, CancellationToken.None))
                if (evt is LlmCompleted done) completion = done.Completion;
        });

        Assert.Null(ex);
        Assert.NotNull(completion);
    }

    [Fact]
    public void BuildBody_SanitizesMalformedToolArguments()
    {
        var assistant = new ChatMessage
        {
            Role = ChatRole.Assistant,
            ToolCalls = [new ToolCallRequest("c1", "write_file", """{"path": "a.txt", "content": "oops""")],
        };
        var request = new LlmRequest
        {
            Provider = new ProviderConfig { Id = "local", Kind = "openai", BaseUrl = "https://example.test" },
            Model = new ModelConfig { Id = "m" },
            Messages = [assistant],
        };

        var body = OpenAiCompatibleClient.BuildBody(request);
        var arguments = body["messages"]![0]!["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>();
        Assert.NotNull(JsonNode.Parse(arguments) as JsonObject); // valid JSON in the outbound request
    }

    private static LlmRequest VisionRequest(string kind) => new()
    {
        Provider = new ProviderConfig
        {
            Id = $"{kind}-vision",
            Kind = kind,
            BaseUrl = "https://example.test",
            TimeoutSeconds = 10,
        },
        Model = new ModelConfig { Id = "vision-model" },
        Messages =
        [
            ChatMessage.User("描述图片",
            [
                new ChatImageAttachment("image", "image.png", "image/png", "AQID", 3),
            ]),
        ],
    };

    // Advance virtual transport time only when the parser requests the next chunk.
    // No worker scheduling or wall-clock sleeps can change these timeout scenarios.
    private sealed class TimedSseStream(FakeTimeProvider clock, params (TimeSpan Delay, string Text)[] chunks) : Stream
    {
        private int _nextChunk;
        private ReadOnlyMemory<byte> _pending;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return ValueTask.FromResult(0);
            if (_pending.IsEmpty)
            {
                if (_nextChunk == chunks.Length) return ValueTask.FromResult(0);
                var chunk = chunks[_nextChunk++];
                clock.Advance(chunk.Delay);
                cancellationToken.ThrowIfCancellationRequested();
                _pending = Encoding.UTF8.GetBytes(chunk.Text);
            }
            var count = Math.Min(buffer.Length, _pending.Length);
            _pending[..count].CopyTo(buffer);
            _pending = _pending[count..];
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void OpenAiCompatible_SplitsCollidingAndConcatenatedToolCalls()
    {
        var args = "{\"max_results\":8,\"query\":\"A\"}{\"max_results\":8,\"query\":\"B\"}";
        Assert.Equal(["{\"max_results\":8,\"query\":\"A\"}", "{\"max_results\":8,\"query\":\"B\"}"],
            ToolArguments.SplitConcatenatedJsonObjects(args));

        // Streaming case 1: relay emits two concatenated JSON objects on the same index/id.
        var accConcat = new OpenAiCompatibleClient.Accumulator();
        _ = accConcat.Consume(JsonNode.Parse("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"toolu_1","function":{"name":"web_search","arguments":"{\"max_results\":8,\"query\":\"A\"}"}}]}}]}""")).ToList();
        _ = accConcat.Consume(JsonNode.Parse("""{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"max_results\":8,\"query\":\"B\"}"}}]}}]}""")).ToList();
        var concatCompletion = accConcat.Build();
        Assert.Equal(2, concatCompletion.ToolCalls.Count);
        Assert.Equal(("toolu_1", "web_search", "{\"max_results\":8,\"query\":\"A\"}"),
            (concatCompletion.ToolCalls[0].Id, concatCompletion.ToolCalls[0].Name, concatCompletion.ToolCalls[0].ArgumentsJson));
        Assert.Equal(("toolu_1_2", "web_search", "{\"max_results\":8,\"query\":\"B\"}"),
            (concatCompletion.ToolCalls[1].Id, concatCompletion.ToolCalls[1].Name, concatCompletion.ToolCalls[1].ArgumentsJson));

        // Streaming case 2: relay reuses index 0 for a second distinct tool call id.
        var accCollide = new OpenAiCompatibleClient.Accumulator();
        _ = accCollide.Consume(JsonNode.Parse("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"toolu_a","function":{"name":"web_search","arguments":"{\"query\":\"first\"}"}}]}}]}""")).ToList();
        _ = accCollide.Consume(JsonNode.Parse("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"toolu_b","function":{"name":"web_fetch","arguments":"{\"url\":\"https://example.com\"}"}}]}}]}""")).ToList();
        var collideCompletion = accCollide.Build();
        Assert.Equal(2, collideCompletion.ToolCalls.Count);
        Assert.Equal(("toolu_a", "web_search", "{\"query\":\"first\"}"),
            (collideCompletion.ToolCalls[0].Id, collideCompletion.ToolCalls[0].Name, collideCompletion.ToolCalls[0].ArgumentsJson));
        Assert.Equal(("toolu_b", "web_fetch", "{\"url\":\"https://example.com\"}"),
            (collideCompletion.ToolCalls[1].Id, collideCompletion.ToolCalls[1].Name, collideCompletion.ToolCalls[1].ArgumentsJson));
    }

    [Fact]
    public void OpenAiCompatible_AbortsDegenerateRepetitionLoopWithRetryableError()
    {
        const string repeatedUnit = "],\"hasBottom\":null}],\"isPc\":true,\"summarySpan\":12,\"rightGrid\":0,\"hasBottom\":null";
        var acc = new OpenAiCompatibleClient.Accumulator();
        var ex = Assert.Throws<LlmException>(() =>
        {
            for (var i = 0; i < 30; i++)
            {
                var chunk = new JsonObject
                {
                    ["choices"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["delta"] = new JsonObject { ["content"] = repeatedUnit },
                        },
                    },
                };
                foreach (var _ in acc.Consume(chunk)) { }
            }
        });
        Assert.True(ex.Retryable);
        Assert.Contains("repetition", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Normal prose and Markdown table separators must not trigger.
        var normal = new StringBuilder();
        for (var i = 0; i < 40; i++) normal.Append($"| Column {i} | Value {i} |\n");
        normal.Append(new string('-', 400));
        Assert.False(OpenAiCompatibleClient.Accumulator.HasDegenerateRepetition(normal, out _));
    }

    [Fact]
    public void AnthropicBody_DeepSeekOptimization_EmitsThinkingEffortAndFullTurnCoT()
    {
        var provider = new ProviderConfig
        {
            Id = "deepseek-anthropic",
            Kind = "anthropic",
            BaseUrl = "https://api.deepseek.com/anthropic",
        };
        var model = new ModelConfig { Id = "deepseek-v4-pro" };

        var request = new LlmRequest
        {
            Provider = provider,
            Model = model,
            OptimizeDeepSeek = true,
            EnableThinking = true,
            ReasoningLevel = ReasoningLevel.High,
            Temperature = 0.2,
            Messages =
            [
                ChatMessage.User("start"),
                new ChatMessage
                {
                    Role = ChatRole.Assistant,
                    Text = "turn 1",
                    Thinking = "step 1",
                    ThinkingSignature = null,
                    ModelRef = "deepseek-anthropic/deepseek-v4-pro",
                },
                ChatMessage.User("next"),
                new ChatMessage
                {
                    Role = ChatRole.Assistant,
                    Text = "turn 2",
                    Thinking = "step 2",
                    ThinkingSignature = "sig_old",
                    ModelRef = "deepseek-anthropic/deepseek-v4-flash",
                },
                ChatMessage.User("again"),
                new ChatMessage
                {
                    Role = ChatRole.Assistant,
                    Text = "turn 3",
                    Thinking = "step 3",
                    ThinkingSignature = "sig_ok",
                    ModelRef = "deepseek-anthropic/deepseek-v4-pro",
                },
                ChatMessage.User("finish"),
            ],
        };

        var body = AnthropicClient.BuildBody(request);
        Assert.Equal("enabled", body["thinking"]!["type"]!.GetValue<string>());
        Assert.Equal("high", body["output_config"]!["effort"]!.GetValue<string>());
        Assert.Equal(0.2, body["temperature"]!.GetValue<double>(), 3);

        var messages = body["messages"]!.AsArray();
        // Turn 1: thinking replayed even without signature.
        var turn1Thinking = messages[1]!["content"]![0]!.AsObject();
        Assert.Equal("thinking", turn1Thinking["type"]!.GetValue<string>());
        Assert.Equal("step 1", turn1Thinking["thinking"]!.GetValue<string>());
        Assert.Null(turn1Thinking["signature"]);

        // Turn 2: cross-model signature stripped, thinking preserved.
        var turn2Thinking = messages[3]!["content"]![0]!.AsObject();
        Assert.Equal("thinking", turn2Thinking["type"]!.GetValue<string>());
        Assert.Equal("step 2", turn2Thinking["thinking"]!.GetValue<string>());
        Assert.Null(turn2Thinking["signature"]);

        // Turn 3: matching model signature preserved.
        var turn3Thinking = messages[5]!["content"]![0]!.AsObject();
        Assert.Equal("thinking", turn3Thinking["type"]!.GetValue<string>());
        Assert.Equal("step 3", turn3Thinking["thinking"]!.GetValue<string>());
        Assert.Equal("sig_ok", turn3Thinking["signature"]!.GetValue<string>());

        // Effort mapping and disabled thinking wire check.
        var maxBody = AnthropicClient.BuildBody(new LlmRequest
        {
            Provider = provider,
            Model = model,
            OptimizeDeepSeek = true,
            EnableThinking = true,
            ReasoningLevel = ReasoningLevel.XHigh,
            Messages = [ChatMessage.User("hi")],
        });
        Assert.Equal("max", maxBody["output_config"]!["effort"]!.GetValue<string>());

        var lowBody = AnthropicClient.BuildBody(new LlmRequest
        {
            Provider = provider,
            Model = model,
            OptimizeDeepSeek = true,
            EnableThinking = true,
            ReasoningLevel = ReasoningLevel.Low,
            Messages = [ChatMessage.User("hi")],
        });
        Assert.Equal("low", lowBody["output_config"]!["effort"]!.GetValue<string>());

        var disabledBody = AnthropicClient.BuildBody(new LlmRequest
        {
            Provider = provider,
            Model = model,
            OptimizeDeepSeek = true,
            EnableThinking = false,
            ReasoningLevel = ReasoningLevel.High,
            Messages = [ChatMessage.User("hi")],
        });
        Assert.Equal("disabled", disabledBody["thinking"]!["type"]!.GetValue<string>());
        Assert.Null(disabledBody["output_config"]);
    }

    [Fact]
    public void AnthropicBody_DeepSeekOptimization_MergesAdjacentUserAndEmptyToolResults()
    {
        var request = new LlmRequest
        {
            Provider = new ProviderConfig
            {
                Id = "deepseek-anthropic",
                Kind = "anthropic",
                BaseUrl = "https://api.deepseek.com/anthropic",
            },
            Model = new ModelConfig { Id = "deepseek-v4" },
            OptimizeDeepSeek = true,
            Messages =
            [
                ChatMessage.User("run tools"),
                new ChatMessage
                {
                    Role = ChatRole.Assistant,
                    ToolCalls =
                    [
                        new ToolCallRequest("call_1", "bash", "{}"),
                        new ToolCallRequest("call_2", "bash", "{}"),
                    ],
                },
                ChatMessage.ToolResult("call_1", "bash", "", true),
                ChatMessage.ToolResult("call_2", "bash", "ok", true),
                ChatMessage.User("follow up"),
            ],
        };

        var body = AnthropicClient.BuildBody(request);
        var messages = body["messages"]!.AsArray();
        Assert.Equal(3, messages.Count);
        var mergedUser = messages[2]!.AsObject();
        Assert.Equal("user", mergedUser["role"]!.GetValue<string>());
        var blocks = mergedUser["content"]!.AsArray();
        Assert.Equal(3, blocks.Count);
        Assert.Equal("tool_result", blocks[0]!["type"]!.GetValue<string>());
        Assert.Equal("call_1", blocks[0]!["tool_use_id"]!.GetValue<string>());
        var emptyContent = Assert.IsType<JsonArray>(blocks[0]!["content"]);
        Assert.Empty(emptyContent);
        Assert.Equal("tool_result", blocks[1]!["type"]!.GetValue<string>());
        Assert.Equal("call_2", blocks[1]!["tool_use_id"]!.GetValue<string>());
        Assert.Equal("text", blocks[2]!["type"]!.GetValue<string>());
        Assert.Equal("follow up", blocks[2]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void DeepSeekOptimization_ApplyHeaders_SetsCompactionHeaderOnlyForCompactionPurpose()
    {
        var provider = new ProviderConfig { Id = "deepseek", Kind = "anthropic", BaseUrl = "https://api.deepseek.com/anthropic" };
        var model = new ModelConfig { Id = "deepseek-v4-pro" };

        using var compactReq = new HttpRequestMessage(HttpMethod.Post, "https://api.deepseek.com/anthropic/v1/messages");
        DeepSeekOptimizationPolicy.ApplyHeaders(compactReq, new LlmRequest
        {
            Provider = provider,
            Model = model,
            OptimizeDeepSeek = true,
            Purpose = "compaction",
            Messages = [ChatMessage.User("compact")],
        });
        Assert.True(compactReq.Headers.TryGetValues("x-deepseek-harness-compact", out var compactVals));
        Assert.Equal(["1"], compactVals.ToArray());

        using var normalReq = new HttpRequestMessage(HttpMethod.Post, "https://api.deepseek.com/anthropic/v1/messages");
        DeepSeekOptimizationPolicy.ApplyHeaders(normalReq, new LlmRequest
        {
            Provider = provider,
            Model = model,
            OptimizeDeepSeek = true,
            Purpose = null,
            Messages = [ChatMessage.User("normal")],
        });
        Assert.False(normalReq.Headers.Contains("x-deepseek-harness-compact"));

        using var optOutReq = new HttpRequestMessage(HttpMethod.Post, "https://api.deepseek.com/anthropic/v1/messages");
        DeepSeekOptimizationPolicy.ApplyHeaders(optOutReq, new LlmRequest
        {
            Provider = provider,
            Model = model,
            OptimizeDeepSeek = false,
            Purpose = "compaction",
            Messages = [ChatMessage.User("compact")],
        });
        Assert.False(optOutReq.Headers.Contains("x-deepseek-harness-compact"));
    }

    [Fact]
    public void ContextPlanner_PruneToolResults_TrimsOversizedToolOutputsSafely()
    {
        var toolText = new string('a', 49) + "\uD83D\uDE00" + new string('m', 100) + "\uD83D\uDE00" + new string('z', 19);
        var untouchedAfterEnd = ChatMessage.ToolResult("c2", "bash", new string('x', 200), true);
        var untouchedUser = ChatMessage.User(new string('u', 200));
        var messages = new List<ChatMessage>
        {
            untouchedUser,
            ChatMessage.ToolResult("c1", "bash", toolText, true),
            untouchedAfterEnd,
        };

        var prunedFirst = ContextPlanner.PruneToolResults(messages, endExclusive: 2, thresholdChars: 120, headChars: 50, tailChars: 20);
        Assert.Equal(1, prunedFirst);
        Assert.Equal(untouchedUser.Text, messages[0].Text);
        Assert.Contains(ContextPlanner.PrunedToolResultMarker, messages[1].Text, StringComparison.Ordinal);
        Assert.StartsWith(new string('a', 49), messages[1].Text);
        Assert.EndsWith(new string('z', 19), messages[1].Text);
        Assert.False(char.IsSurrogate(messages[1].Text[48]));
        Assert.True(messages[1].Text.Length < toolText.Length);
        foreach (var ch in messages[1].Text) Assert.False(char.IsSurrogate(ch));
        Assert.Equal(200, messages[2].Text.Length);

        // Idempotent when already pruned.
        var prunedSecond = ContextPlanner.PruneToolResults(messages, endExclusive: 2, thresholdChars: 120, headChars: 50, tailChars: 20);
        Assert.Equal(0, prunedSecond);
    }

    [Fact]
    public void DeepSeekOptimization_RepeatToolReminder_CanonicalizesArgsAndTriggersOnThresholds()
    {
        var left = DeepSeekOptimizationPolicy.CanonicalizeArgumentsJson("""{"b":2,"a":{"y":1,"x":0}}""");
        var right = DeepSeekOptimizationPolicy.CanonicalizeArgumentsJson("""{"a":{"x":0,"y":1},"b":2}""");
        Assert.Equal(left, right);

        foreach (var count in new[] { 1, 2, 4, 6, 7 })
            Assert.Null(DeepSeekOptimizationPolicy.FormatRepeatToolReminder("read_file", left, count));

        foreach (var count in new[] { 3, 5, 8, 9 })
        {
            var reminder = DeepSeekOptimizationPolicy.FormatRepeatToolReminder("read_file", left, count);
            Assert.NotNull(reminder);
            Assert.Contains("<system-reminder>", reminder, StringComparison.Ordinal);
            Assert.Contains("read_file", reminder, StringComparison.Ordinal);
        }
    }

    private sealed class StubHttpFactory(string body, string? mediaType = null) : ILlmHttpFactory
    {
        public HttpClient GetClient(ProviderConfig provider) => new(new StubHandler(body, mediaType));
    }

    private sealed class StubHandler(string body, string? mediaType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType ?? "application/json"),
            });
    }
}
