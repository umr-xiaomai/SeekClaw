using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Tests;

public sealed class OpenCodeRuntimeWiringTests
{
    [Theory]
    [InlineData("openai-responses", "/inference/go/openai/v1/responses", "input")]
    [InlineData("gemini", "/inference/go/google/v1beta/models/test-model:streamGenerateContent", "contents")]
    public async Task RuntimeManager_SendsTheBodyUsedByTheVisionLimit(string dialect, string path, string inputProperty)
    {
        var request = Request(dialect);
        using var transport = new RecordingTransport();
        using var services = new ServiceCollection().AddSeekClawRuntime()
            .AddSingleton<IConfigStore>(new TestConfigStore())
            .AddSingleton<ILlmHttpFactory>(transport)
            .AddSingleton<IUsageTracker, UsageTrackerStub>()
            .BuildServiceProvider();
        var manager = services.GetRequiredService<IProviderManager>();

        await Assert.ThrowsAnyAsync<LlmException>(async () =>
        {
            await foreach (var _ in manager.StreamAsync(_ => request, null, CancellationToken.None,
                pinnedModel: new ModelInfo(request.Provider, request.Model))) { }
        });

        Assert.Equal(path, Assert.Single(transport.Paths));
        var body = Assert.IsType<string>(transport.Body);
        var parsed = Assert.IsType<JsonObject>(JsonNode.Parse(body));
        Assert.NotNull(parsed[inputProperty]);
        var bytes = Encoding.UTF8.GetByteCount(body);
        Assert.True(Agent.FitsVisionRequestBody(request, bytes));
        Assert.False(Agent.FitsVisionRequestBody(request, bytes - 1));
    }

    [Fact]
    public void Anchors_UseTheResolvedDialectAndEndpointWithoutCredentialMaterial()
    {
        var request = Request("openai-responses");
        var anchor = Assert.IsType<ContextInputTokenAnchor>(ContextRequestBudget.CaptureAnchor(request, new TokenUsage(100, 5)));
        var extended = request with { Messages = [.. request.Messages, ChatMessage.Assistant("reply"), ChatMessage.User("next")] };

        request.Provider.Kind = "anthropic";
        request.Provider.ApiKey = "fake-rotated-key";
        request.Provider.Headers = new() { ["Authorization"] = "Bearer fake-header-value" };
        request.Provider.BaseUrl = "https://opencode.ai/inference/go";
        Assert.True(ContextRequestBudget.Estimate(extended, anchor).UsedAnchor);

        request.Model.CatalogCapabilities!.OpenCodeDialect = "gemini";
        Assert.False(ContextRequestBudget.Estimate(extended, anchor).UsedAnchor);

        request.Provider.IsOpenCode = true;
        request.Provider.BaseUrl = "https://fake-user:first@gateway.invalid/v1beta?key=fake-first";
        // Catalog entries can be scoped to the endpoint that advertised them. Use the configured
        // dialect on this custom gateway so the test isolates credential changes from catalog changes.
        request.Model.CatalogCapabilities = null;
        request.Provider.Kind = "gemini";
        var customAnchor = Assert.IsType<ContextInputTokenAnchor>(ContextRequestBudget.CaptureAnchor(request, new TokenUsage(100, 5)));
        request.Provider.BaseUrl = "https://fake-user:second@gateway.invalid/v1beta?key=fake-second";
        Assert.True(ContextRequestBudget.Estimate(extended, customAnchor).UsedAnchor);
        request.Provider.BaseUrl = "https://gateway.invalid/other/v1beta";
        Assert.False(ContextRequestBudget.Estimate(extended, customAnchor).UsedAnchor);
    }

    [Fact]
    public void AnthropicRoute_RejectsAnchorWhenToolResultsExtendTheSameWireMessage()
    {
        var request = Request("anthropic");
        var prefix = request with { Messages = [ChatMessage.ToolResult("one", "read", "first", true)] };
        var anchor = Assert.IsType<ContextInputTokenAnchor>(ContextRequestBudget.CaptureAnchor(prefix, new TokenUsage(100, 5)));
        var extended = prefix with { Messages = [.. prefix.Messages, ChatMessage.ToolResult("two", "read", "second", true)] };

        Assert.False(ContextRequestBudget.Estimate(extended, anchor).UsedAnchor);
    }

    [Fact]
    public void GeminiBudget_TracksStructuredToolResultsAndRejectsAnchorsAcrossWireBatches()
    {
        var request = Request("gemini");
        request.Model.DetectedMaxOutput = 80;
        var call = new ChatMessage
        {
            Role = ChatRole.Assistant, Text = "", ToolCalls = [new("one", "read", "{}"), new("two", "read", "{}")],
        };
        var first = ChatMessage.ToolResult("one", "read", "first", true);
        var second = ChatMessage.ToolResult("two", "read", "second", true);
        var prefix = request with { Messages = [.. request.Messages, call, first] };
        var anchor = Assert.IsType<ContextInputTokenAnchor>(ContextRequestBudget.CaptureAnchor(prefix, new TokenUsage(100, 5)));
        var extended = prefix with { Messages = [.. prefix.Messages, second] };
        var structured = prefix with
        {
            Messages = [.. request.Messages, call, ChatMessage.ToolResult("one", "read", "first", true,
                structuredContent: new JsonObject { ["detail"] = new string('x', 400) })],
        };

        Assert.True(ContextRequestBudget.Estimate(prefix, anchor).UsedAnchor);
        Assert.False(ContextRequestBudget.Estimate(extended, anchor).UsedAnchor);
        Assert.False(ContextRequestBudget.Estimate(structured, anchor).UsedAnchor);
        Assert.True(ContextRequestBudget.Estimate(structured).EstimatedInputTokens
            > ContextRequestBudget.Estimate(prefix).EstimatedInputTokens + 90);
        Assert.Equal(80, ContextRequestBudget.Estimate(extended).OutputReserve);
    }

    private static LlmRequest Request(string dialect) => new()
    {
        Provider = new ProviderConfig { Id = "opencode-go", BaseUrl = "https://opencode.ai/zen/go/v1", ApiKey = "fake-key" },
        Model = new ModelConfig
        {
            Id = "test-model",
            CatalogCapabilities = new ModelCatalogCapabilities { OpenCodePlan = "go", OpenCodeDialect = dialect },
        },
        Messages = [ChatMessage.User("inspect image", [new ChatImageAttachment("img", "test.png", "image/png", "aGVsbG8=", 5)])],
        MaxTokens = 100,
        ReasoningLevel = ReasoningLevel.None,
    };

    private sealed class RecordingTransport : HttpMessageHandler, ILlmHttpFactory
    {
        private readonly HttpClient _client;
        public List<string> Paths { get; } = [];
        public string? Body { get; private set; }

        public RecordingTransport() => _client = new HttpClient(this, disposeHandler: false);
        public HttpClient GetClient(ProviderConfig provider) => _client;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{\"error\":{\"message\":\"synthetic error\"}}", Encoding.UTF8, "application/json"),
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _client.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class UsageTrackerStub : IUsageTracker
    {
        public void Record(UsageEntry entry) { }
        public IReadOnlyList<UsageEntry> ReadAll(DateTimeOffset? since = null) => [];
        public IReadOnlyList<UsageAggregate> Aggregate(DateTimeOffset? since = null) => [];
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
}
