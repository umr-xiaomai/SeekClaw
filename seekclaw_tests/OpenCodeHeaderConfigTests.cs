using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Coordination;
using SeekClaw.Runtime.Daemon;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class OpenCodeHeaderConfigTests : IAsyncDisposable
{
    private const string SavedUrl = "https://saved.test/v1";
    private const string DraftUrl = "https://draft.test/v1";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "seekclaw-opencode-headers", Guid.NewGuid().ToString("N"));
    private readonly ConfigStore _config;
    private readonly SeekClawRuntime _runtime;
    private readonly DaemonAdminApi _admin;
    private readonly CatalogHttpFactory _http = new();

    public OpenCodeHeaderConfigTests()
    {
        Directory.CreateDirectory(_root);
        _config = new ConfigStore(Path.Combine(_root, "config.json"), Path.Combine(_root, "state.json"));
        _config.Config.Providers.Clear();
        var workspace = new WorkspaceInfo { Root = _root, ProjectKinds = [] };
        _runtime = SeekClawRuntime.CreateIsolated(workspace, configureServices: services => services
            .AddSingleton<IConfigStore>(_config)
            .AddSingleton<ILlmHttpFactory>(_http)
            .AddSingleton(new SeekClawDatabase(Path.Combine(_root, "test.db"))));
        _admin = new DaemonAdminApi(_runtime, workspace, new FileLockCoordinator());
    }

    [Fact]
    public async Task IncrementalSaveAndPreview_UseCurrentHeaders_AndCanClearThem()
    {
        var initial = OpenCodeDraft(SavedUrl, "saved");
        initial["models"] = new JsonArray("example");
        _admin.UpsertProvider(initial);
        _admin.UpsertProvider(new JsonObject { ["id"] = "test", ["name"] = "Renamed" });
        _config.Reload();

        var saved = Assert.Single(JsonNode.Parse(_admin.ListProviders())!.AsArray())!;
        Assert.True(saved["isOpenCode"]!.GetValue<bool>());
        Assert.Equal("saved", saved["headers"]!["X-Route"]!.GetValue<string>());

        await _admin.TestProvidersAsync(new JsonObject { ["id"] = "test" }, CancellationToken.None);
        Assert.Equal("saved", _http.RouteHeader);
        Assert.Matches("^ses_[0-9a-f]{32}$", _http.SessionHeader!);
        Assert.StartsWith("SeekClaw/", _http.UserAgent);

        await PreviewAsync(new JsonObject());
        Assert.Equal("saved", _http.RouteHeader);
        Assert.Null(_http.SessionHeader);
        Assert.Null(_http.PlaceholderHeader);

        await PreviewAsync(OpenCodeDraft(DraftUrl, "fresh"));
        Assert.Equal("fresh", _http.RouteHeader);
        Assert.StartsWith("SeekClaw/", _http.UserAgent);
        Assert.Null(_http.SessionHeader);
        await PreviewAsync(new JsonObject { ["headers"] = new JsonObject() });
        Assert.Null(_http.RouteHeader);
        Assert.Equal("saved", _config.Config.FindProvider("test")!.Headers!["X-Route"]);

        _admin.UpsertProvider(new JsonObject { ["id"] = "test", ["headers"] = null });
        var cleared = Assert.Single(JsonNode.Parse(_admin.ListProviders())!.AsArray())!;
        Assert.Empty(cleared["headers"]!.AsObject());
    }

    [Fact]
    public async Task CatalogMetadata_SurvivesPreviewSaveAndReload_OnlyForMatchingRoute()
    {
        var initial = OpenCodeDraft(SavedUrl, "saved");
        initial["models"] = new JsonArray("example");
        _admin.UpsertProvider(initial);

        var update = OpenCodeDraft(DraftUrl, "draft");
        update["modelDetails"] = await PreviewAsync(update.DeepClone().AsObject());
        _admin.UpsertProvider(update);
        _config.Reload();

        var row = Assert.Single(JsonNode.Parse(_admin.ListProviders())!.AsArray())!;
        var model = Assert.Single(row["modelDetails"]!.AsArray())!;
        var catalog = model["catalogCapabilities"]!;
        Assert.Equal("anthropic", catalog["openCodeDialect"]!.GetValue<string>());
        Assert.Equal("go", catalog["openCodePlan"]!.GetValue<string>());
        Assert.False(catalog["temperatureSupported"]!.GetValue<bool>());
        Assert.True(catalog["imageInputSupported"]!.GetValue<bool>());
        Assert.Equal(262144, model["detectedContextWindow"]!.GetValue<int>());
        Assert.Equal(8192, model["detectedMaxOutput"]!.GetValue<int>());

        _admin.UpsertProvider(new JsonObject
        {
            ["id"] = "test", ["baseUrl"] = SavedUrl, ["modelDetails"] = row["modelDetails"]!.DeepClone(),
        });
        var stale = Assert.Single(_config.Config.FindProvider("test")!.Models);
        Assert.Null(stale.CatalogCapabilities);
        Assert.Null(stale.DetectedContextWindow);
        Assert.Null(stale.DetectedMaxOutput);
    }

    [Theory]
    [InlineData("{\"x-key\":\"private-header\",\"X-Key\":\"private-header\"}")]
    [InlineData("{\"x-key\":\"private-header\",\"x-key\":\"private-header\"}")]
    [InlineData("{\"x-key\":\"private-header\\r\\n\"}")]
    [InlineData("{\"x-key\":\"private-header\\u0085\"}")]
    [InlineData("{\"x bad\":\"private-header\"}")]
    [InlineData("{\"ConNection\":\"private-header\"}")]
    [InlineData("{\"Transfer-Encoding\":\"private-header\"}")]
    [InlineData("{\"Host\":\"private-header\"}")]
    [InlineData("{\"x-key\":12}")]
    public async Task InvalidHeaderSettings_AreRejectedInSaveAndPreview(string headers)
    {
        var draft = OpenCodeDraft(DraftUrl, "draft");
        draft["headers"] = JsonNode.Parse(headers);
        draft["models"] = new JsonArray("example");
        var save = Assert.Throws<DaemonRequestException>(() => _admin.UpsertProvider(draft));
        Assert.Contains("params.headers", save.Message);
        Assert.DoesNotContain("private-header", save.Message);
        Assert.Empty(_config.Config.Providers);

        var previewDraft = OpenCodeDraft(DraftUrl, "draft");
        previewDraft["headers"] = JsonNode.Parse(headers);
        var preview = await Assert.ThrowsAsync<DaemonRequestException>(() => PreviewAsync(previewDraft));
        Assert.Contains("params.draft.headers", preview.Message);
        Assert.DoesNotContain("private-header", preview.Message);
        Assert.Equal(0, _http.RequestCount);
    }

    [Fact]
    public async Task ExplicitGo_RejectsOfficialZenBeforeSaveOrTransport()
    {
        var draft = OpenCodeDraft("https://opencode.ai/inference/openai/v1", "draft");
        draft["models"] = new JsonArray("example");
        Assert.Throws<DaemonRequestException>(() => _admin.UpsertProvider(draft));
        await Assert.ThrowsAsync<DaemonRequestException>(() => PreviewAsync(draft));
        Assert.Empty(_config.Config.Providers);
        Assert.Equal(0, _http.RequestCount);
    }

    [Fact]
    public void Identity_IsStableAcrossRequestsAndDialects_AndStatelessPurposeIsolated()
    {
        var official = new ProviderConfig
        {
            BaseUrl = "https://opencode.ai/inference/go/openai/v1",
            Headers = new() { ["X-Placeholder"] = "scope=$SESSION_ID", ["x-opencode-session"] = "configured", ["user-agent"] = "Manual/1" },
        };
        var proxy = new ProviderConfig { BaseUrl = DraftUrl, IsOpenCode = true, Kind = "anthropic" };
        using var first = new HttpRequestMessage();
        first.Headers.UserAgent.ParseAdd("Existing/1");
        const string conversation = @"C:\Users\example\a-session";
        ProviderRequestHeaders.Apply(first, official, conversation);
        var id = Header(first.Headers, "x-opencode-session")!;
        Assert.Matches("^ses_[0-9a-f]{32}$", id);
        Assert.Equal("scope=" + id, Header(first.Headers, "X-Placeholder"));
        Assert.Equal($"SeekClaw/{typeof(ProviderRequestHeaders).Assembly.GetName().Version}", Header(first.Headers, "User-Agent"));
        Assert.Equal(id, Scope(proxy, conversation));
        Assert.NotEqual(id, Scope(proxy, "second-session"));
        Assert.Equal(Scope(proxy, purpose: "compaction"), Scope(official, purpose: "compaction"));
        Assert.NotEqual(Scope(proxy, purpose: "compaction"), Scope(official, purpose: "session-title"));
        Assert.NotEqual(id, Scope(official, purpose: "compaction"));

        official.BaseUrl = SavedUrl;
        using var manual = new HttpRequestMessage();
        ProviderRequestHeaders.Apply(manual, official, conversation);
        Assert.Equal("Manual/1", Header(manual.Headers, "User-Agent"));
        Assert.Equal("configured", Header(manual.Headers, "x-opencode-session"));
    }

    [Fact]
    public void HeaderPrecedence_PreservesTransportHeadersAndAllowsExplicitProxyCredentials()
    {
        var provider = new ProviderConfig
        {
            BaseUrl = DraftUrl, IsOpenCode = true,
            Headers = new() { ["authorization"] = "Custom token", ["anthropic-version"] = "custom", ["X-Api-Key"] = "proxy-secret" },
        };
        using var message = new HttpRequestMessage();
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "app-token");
        message.Headers.Add("anthropic-version", "app-version");
        ProviderRequestHeaders.Apply(message, provider);
        Assert.Equal("Bearer app-token", Header(message.Headers, "Authorization"));
        Assert.Equal("app-version", Header(message.Headers, "anthropic-version"));
        Assert.Equal("proxy-secret", Header(message.Headers, "X-Api-Key"));
    }

    [Theory]
    [InlineData("https://opencode.ai/inference/go", "openai", "Authorization")]
    [InlineData("https://opencode.ai/inference/go", "anthropic", "Authorization")]
    [InlineData("https://opencode.ai/inference/go", "openai-responses", "Authorization")]
    [InlineData("https://opencode.ai/inference/go", "gemini", "Authorization")]
    [InlineData(DraftUrl, "anthropic", "X-Api-Key")]
    [InlineData(DraftUrl, "gemini", "X-Goog-Api-Key")]
    public async Task ChatTransport_UsesDialectAuthAndSameSessionScope(string url, string dialect, string authHeader)
    {
        var provider = new ProviderConfig
        {
            Id = "test", BaseUrl = url, IsOpenCode = true, Kind = dialect, ApiKey = "configured-key",
            Headers = new() { ["X-Placeholder"] = "$SESSION_ID" },
        };
        var model = new ModelConfig { Id = "example" };
        var request = new LlmRequest
        {
            Provider = provider, Model = model, SessionId = "test-conversation", Messages = [ChatMessage.User("hi")],
        };
        _http.StatusCode = HttpStatusCode.BadRequest;
        ILlmClient client = dialect switch
        {
            "anthropic" => new AnthropicClient(_http),
            "openai-responses" => new OpenAiResponsesClient(_http),
            "gemini" => new GeminiClient(_http),
            _ => new OpenAiCompatibleClient(_http),
        };
        await Assert.ThrowsAnyAsync<LlmException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(request, CancellationToken.None)) { }
        });
        var expected = Scope(provider, request.SessionId);
        Assert.Equal(expected, _http.SessionHeader);
        Assert.Equal(expected, _http.PlaceholderHeader);
        Assert.Equal(authHeader == "Authorization" ? "Bearer configured-key" : "configured-key", _http.SentHeaders[authHeader]);
        Assert.Single(_http.SentHeaders.Keys.Where(name => name is "Authorization"
            || name.Equals("X-Api-Key", StringComparison.OrdinalIgnoreCase)
            || name.Equals("X-Goog-Api-Key", StringComparison.OrdinalIgnoreCase)));
    }

    private static string? Scope(ProviderConfig provider, string? session = null, string? purpose = null)
    {
        using var request = new HttpRequestMessage();
        ProviderRequestHeaders.Apply(request, provider, session, purpose);
        return Header(request.Headers, "x-opencode-session");
    }

    private static string? Header(HttpHeaders headers, string name) =>
        headers.NonValidated.TryGetValues(name, out var values) ? Assert.Single(values) : null;

    private static JsonObject OpenCodeDraft(string url, string value) => new()
    {
        ["id"] = "test", ["baseUrl"] = url, ["kind"] = "openai", ["isOpenCode"] = true,
        ["headers"] = new JsonObject { [" X-Route "] = $" {value} ", ["X-Placeholder"] = "$SESSION_ID" },
    };

    private async Task<JsonArray> PreviewAsync(JsonObject draft) => JsonNode.Parse(await _admin.PreviewProviderModelsAsync(
        new JsonObject { ["editingId"] = "test", ["draft"] = draft }, CancellationToken.None))!.AsArray();

    public async ValueTask DisposeAsync()
    {
        await _runtime.DisposeAsync();
        _http.Dispose();
        Directory.Delete(_root, true);
    }

    private sealed class CatalogHttpFactory : ILlmHttpFactory, IDisposable
    {
        private readonly HttpClient _client;
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public int RequestCount { get; private set; }
        public IReadOnlyDictionary<string, string> SentHeaders { get; private set; } = new Dictionary<string, string>();
        public string? RouteHeader { get; private set; }
        public string? SessionHeader { get; private set; }
        public string? PlaceholderHeader { get; private set; }
        public string? UserAgent { get; private set; }

        public CatalogHttpFactory() => _client = new HttpClient(new Handler(this));
        public HttpClient GetClient(ProviderConfig provider) => _client;
        public void Dispose() => _client.Dispose();

        private sealed class Handler(CatalogHttpFactory owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                owner.RequestCount++;
                owner.SentHeaders = request.Headers.NonValidated.ToDictionary(
                    pair => pair.Key, pair => string.Join(",", pair.Value), StringComparer.OrdinalIgnoreCase);
                owner.RouteHeader = Header(request.Headers, "X-Route");
                owner.SessionHeader = Header(request.Headers, "x-opencode-session");
                owner.PlaceholderHeader = Header(request.Headers, "X-Placeholder");
                owner.UserAgent = Header(request.Headers, "User-Agent");
                var body = request.Method == HttpMethod.Get
                    ? """
                      {"data":[{"id":"example","type":"chat","recommended_api":"messages","api":{"messages":{}},
                      "capabilities":{"temperature":false},"modalities":{"input":["text","image"]},"context_length":262144,"max_output":8192}]}
                      """
                    : """{"choices":[{"message":{"content":"ok"},"finish_reason":"stop"}]}""";
                return Task.FromResult(new HttpResponseMessage(owner.StatusCode)
                {
                    Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
                });
            }
        }
    }
}
