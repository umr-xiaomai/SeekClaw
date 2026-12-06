using System.Text.Json;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Providers;
using Xunit;

namespace SeekClaw.Tests;

public sealed class ReasoningCapabilitiesTests
{
    [Theory]
    [InlineData("4", ReasoningLevel.Max, "max")]
    [InlineData("5", ReasoningLevel.XHigh, "xhigh")]
    [InlineData("6", ReasoningLevel.Ultra, "ultra")]
    [InlineData("\"Max\"", ReasoningLevel.Max, "max")]
    [InlineData("\"xHigh\"", ReasoningLevel.XHigh, "xhigh")]
    [InlineData("\"ULTRA\"", ReasoningLevel.Ultra, "ultra")]
    [InlineData("\"auto\"", ReasoningLevel.Auto, "auto")]
    public void ReasoningLevel_PreservesLegacyAndAutoJson(string input, ReasoningLevel level, string output)
    {
        Assert.Equal(level, JsonSerializer.Deserialize<ReasoningLevel>(input));
        Assert.Equal($"\"{output}\"", JsonSerializer.Serialize(level));
    }

    [Fact]
    public void ResolveReasoning_UsesExactManualThenCatalogThenProtocolVerifiedRule()
    {
        var provider = new ProviderConfig { Id = "provider" };
        var model = new ModelConfig
        {
            Id = "gpt-5.2",
            Capabilities = new() { MaxReasoningLevel = ReasoningLevel.Ultra, Thinking = true },
            CatalogCapabilities = new()
            {
                Protocol = "openai",
                SupportedReasoningLevels = [ReasoningLevel.Max, ReasoningLevel.XHigh, ReasoningLevel.Ultra, ReasoningLevel.Auto],
                DefaultReasoningLevel = ReasoningLevel.XHigh,
            },
        };
        var resolved = ModelCapabilityResolver.ResolveReasoning(provider, model);
        Assert.Equal(ReasoningCapabilitySource.Catalog, resolved.Source);
        Assert.Equal([ReasoningLevel.XHigh, ReasoningLevel.Max], resolved.OrdinaryLevels);
        Assert.Equal(ReasoningLevel.XHigh, resolved.CatalogDefault);

        model.Capabilities.SupportedReasoningLevels = [];
        resolved = ModelCapabilityResolver.ResolveReasoning(provider, model);
        Assert.Equal(ReasoningCapabilitySource.Manual, resolved.Source);
        Assert.Empty(resolved.OrdinaryLevels);

        model.Capabilities.SupportedReasoningLevels = null;
        model.CatalogCapabilities.SupportedReasoningLevels = null;
        model.CatalogCapabilities.SupportsReasoning = false;
        Assert.Empty(ModelCapabilityResolver.ResolveReasoning(provider, model).OrdinaryLevels);
        model.CatalogCapabilities.SupportsReasoning = true;
        resolved = ModelCapabilityResolver.ResolveReasoning(provider, model);
        Assert.Equal(ReasoningCapabilitySource.BuiltIn, resolved.Source);
        Assert.Equal(ReasoningLevel.XHigh, resolved.OrdinaryLevels[^1]);
        Assert.Equal(ReasoningLevel.Ultra, model.Capabilities.MaxReasoningLevel);

        provider.Kind = "anthropic";
        Assert.Empty(ModelCapabilityResolver.ResolveReasoning(provider, model).OrdinaryLevels);
        Assert.Null(ModelCapabilityResolver.ResolveReasoning(provider, model).CatalogDefault);
    }

    [Fact]
    public void ResolveDefault_UsesCanonicalModelPreferenceAndKeepsChildOnOrdinaryLevels()
    {
        var config = new SeekClawConfig();
        var provider = new ProviderConfig { Id = "Provider" };
        var model = new ModelConfig
        {
            Id = "namespace/model",
            Capabilities = new()
            {
                SupportedReasoningLevels = [ReasoningLevel.Low, ReasoningLevel.High, ReasoningLevel.Medium, ReasoningLevel.Max],
                DefaultReasoningLevel = ReasoningLevel.Max,
            },
            CatalogCapabilities = new() { DefaultReasoningLevel = ReasoningLevel.Low },
        };
        config.ReasoningPreferences["provider/namespace/model"] = ReasoningLevel.Ultra;
        Assert.Equal("Provider/namespace/model", ModelCapabilityResolver.PreferenceKey(provider, model));
        Assert.Equal(ReasoningLevel.Ultra, ModelCapabilityResolver.ResolveMainDefault(config, provider, model));
        Assert.Equal(ReasoningLevel.Low, ModelCapabilityResolver.ResolveChildDefault(provider, model));

        config.ReasoningPreferences["provider/namespace/model"] = ReasoningLevel.XHigh;
        Assert.Equal(ReasoningLevel.Max, ModelCapabilityResolver.ResolveMainDefault(config, provider, model));
        model.Capabilities.DefaultReasoningLevel = ReasoningLevel.XHigh;
        Assert.Equal(ReasoningLevel.Low, ModelCapabilityResolver.ResolveMainDefault(config, provider, model));
        model.CatalogCapabilities.DefaultReasoningLevel = ReasoningLevel.Ultra;
        Assert.Equal(ReasoningLevel.Medium, ModelCapabilityResolver.ResolveMainDefault(config, provider, model));
        Assert.Equal(ReasoningLevel.Medium, ModelCapabilityResolver.ResolveChildDefault(provider, model));
        model.Capabilities.SupportedReasoningLevels = [ReasoningLevel.High, ReasoningLevel.Low];
        Assert.Equal(ReasoningLevel.Low, ModelCapabilityResolver.ResolveChildDefault(provider, model));
        model.Capabilities.SupportedReasoningLevels = [];
        Assert.Equal(ReasoningLevel.Auto, ModelCapabilityResolver.ResolveChildDefault(provider, model));
    }

    [Fact]
    public void LegacyOffPreference_FallsBackToMediumAndSendsSupportedEffort()
    {
        var request = NewRequest("gpt-5.4", "openai", ReasoningLevel.None);
        var config = new SeekClawConfig();
        config.ReasoningPreferences[ModelCapabilityResolver.PreferenceKey(request.Provider, request.Model)] = ReasoningLevel.None;

        var level = ModelCapabilityResolver.ResolveMainDefault(config, request.Provider, request.Model);

        Assert.Equal(ReasoningLevel.Medium, level);
        Assert.Equal("medium", OpenAiCompatibleClient.BuildBody(request with { ReasoningLevel = level })["reasoning_effort"]!.GetValue<string>());
    }

    [Fact]
    public void ConfigJson_RecoversUnrecognizedUserSelectionsWithoutDiscardingModelConfig()
    {
        var config = JsonSerializer.Deserialize("""
            {"reasoningPreferences":{"provider/first":"future-level","provider/second":0,"provider/third":"high"},
             "providers":[{"id":"provider","models":[{"id":"first","capabilities":{
                "defaultReasoningLevel":"unknown","supportedReasoningLevels":["none","medium","high"]}},
                {"id":"second","capabilities":{"defaultReasoningLevel":"none"}},{"id":"third"}]}]}
            """, SeekClawJsonContext.Default.SeekClawConfig)!;
        var provider = Assert.Single(config.Providers);

        Assert.Equal(ReasoningLevel.Medium, config.ReasoningPreferences["provider/first"]);
        Assert.Equal(ReasoningLevel.Medium, config.ReasoningPreferences["provider/second"]);
        Assert.Equal(ReasoningLevel.High, config.ReasoningPreferences["provider/third"]);
        Assert.Equal(ReasoningLevel.Medium, provider.Models[0].Capabilities.DefaultReasoningLevel);
        Assert.Equal(ReasoningLevel.Medium, provider.Models[1].Capabilities.DefaultReasoningLevel);
        Assert.Null(provider.Models[2].Capabilities.DefaultReasoningLevel);
        Assert.Contains(ReasoningLevel.None, provider.Models[0].Capabilities.SupportedReasoningLevels!);
    }

    [Fact]
    public void ConfigJson_RoundTripsCatalogManualPreferenceAndDelegationProvenance()
    {
        var config = JsonSerializer.Deserialize("""
            {"reasoningPreferences":{"PROVIDER/first":6},"providers":[{"id":"Provider","models":[
              {"id":"first","capabilities":{"supportedReasoningLevels":[4,5]},
                "catalogCapabilities":{"protocol":"openai","supportedReasoningLevels":["low","high"]},"subAgentEnabled":true},
              {"id":"second","subAgentEnabled":false},{"id":"legacy"}]}]}
            """, SeekClawJsonContext.Default.SeekClawConfig)!;
        var provider = config.Providers.Single();
        Assert.Equal(ReasoningLevel.Ultra, ModelCapabilityResolver.ResolveMainDefault(config, provider, provider.Models[0]));
        Assert.Equal([ReasoningLevel.XHigh, ReasoningLevel.Max], ModelCapabilityResolver.ResolveReasoning(provider, provider.Models[0]).OrdinaryLevels);
        var saved = JsonSerializer.Serialize(config, SeekClawJsonContext.Default.SeekClawConfig);
        var models = JsonDocument.Parse(saved).RootElement.GetProperty("providers")[0].GetProperty("models");
        Assert.True(models[0].GetProperty("subAgentEnabled").GetBoolean());
        Assert.False(models[1].GetProperty("subAgentEnabled").GetBoolean());
        Assert.Null(provider.Models[2].SubAgentEnabled);
        Assert.Contains("catalogCapabilities", models[0].GetRawText());
    }

    [Theory]
    [InlineData(" ULTRA ")]
    [InlineData("ulTra")]
    [InlineData("auto")]
    public void OpenAiBody_BlocksInternalModeAliases(string customAlias)
    {
        var request = NewRequest("custom", "openai", ReasoningLevel.Ultra) with
        {
            Model = new ModelConfig
            {
                Id = "custom",
                Capabilities = new() { SupportedReasoningLevels = [ReasoningLevel.Low, ReasoningLevel.XHigh, ReasoningLevel.Max, ReasoningLevel.Ultra] },
            },
        };
        request.Provider.ReasoningEffortMap = new() { ["ultra"] = "ultra", ["max"] = customAlias };
        var body = OpenAiCompatibleClient.BuildBody(request);
        Assert.Equal("max", body["reasoning_effort"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("gpt-6.2-astra", "max")]
    [InlineData("gpt-6.2-sol", "max")]
    [InlineData("gpt-5.6-sol", "max")]
    [InlineData("gpt-5.2", "xhigh")]
    [InlineData("gpt-5.1", "high")]
    [InlineData("unknown", null)]
    public void OpenAiBody_UltraMapsToHighestConfirmedOrdinarySetting(string modelId, string? expected)
    {
        var body = OpenAiCompatibleClient.BuildBody(NewRequest(modelId, "openai", ReasoningLevel.Ultra));
        Assert.Equal(expected, body["reasoning_effort"]?.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeepSeekBodies_UseNativeEffortForUltraAndOmitItForAuto(bool optimize)
    {
        var request = NewRequest("deepseek-v4-pro", "openai", ReasoningLevel.Ultra) with { OptimizeDeepSeek = optimize };
        request.Provider.ReasoningEffortMap = new() { ["max"] = "ULTRA", ["ultra"] = "ultra" };
        var body = OpenAiCompatibleClient.BuildBody(request);
        Assert.Equal("max", body["reasoning_effort"]?.GetValue<string>());
        Assert.Equal("enabled", body["thinking"]?["type"]?.GetValue<string>());
        request.Provider.Kind = "anthropic";
        body = AnthropicClient.BuildBody(request);
        Assert.Equal("max", body["output_config"]?["effort"]?.GetValue<string>());
        var automatic = request with { ReasoningLevel = ReasoningLevel.Auto, EnableThinking = true };
        Assert.Null(AnthropicClient.BuildBody(automatic)["output_config"]);
        Assert.Null(AnthropicClient.BuildBody(automatic)["thinking"]);
        var disabled = request with { ReasoningLevel = ReasoningLevel.None };
        Assert.Equal("disabled", AnthropicClient.BuildBody(disabled)["thinking"]?["type"]?.GetValue<string>());
    }

    [Fact]
    public void AnthropicBody_UltraUsesAdaptiveEffortOrBudgetAndOmitsUnknown()
    {
        var adaptive = AnthropicClient.BuildBody(NewRequest("claude-opus-4-7", "anthropic", ReasoningLevel.Ultra));
        Assert.Equal("adaptive", adaptive["thinking"]?["type"]?.GetValue<string>());
        Assert.Equal("max", adaptive["output_config"]?["effort"]?.GetValue<string>());
        var budget = AnthropicClient.BuildBody(NewRequest("claude-sonnet-4-5", "anthropic", ReasoningLevel.Ultra));
        Assert.True(budget["thinking"]?["budget_tokens"]!.GetValue<int>() > 0);
        Assert.Null(budget["output_config"]);
        var unknown = AnthropicClient.BuildBody(NewRequest("unknown", "anthropic", ReasoningLevel.Ultra));
        Assert.Null(unknown["thinking"]);
        Assert.Null(unknown["output_config"]);
    }

    [Fact]
    public void OpenAiBody_AutoAndExplicitNoneRemainDistinct()
    {
        var request = NewRequest("gpt-6-sol", "openai", ReasoningLevel.None) with { Temperature = 0.2 };
        var disabled = OpenAiCompatibleClient.BuildBody(request);
        Assert.Equal("none", disabled["reasoning_effort"]?.GetValue<string>());
        Assert.Equal(0.2, disabled["temperature"]?.GetValue<double>());
        Assert.Null(OpenAiCompatibleClient.BuildBody(request with { ReasoningLevel = ReasoningLevel.Auto })["reasoning_effort"]);
        var ultra = OpenAiCompatibleClient.BuildBody(request with { ReasoningLevel = ReasoningLevel.Ultra });
        Assert.Null(ultra["temperature"]);
    }

    private static LlmRequest NewRequest(string model, string protocol, ReasoningLevel level) => new()
    {
        Provider = new() { Id = "provider", Kind = protocol, BaseUrl = "https://example.test/v1" },
        Model = new() { Id = model },
        Messages = [ChatMessage.User("test")],
        ReasoningLevel = level,
    };
}
