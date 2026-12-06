using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Tests;

public sealed class OpenCodeReasoningWireTests
{
    [Theory]
    [InlineData("gemini-2.5-flash", ReasoningLevel.None, false, "thinkingBudget")]
    [InlineData("gemini-3.1-pro-preview", ReasoningLevel.High, true, "thinkingLevel")]
    [InlineData("gemini-3.1-pro-preview", ReasoningLevel.Minimal, true, null)]
    [InlineData("gemini-3.1-pro-preview", ReasoningLevel.Auto, true, null)]
    public void GeminiDetectionMatchesItsSerializedConfiguration(string model, ReasoningLevel level,
        bool enableThinking, string? expectedField)
    {
        var request = Request("gemini", model) with { ReasoningLevel = level, EnableThinking = enableThinking };
        var config = GeminiClient.BuildBody(request)["generationConfig"]?["thinkingConfig"];
        if (expectedField is null) Assert.Null(config);
        else Assert.NotNull(config?[expectedField]);
        Assert.Equal(expectedField is not null, ReasoningLevelAdapter.HasWireReasoning(request));
    }

    [Theory]
    [InlineData("openai", true)]
    [InlineData("anthropic", true)]
    [InlineData("openai-responses", false)]
    [InlineData("gemini", false)]
    public void DeepSeekDisabledToggleIsDetectedOnlyOnDialectsThatSendIt(string dialect, bool expected)
    {
        var request = Request(dialect, "deepseek-v4-pro") with { ReasoningLevel = ReasoningLevel.None };

        Assert.Equal(expected, DeepSeekOptimizationPolicy.ThinkingWire(request) is not null);
        Assert.Equal(expected, ReasoningLevelAdapter.HasWireReasoning(request));
    }

    [Theory]
    [InlineData("openai-responses:{}", false, true, false)]
    [InlineData("gemini-parts-v1:{}", false, false, false)]
    [InlineData("openai-responses:{}", true, true, false)]
    [InlineData("gemini-parts-v1:{}", true, true, false)]
    [InlineData("opaque-native-signature", false, false, true)]
    [InlineData("opaque-native-signature", false, true, true)]
    [InlineData("opaque-native-signature", true, true, true)]
    public void AnthropicBodyReplaysNativeAndFiltersTaggedThinking(string signature, bool optimizeDeepSeek,
        bool hasModelRef, bool expected)
    {
        var request = Request("anthropic", optimizeDeepSeek ? "deepseek-v4-pro" : "claude-sonnet-4-6");
        request = request with
        {
            OptimizeDeepSeek = optimizeDeepSeek,
            Messages = [ChatMessage.User("question"), new ChatMessage
            {
                Role = ChatRole.Assistant, Text = "answer", Thinking = "prior reasoning", ThinkingSignature = signature,
                ModelRef = hasModelRef ? $"{request.Provider.Id}/{request.Model.Id}" : null,
            }],
        };
        var messages = Assert.IsType<JsonArray>(AnthropicClient.BuildBody(request)["messages"]);
        var assistant = Assert.Single(messages, message => (string?)message?["role"] == "assistant");
        var blocks = Assert.IsType<JsonArray>(assistant?["content"]);
        var thinking = blocks.SingleOrDefault(block => (string?)block?["type"] == "thinking");
        Assert.Equal(expected ? signature : null, (string?)thinking?["signature"]);
        Assert.Equal(expected, thinking is not null);
    }

    [Fact]
    public void RejectionCacheDistinguishesQuerySelectedDeploymentsAndIgnoresUserInfo()
    {
        var request = Request("gemini", "gemini-3.1-pro-preview");
        request.Provider.BaseUrl = "https://synthetic:first@gateway.invalid/v1beta?deployment=alpha";
        try
        {
            ModelCapabilityResolver.RecordReasoningRejection(request.Provider, request.Model);
            request.Provider.BaseUrl = "https://synthetic:second@gateway.invalid/v1beta?deployment=alpha#local";
            Assert.True(ModelCapabilityResolver.WasReasoningRejected(request.Provider, request.Model));
            request.Provider.BaseUrl = "https://synthetic:second@gateway.invalid/v1beta?deployment=beta";
            Assert.False(ModelCapabilityResolver.WasReasoningRejected(request.Provider, request.Model));
        }
        finally
        {
            ModelCapabilityResolver.ClearReasoningRejections(request.Provider);
        }
    }

    [Fact]
    public async Task RuntimeRetriesGeminiReasoningRejectionAndOmitsThinkingConfig()
    {
        var request = Request("gemini", "gemini-3.1-pro-preview") with
        {
            EnableThinking = true,
            ReasoningLevel = ReasoningLevel.High,
        };
        using var transport = new ReasoningRejectingTransport();
        using var services = new ServiceCollection().AddSeekClawRuntime()
            .AddSingleton<IConfigStore>(new TestConfigStore())
            .AddSingleton<ILlmHttpFactory>(transport)
            .AddSingleton<IUsageTracker, UsageTrackerStub>()
            .BuildServiceProvider();
        var manager = services.GetRequiredService<IProviderManager>();
        LlmCompletion? completion = null;
        try
        {
            await foreach (var evt in manager.StreamAsync(_ => request, null, CancellationToken.None,
                pinnedModel: new ModelInfo(request.Provider, request.Model)))
                if (evt is LlmCompleted done) completion = done.Completion;

            Assert.Equal("ok", completion?.Text);
            Assert.Equal(2, transport.Bodies.Count);
            Assert.NotNull(transport.Bodies[0]["generationConfig"]?["thinkingConfig"]);
            Assert.Null(transport.Bodies[1]["generationConfig"]?["thinkingConfig"]);
        }
        finally
        {
            ModelCapabilityResolver.ClearReasoningRejections(request.Provider);
        }
    }

    private static LlmRequest Request(string dialect, string model) => new()
    {
        Provider = new ProviderConfig
        {
            Id = $"reasoning-wire-test-{Guid.NewGuid():N}", BaseUrl = "https://gateway.invalid/v1", IsOpenCode = true,
        },
        Model = new ModelConfig
        {
            Id = model, CatalogCapabilities = new ModelCatalogCapabilities { OpenCodePlan = "go", OpenCodeDialect = dialect },
        },
        Messages = [ChatMessage.User("hello")],
        MaxTokens = 200,
    };

    private sealed class ReasoningRejectingTransport : HttpMessageHandler, ILlmHttpFactory
    {
        private readonly HttpClient _client;
        public List<JsonNode> Bodies { get; } = [];

        public ReasoningRejectingTransport() => _client = new HttpClient(this, disposeHandler: false);
        public HttpClient GetClient(ProviderConfig provider) => _client;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!);
            return Bodies.Count == 1
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"thinkingConfig is unsupported"}}""", Encoding.UTF8, "application/json"),
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"ok\"}]},\"finishReason\":\"STOP\"}]}\n\n",
                        Encoding.UTF8, "text/event-stream"),
                };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _client.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class TestConfigStore : IConfigStore
    {
        public SeekClawConfig Config { get; } = new();
        public RuntimeState State { get; } = new();
        public bool HasAnomaly => false;
        public string? AnomalyDetail => null;
        public string? BackupConfigFile => null;
        public void Save() { }
        public void SaveState() { }
        public void Reload() { }
        public void Reset() { }
    }

    private sealed class UsageTrackerStub : IUsageTracker
    {
        public void Record(UsageEntry entry) { }
        public IReadOnlyList<UsageEntry> ReadAll(DateTimeOffset? since = null) => [];
        public IReadOnlyList<UsageAggregate> Aggregate(DateTimeOffset? since = null) => [];
    }
}
