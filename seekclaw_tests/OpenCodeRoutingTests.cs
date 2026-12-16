using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Events;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Tests;

public sealed class OpenCodeRoutingTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "seekclaw-tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("https://opencode.ai/zen/go/v1", "openai", "https://opencode.ai/inference/go/openai/v1/chat/completions")]
    [InlineData("https://opencode.ai/zen/v1", "openai-responses", "https://opencode.ai/inference/openai/v1/responses")]
    [InlineData("https://opencode.ai/inference/go/v1", "anthropic", "https://opencode.ai/inference/go/anthropic/v1/messages")]
    [InlineData("https://opencode.ai/inference/v1", "gemini", "https://opencode.ai/inference/google/v1beta/models/vendor%2Fid:streamGenerateContent?alt=sse")]
    public void OfficialRoutesUseThePlanAndWireFamily(string baseUrl, string kind, string expected)
    {
        var provider = new ProviderConfig { Id = "gateway", BaseUrl = baseUrl, Kind = kind };
        var model = new ModelConfig { Id = "gateway/vendor/id" };
        Assert.True(OpenCodeRouting.IsActive(provider));
        Assert.Equal("vendor/id", OpenCodeRouting.ModelId(provider, model));
        Assert.Equal(expected, OpenCodeRouting.ResolveEndpoint(provider, model));
    }

    [Fact]
    public void CustomGoProxyKeepsTheExplicitPathAndDoesNotGuessFromModelName()
    {
        var provider = new ProviderConfig
        {
            Id = "proxy", IsOpenCode = true, Kind = "anthropic", BaseUrl = "https://proxy.test/custom/gateway?route=go",
            ModelListUrl = "https://proxy.test/custom/catalog",
        };
        var model = new ModelConfig { Id = "vendor/gemini-name" };
        Assert.Equal("anthropic", OpenCodeRouting.ResolveKind(provider, model));
        Assert.Equal("vendor/gemini-name", OpenCodeRouting.ModelId(provider, model));
        Assert.Equal("https://proxy.test/custom/gateway/messages?route=go", OpenCodeRouting.ResolveEndpoint(provider, model));
        Assert.Equal(provider.ModelListUrl, OpenCodeRouting.ResolveModelListEndpoint(provider, null));
    }

    [Theory]
    [InlineData("http://opencode.ai/inference/go/v1", null)]
    [InlineData("https://opencode.ai:444/inference/go/v1", null)]
    [InlineData("https://opencode.ai/inference/v1", null)]
    [InlineData("https://opencode.ai/inference/go/v1", "https://opencode.ai/inference/openai/v1/models")]
    public void RejectsInsecureOrConflictingOfficialPlanBeforeRouting(string baseUrl, string? modelListUrl)
    {
        var provider = new ProviderConfig { BaseUrl = baseUrl, IsOpenCode = true, ModelListUrl = modelListUrl };
        Assert.Throws<LlmException>(() => OpenCodeRouting.ResolveEndpoint(provider, new ModelConfig { Id = "model" }));
    }

    [Fact]
    public async Task CatalogFiltersDeduplicatesAndUsesMatchedMetadata()
    {
        const string catalog = """
            {"data":[
              {"id":"embed","type":"embedding"},
              {"id":"decision","type":"decision"},
              {"id":"image","type":"image"},
              {"id":"model","type":"chat","recommended_api":"interactions","api":{
                "interactions":{"base_url":"https://opencode.ai/inference/go/google/v1beta"},
                "generate-content":{"base_url":"https://opencode.ai/inference/go/google/v1beta"}
              },"capabilities":{"reasoning":{"supported":true,"effort":["low","high","high"]},"temperature":false},
              "modalities":{"input":["text","image/png"]},"limit":{"context":99900,"output":640}},
              {"id":"MODEL","type":"chat"},
              {"id":"text","type":"chat","recommended_api":"responses","api":{
                "responses":{"base_url":"https://not-opencode.test/inference/go/openai/v1"}
              },"modalities":{"input":["text"]}}
            ]}
            """;
        var provider = new ProviderConfig { BaseUrl = "https://opencode.ai/zen/go/v1", Id = "opencode" };
        using var handler = new RecordingHandler(_ => Response(200, catalog));
        using var http = new TestHttpFactory(handler);
        var manager = NewManager(http, provider);
        var models = await manager.FetchModelDetailsAsync(provider);

        Assert.Equal(["model", "text"], models.Select(model => model.Id).ToArray());
        Assert.Equal("https://opencode.ai/inference/go/v1/models", handler.RequestUri?.AbsoluteUri);
        var model = models[0];
        Assert.Equal("go", model.CatalogCapabilities?.OpenCodePlan);
        Assert.Equal("gemini", OpenCodeRouting.ResolveKind(provider, model));
        Assert.Equal("openai", OpenCodeRouting.ResolveKind(provider, models[1]));
        Assert.Equal([ReasoningLevel.Low, ReasoningLevel.High], ModelCapabilityResolver.ResolveReasoning(provider, model).OrdinaryLevels);
        Assert.True(ModelCapabilityResolver.SupportsImageInput(provider, model));
        Assert.False(ModelCapabilityResolver.SupportsImageInput(provider, models[1]));
        Assert.Equal(99900, ModelCapabilityResolver.ResolveCapacity(provider, model).ContextWindow);
        Assert.Equal(640, OpenCodeRouting.ClampMaxOutput(provider, model, 1000));
        Assert.False(OpenCodeRouting.AllowsTemperature(new LlmRequest { Provider = provider, Model = model, Messages = [] }));
        var zen = new ProviderConfig { BaseUrl = "https://opencode.ai/inference/v1" };
        Assert.Equal("openai", OpenCodeRouting.ResolveKind(zen, model));
        Assert.Equal(1000, OpenCodeRouting.ClampMaxOutput(zen, model, 1000));
        Assert.NotEqual(99900, ModelCapabilityResolver.ResolveCapacity(zen, model).ContextWindow);
    }

    [Theory]
    [InlineData("https://opencode.ai/inference/go/v1", "https://catalog.test/models", false)]
    [InlineData("https://proxy.test/api", "https://proxy.test/catalog", true)]
    public async Task CatalogHeadersStayOnTheProviderOrigin(string baseUrl, string catalogUrl, bool expectCredentials)
    {
        var provider = new ProviderConfig
        {
            BaseUrl = baseUrl, Id = "go", IsOpenCode = true, ModelListUrl = catalogUrl, ApiKey = "test-key",
            Organization = "test-org", Headers = new() { ["x-custom-secret"] = "secret", ["x-conversation"] = "$SESSION_ID" },
        };
        using var handler = new RecordingHandler(_ => Response(200, """{"data":[{"id":"model","type":"chat"}]}"""));
        using var http = new TestHttpFactory(handler);
        await NewManager(http, provider).FetchModelsAsync(provider);

        Assert.Equal(catalogUrl, handler.RequestUri?.AbsoluteUri);
        Assert.Equal(expectCredentials, handler.Headers.Contains("Authorization"));
        Assert.Equal(expectCredentials, handler.Headers.Contains("OpenAI-Organization"));
        Assert.Equal(expectCredentials, handler.Headers.Contains("x-custom-secret"));
        Assert.Equal(expectCredentials, handler.Headers.Contains("User-Agent"));
        Assert.DoesNotContain("x-conversation", handler.Headers);
        Assert.DoesNotContain("x-opencode-session", handler.Headers);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public void ExistingTransportsCapOutputAndSkipUnsupportedTemperature(string kind)
    {
        var provider = new ProviderConfig { Id = "go", BaseUrl = "https://opencode.ai/inference/go/v1", Kind = kind };
        var model = new ModelConfig
        {
            Id = "foreign/model", DetectedMaxOutput = 640,
            CatalogCapabilities = new() { OpenCodePlan = "go", TemperatureSupported = false },
        };
        var request = new LlmRequest
        {
            Provider = provider, Model = model, Messages = [ChatMessage.User("ping")], MaxTokens = 1000, Temperature = 0.4,
            ReasoningLevel = ReasoningLevel.Auto,
        };
        JsonObject Build(LlmRequest input) => kind == "anthropic" ? AnthropicClient.BuildBody(input) : OpenAiCompatibleClient.BuildBody(input);

        var body = Build(request);
        Assert.Equal(640, body["max_tokens"]?.GetValue<int>());
        Assert.Equal("foreign/model", body["model"]?.GetValue<string>());
        Assert.False(body.ContainsKey("temperature"));

        model.CatalogCapabilities.OpenCodePlan = "zen";
        body = Build(request);
        Assert.Equal(1000, body["max_tokens"]?.GetValue<int>());
        Assert.Equal(0.4, body["temperature"]?.GetValue<double>());
    }

    [Fact]
    public async Task ProbeUsesActualModelRouteAndReportsHttp400AsOffline()
    {
        var model = new ModelConfig
        {
            Id = "go/model", CatalogCapabilities = new() { OpenCodePlan = "go", OpenCodeDialect = "anthropic" },
        };
        var provider = new ProviderConfig { BaseUrl = "https://opencode.ai/inference/go/v1", Id = "go", ApiKey = "key", Models = [model] };
        using var handler = new RecordingHandler(_ => Response(400, """{"error":{"message":"missing model ID"}}"""));
        using var http = new TestHttpFactory(handler);
        var store = NewConfig(provider);
        var health = new HealthChecker(http, store, NewManager(http, provider));
        var result = await health.CheckAsync(provider);

        Assert.False(result.Online);
        Assert.Contains("OpenCode Go catalog", result.Detail);
        Assert.Equal("https://opencode.ai/inference/go/anthropic/v1/messages", handler.RequestUri?.AbsoluteUri);
        Assert.Contains("Authorization", handler.Headers);
        Assert.Contains("anthropic-version", handler.Headers);
        Assert.DoesNotContain("x-api-key", handler.Headers);
        Assert.Contains("x-opencode-session", handler.Headers);
        Assert.Equal("model", JsonNode.Parse(handler.Body!)?["model"]?.GetValue<string>());
    }

    [Theory]
    [InlineData(429, "quota exceeded", "opencode_go_quota", false)]
    [InlineData(429, "Per-minute quota exceeded.", "opencode_go_throttled", true)]
    [InlineData(429, "Too many requests", "opencode_go_throttled", true)]
    [InlineData(403, "workspace privacy policy", "opencode_go_privacy", false)]
    [InlineData(402, "insufficient balance", "opencode_go_billing", false)]
    [InlineData(404, "model not found", "opencode_go_model", false)]
    [InlineData(403, "subscription required", "opencode_go_route", false)]
    public void GoErrorsKeepRetryAfterAndDistinguishQuota(int status, string message, string code, bool retryable)
    {
        var provider = new ProviderConfig { BaseUrl = "https://opencode.ai/inference/go/v1" };
        var error = OpenCodeRouting.CreateError(provider, status, message, TimeSpan.FromSeconds(5));
        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(retryable, error.Retryable);
        Assert.Equal(TimeSpan.FromSeconds(5), error.RetryAfter);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(402)]
    public void ZenBalanceErrorsExplainTheBillingRouteAndPreserveDetails(int status)
    {
        var provider = new ProviderConfig { Id = "zen", BaseUrl = "https://opencode.ai/inference/v1" };
        const string body = """{"error":{"code":"InsufficientBalance","message":"Insufficient balance","type":"billing_error","param":"model"}}""";
        var retryAfter = TimeSpan.FromSeconds(5);
        var error = OpenCodeRouting.CreateError(provider, status, body, retryAfter);

        Assert.Equal(status, error.StatusCode);
        Assert.Equal("opencode_zen_billing", error.ErrorCode);
        Assert.Contains("OpenCode Zen balance is insufficient", error.Message);
        Assert.Contains("If you have a Go subscription, check whether your base URL points to the Zen billing endpoint", error.Message);
        Assert.EndsWith($"zen returned HTTP {status}: Insufficient balance", error.Message);
        Assert.False(error.Retryable);
        Assert.Equal("billing_error", error.ErrorType);
        Assert.Equal("model", error.ErrorParameter);
        Assert.Equal(retryAfter, error.RetryAfter);
        Assert.Equal("InsufficientBalance", Assert.IsType<LlmException>(error.InnerException).ErrorCode);
        Assert.Same(error, OpenCodeRouting.ClassifyError(provider, error));
    }

    [Theory]
    [InlineData("https://opencode.ai/inference/v1", "Invalid API key")]
    [InlineData("https://gateway.invalid/v1", "Insufficient balance")]
    public void OtherUnauthorizedErrorsAreNotClassifiedAsZenBilling(string baseUrl, string message)
    {
        var provider = new ProviderConfig { Id = "gateway", BaseUrl = baseUrl };
        var error = LlmApiErrors.FromBody(provider.Id, 401, message, null);

        Assert.Same(error, OpenCodeRouting.ClassifyError(provider, error, message));
    }

    [Theory]
    [InlineData(400, "MissingSessionID", "MissingSessionID", "opencode_go_session", "x-opencode-session")]
    [InlineData(403, "PrivacyError", "This model is hosted outside Europe and the United States", "opencode_go_region", "Settings > Privacy > Regions")]
    [InlineData(403, "PrivacyError", "This model retains request data under the workspace privacy policy", "opencode_go_privacy", "workspace data controls")]
    [InlineData(403, "Forbidden", "Free-tier chat models are only available from within OpenCode", "opencode_go_free_tier", "Select a paid Go model")]
    public void GoStreamErrorsHaveSpecificDiagnostics(int status, string code, string message, string expectedCode, string guidance)
    {
        var provider = new ProviderConfig { BaseUrl = "https://opencode.ai/inference/go/v1" };
        var frame = new JsonObject
        {
            ["error"] = new JsonObject { ["status"] = status, ["code"] = code, ["message"] = message },
        };
        var error = LlmApiErrors.FromResponsePayload(provider, "stream error", frame, 200, retryable: true);

        Assert.Equal(status, error.StatusCode);
        Assert.Equal(expectedCode, error.ErrorCode);
        Assert.Contains(guidance, error.Message);
        Assert.False(error.Retryable);
        if (expectedCode != "opencode_go_region") Assert.DoesNotContain("Regions", error.Message);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task QuotaSkipsRetriesAndOnlyUsesExplicitGoFallback(bool configureGoFallback, int expectedRequests)
    {
        var go = new ProviderConfig
        {
            BaseUrl = "https://opencode.ai/inference/go/v1", Id = "go",
            Models = [new ModelConfig { Id = "limited" }, new ModelConfig { Id = "alternate" }],
        };
        var zen = new ProviderConfig
        {
            BaseUrl = "https://opencode.ai/inference/v1", Id = "zen", Models = [new ModelConfig { Id = "paid" }],
        };
        var store = NewConfig(go);
        store.Config.Providers.Add(zen);
        store.Config.Provider = go.Id;
        store.Config.Model = "limited";
        store.Config.Routing.FailoverEnabled = true;
        store.Config.Routing.Retry.MaxAttempts = 3;
        store.Config.Routing.Fallback = configureGoFallback ? ["zen/paid", "go/alternate"] : ["zen/paid"];

        const string quotaFrame = "event: error\ndata: {\"error\":{\"code\":\"quota_exceeded\",\"message\":\"Go usage limit exceeded\"}}\n\n";
        const string replyFrame = "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        var handlerRequests = 0;
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(configureGoFallback && handlerRequests++ > 0 ? replyFrame : quotaFrame,
                Encoding.UTF8, "text/event-stream"),
        });
        using var http = new TestHttpFactory(handler);
        var events = new EventBus();
        var manager = new ProviderManager(store, new ModelRegistry(store), new LlmClientFactory([new OpenAiCompatibleClient(http)]),
            http, new UsageTracker(events), events);
        var completed = false;
        async Task RunTurn()
        {
            await foreach (var evt in manager.StreamAsync(model => new LlmRequest
            {
                Provider = model.Provider, Model = model.Model, Messages = [ChatMessage.User("ping")],
            }, null, CancellationToken.None))
                completed |= evt is LlmCompleted;
        }

        if (configureGoFallback)
        {
            await RunTurn();
            Assert.True(completed);
        }
        else
        {
            var error = await Assert.ThrowsAsync<LlmException>(RunTurn);
            Assert.Equal("opencode_go_quota", error.ErrorCode);
            Assert.False(error.Retryable);
        }
        Assert.Equal(expectedRequests, handler.Requests.Count);
        Assert.All(handler.Requests, uri => Assert.Equal("/inference/go/openai/v1/chat/completions", uri.AbsolutePath));
    }

    private ConfigStore NewConfig(ProviderConfig provider)
    {
        Directory.CreateDirectory(_directory);
        var store = new ConfigStore(Path.Combine(_directory, "config.json"), Path.Combine(_directory, "state.json"));
        store.Config.Providers.Clear();
        store.Config.Providers.Add(provider);
        return store;
    }

    private ProviderManager NewManager(ILlmHttpFactory http, ProviderConfig provider)
    {
        var store = NewConfig(provider);
        var events = new EventBus();
        return new ProviderManager(store, new ModelRegistry(store), new LlmClientFactory([new AnthropicClient(http)]),
            http, new UsageTracker(events, Path.Combine(_directory, "usage.jsonl")), events);
    }

    private static HttpResponseMessage Response(int status, string body) => new((HttpStatusCode)status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }
        public string? Body { get; private set; }
        public HashSet<string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<Uri> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            if (RequestUri is { } uri) Requests.Add(uri);
            Headers.UnionWith(request.Headers.Select(header => header.Key));
            if (request.Content is { } content)
                Body = await content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }

    private sealed class TestHttpFactory(HttpMessageHandler handler) : ILlmHttpFactory, IDisposable
    {
        private readonly HttpClient _http = new(handler, disposeHandler: false);
        public HttpClient GetClient(ProviderConfig provider) => _http;
        public void Dispose() => _http.Dispose();
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
