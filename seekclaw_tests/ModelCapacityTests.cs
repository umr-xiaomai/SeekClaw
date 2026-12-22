using System.Text.Json;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Tests;

public sealed class ModelCapacityTests
{
    [Theory]
    [InlineData("{}", true, true, 512000, 128000)]
    [InlineData("{\"contextWindowAuto\":false,\"maxOutputAuto\":false}", true, true, 512000, 128000)]
    [InlineData("{\"contextWindow\":1000000,\"maxOutput\":128000}", true, true, 512000, 128000)]
    [InlineData("{\"contextWindow\":500000,\"maxOutput\":128000}", false, true, 500000, 125000)]
    [InlineData("{\"contextWindow\":128000}", false, true, 128000, 32000)]
    [InlineData("{\"contextWindow\":1000000,\"maxOutput\":45000}", true, false, 512000, 45000)]
    [InlineData("{\"contextWindow\":128000,\"maxOutput\":8192,\"contextWindowAuto\":true,\"maxOutputAuto\":true}", true, true, 512000, 128000)]
    [InlineData("{\"contextWindow\":1000000,\"maxOutput\":128000,\"contextWindowAuto\":false,\"maxOutputAuto\":false}", false, false, 1000000, 128000)]
    [InlineData("{\"contextWindowAuto\":false,\"maxOutputAuto\":false,\"contextWindow\":1000000,\"maxOutput\":128000}", false, false, 1000000, 128000)]
    [InlineData("{\"contextWindow\":128000,\"maxOutput\":8192}", false, false, 128000, 8192)]
    public void Migration_PreservesExplicitModesAndUsesLegacySentinelsPerField(
        string json, bool contextAuto, bool outputAuto, int context, int output)
    {
        var model = JsonSerializer.Deserialize(json, SeekClawJsonContext.Default.ModelConfig)!;
        var saved = JsonSerializer.Serialize(model, SeekClawJsonContext.Default.ModelConfig);
        var reloaded = JsonSerializer.Deserialize(saved, SeekClawJsonContext.Default.ModelConfig)!;

        Assert.Equal(contextAuto, reloaded.ContextWindowAuto);
        Assert.Equal(outputAuto, reloaded.MaxOutputAuto);
        Assert.Equal(context, reloaded.EffectiveContextWindow);
        Assert.Equal(output, reloaded.EffectiveMaxOutput);
        var capacity = ModelCapabilityResolver.ResolveCapacity(reloaded);
        Assert.Equal(contextAuto ? ModelCapacitySource.Estimate : ModelCapacitySource.Manual, capacity.ContextWindowSource);
        Assert.Equal(outputAuto ? ModelCapacitySource.Estimate : ModelCapacitySource.Manual, capacity.MaxOutputSource);
    }

    [Theory]
    [InlineData("gpt-6.2-astra")]
    [InlineData("gpt-6.2-sol")]
    public void Capacity_ResolvesEachFieldAndReportsTheWinner(string modelId)
    {
        var model = new ModelConfig { Id = modelId, DetectedContextWindow = 640_000 };
        var provider = new ProviderConfig { Id = "gateway", Models = [model] };
        Assert.Equal(new(640_000, 128_000, ModelCapacitySource.Detected, ModelCapacitySource.BuiltIn),
            ModelCapabilityResolver.ResolveCapacity(provider, model));

        model.DetectedContextWindow = 0;
        model.DetectedMaxOutput = 80_000;
        Assert.Equal(new(1_050_000, 80_000, ModelCapacitySource.BuiltIn, ModelCapacitySource.Detected), new ModelInfo(provider, model).Capacity);

        model.ContextWindow = 1_000_000;
        model.MaxOutput = 128_000;
        Assert.Equal(new(1_000_000, 128_000, ModelCapacitySource.Manual, ModelCapacitySource.Manual),
            ModelCapabilityResolver.ResolveCapacity(model));
    }

    [Fact]
    public void ProgrammaticLegacySizedOverrides_AreManualAndPersistWithExplicitProvenance()
    {
        var model = new ModelConfig { ContextWindow = 1_000_000, MaxOutput = 128_000 };
        var expected = new ResolvedModelCapacity(1_000_000, 128_000, ModelCapacitySource.Manual, ModelCapacitySource.Manual);
        Assert.Equal(expected, ModelCapabilityResolver.ResolveCapacity(model));

        var saved = JsonSerializer.Serialize(model, SeekClawJsonContext.Default.ModelConfig);
        using var json = JsonDocument.Parse(saved);
        Assert.False(json.RootElement.GetProperty("contextWindowAuto").GetBoolean());
        Assert.False(json.RootElement.GetProperty("maxOutputAuto").GetBoolean());
        var reloaded = JsonSerializer.Deserialize(saved, SeekClawJsonContext.Default.ModelConfig)!;
        Assert.Equal(expected, ModelCapabilityResolver.ResolveCapacity(reloaded));
    }

    [Theory]
    [InlineData("custom", null, null, 32_000, ModelCapacitySource.Estimate)]
    [InlineData("custom", 64_000, null, 64_000, ModelCapacitySource.Manual)]
    [InlineData("custom", null, 64_000, 64_000, ModelCapacitySource.Detected)]
    [InlineData("gpt-5.2", null, null, 128_000, ModelCapacitySource.BuiltIn)]
    public void Capacity_OnlyEstimatedOutputIsCappedByContext(string modelId, int? manual, int? detected,
        int expected, ModelCapacitySource source)
    {
        var model = new ModelConfig { Id = modelId, DetectedContextWindow = 128_000, DetectedMaxOutput = detected };
        if (manual is { } output) model.MaxOutput = output;

        Assert.Equal(new ResolvedModelCapacity(128_000, expected, ModelCapacitySource.Detected, source),
            ModelCapabilityResolver.ResolveCapacity(model));
    }

    [Fact]
    public void Capacity_UnknownModelUsesIndependentDetectionAndEstimate()
    {
        var model = new ModelConfig { Id = "gpt-6.2-sol-unknown", DetectedMaxOutput = 16_000 };
        Assert.Equal(new(512_000, 16_000, ModelCapacitySource.Estimate, ModelCapacitySource.Detected),
            ModelCapabilityResolver.ResolveCapacity(model));
    }

    [Fact]
    public void RequestOutputLimit_CapsOnlyAutoDetectedOutputAtDefaultBudget()
    {
        var model = new ModelConfig
        {
            Id = "auto-large", ContextWindowAuto = true, MaxOutputAuto = true,
            DetectedContextWindow = 1_000_000, DetectedMaxOutput = 384_000,
        };
        var provider = new ProviderConfig { Id = "gateway", Models = [model] };
        Assert.Equal(384_000, ModelCapabilityResolver.ResolveCapacity(provider, model).MaxOutput);
        Assert.Equal(128_000, ModelCapabilityResolver.ResolveRequestOutputLimit(provider, model));

        model.MaxOutputAuto = false;
        model.MaxOutput = 200_000;
        Assert.Equal(200_000, ModelCapabilityResolver.ResolveRequestOutputLimit(provider, model));

        model.MaxOutputAuto = true;
        model.DetectedMaxOutput = 64_000;
        Assert.Equal(64_000, ModelCapabilityResolver.ResolveRequestOutputLimit(provider, model));
    }
}
