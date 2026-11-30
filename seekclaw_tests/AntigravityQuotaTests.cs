using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using SeekClaw.Runtime.Acp;
using SeekClaw.Runtime.Acp.Antigravity;

namespace SeekClaw.Tests;

public sealed class AntigravityQuotaTests
{
    private const string UsageJson = """
        {
          "status": "SUCCESS",
          "num_turns": 0,
          "response": "Account: example@example.test",
          "command": {
            "name": "usage",
            "data": {
              "description": "Account: example@example.test",
              "groups": [
                {
                  "name": "Gemini Models",
                  "description": "Models within this group: Gemini 4 Neon, Orchestrator (Neon), Gemini 4 Neon, example@example.test",
                  "buckets": [
                    {"window": "weekly", "remaining_fraction": 0, "reset_time": "2026-12-02T08:00:00.153Z"},
                    {"window": "5h", "disabled": true, "remaining_fraction": 0, "description": "Weekly limit reached"}
                  ]
                },
                {
                  "name": "Claude and GPT models",
                  "description": "Models within this group: Claude Sonnet 5.5, GPT-OSS 120B",
                  "buckets": [
                    {"window": "weekly", "remaining_fraction": 0.9777, "reset_time": "2026-12-07T17:00:00+08:00"},
                    {"window": "5h", "remaining_fraction": 0.9554, "reset_time": "2026-11-30T11:00:00Z"}
                  ]
                }
              ]
            }
          }
        }
        """;

    [Fact]
    public void NormalizesStructuredQuotasAndKeepsRawAccountDataPrivate()
    {
        var snapshot = Assert.IsType<AcpQuotaSnapshot>(AntigravityQuotaParser.Parse(UsageJson));
        Assert.Collection(snapshot.Groups, gemini =>
        {
            Assert.Equal("Gemini Models", gemini.Label);
            Assert.Equal(["Gemini 4 Neon", "Orchestrator (Neon)"], gemini.Models);
            Assert.Collection(gemini.Limits, weekly =>
            {
                Assert.Equal("weekly", weekly.Kind);
                Assert.Equal(0d, weekly.RemainingPercent);
                Assert.Equal(new DateTimeOffset(2026, 12, 2, 8, 0, 0, 153, TimeSpan.Zero).ToUnixTimeMilliseconds(), weekly.ResetsAt);
                Assert.False(weekly.Disabled);
            }, fiveHour =>
            {
                Assert.Equal("fiveHour", fiveHour.Kind);
                Assert.True(fiveHour.Disabled);
                Assert.Null(fiveHour.RemainingPercent);
                Assert.Null(fiveHour.ResetsAt);
            });
        }, thirdParty =>
        {
            Assert.Equal("Claude and GPT models", thirdParty.Label);
            Assert.Equal(["Claude Sonnet 5.5", "GPT-OSS 120B"], thirdParty.Models);
            Assert.Equal(97.77, thirdParty.Limits[0].RemainingPercent!.Value, 6);
            Assert.Equal(95.54, thirdParty.Limits[1].RemainingPercent!.Value, 6);
            Assert.Equal(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), thirdParty.Limits[0].ResetsAt);
        });

        var serialized = JsonSerializer.Serialize(snapshot);
        Assert.DoesNotContain("example@example.test", serialized);
        using var json = JsonDocument.Parse(serialized);
        var disabled = json.RootElement.GetProperty("groups")[0].GetProperty("limits")[1];
        Assert.True(disabled.GetProperty("disabled").GetBoolean());
        Assert.False(disabled.TryGetProperty("remainingPercent", out _));
        Assert.False(disabled.TryGetProperty("resetsAt", out _));
        Assert.False(json.RootElement.TryGetProperty("detail", out _));
    }

    [Theory]
    [InlineData("\"num_turns\": 0", "\"num_turns\": 1")]
    [InlineData("\"name\": \"usage\"", "\"name\": \"other\"")]
    [InlineData("\"status\": \"SUCCESS\"", "\"status\": \"ERROR\"")]
    public void RejectsOutputWithoutAConfirmedBuiltInUsageCommand(string original, string replacement)
    {
        Assert.Null(AntigravityQuotaParser.Parse(UsageJson.Replace(original, replacement, StringComparison.Ordinal)));
    }

    [Fact]
    public void IgnoresUnknownWindowsAndInvalidValuesWithoutZeroingThem()
    {
        const string input = """
            {"status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[null,
             {"name":"Future model family","description":"Not a model list","buckets":[
              {"window":"daily","remaining_fraction":0.5},
              {"window":"weekly","remaining_fraction":0.5,"reset_time":"bad"},
              {"window":"weekly","remaining_fraction":0.8},
              {"window":"5h","remaining_fraction":2,"reset_time":"bad"}]},
             {"name":"Unknown","buckets":[{"window":"weekly","remaining_fraction":-1}]}]}}}
            """;
        var snapshot = Assert.IsType<AcpQuotaSnapshot>(AntigravityQuotaParser.Parse(input));
        var group = Assert.Single(snapshot.Groups);
        Assert.Empty(group.Models);
        var limit = Assert.Single(group.Limits);
        Assert.Equal("weekly", limit.Kind);
        Assert.Equal(50d, limit.RemainingPercent);
        Assert.Null(limit.ResetsAt);
    }

    [Fact]
    public void TreatsMalformedMissingAndOversizeOutputAsUnavailable()
    {
        Assert.Null(AntigravityQuotaParser.Parse("{"));
        Assert.Null(AntigravityQuotaParser.Parse("Models & Quota"));
        Assert.Null(AntigravityQuotaParser.Parse("""
            {"status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[]}}}
            """));
        Assert.Null(AntigravityQuotaParser.Parse(UsageJson.PadRight(AntigravityQuotaParser.MaxOutputChars + 1)));
    }

    [Fact]
    public async Task ConcurrentWaitersShareOneRefreshAndCallerCancellationDoesNotStopIt()
    {
        var clock = new FakeTimeProvider();
        var completion = new TaskCompletionSource<AcpQuotaSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var quota = Assert.IsType<AcpQuotaSnapshot>(AntigravityQuotaParser.Parse(UsageJson));
        var calls = 0;
        var service = new AntigravityQuotaService((_, _) => { calls++; return completion.Task; }, clock);
        using var cancel = new CancellationTokenSource();
        var first = service.GetAsync("agy", "workspace", cancel.Token);
        var second = service.GetAsync("agy", "workspace");
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, calls);
        completion.SetResult(quota);
        Assert.Same(quota, await second);
        clock.Advance(TimeSpan.FromSeconds(44));
        Assert.Same(quota, await service.GetAsync("agy", "workspace"));
        Assert.Equal(1, calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Same(quota, await service.GetAsync("agy", "workspace"));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task UnavailableSnapshotExpiresSoonAndDifferentWorkspaceBypassesCache()
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        var service = new AntigravityQuotaService((_, _) =>
            Task.FromResult(new AcpQuotaSnapshot([], $"Unavailable {++calls}")), clock);

        var first = await service.GetAsync("agy", "workspace-a");
        Assert.Same(first, await service.GetAsync("agy", "workspace-a"));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.NotSame(first, await service.GetAsync("agy", "workspace-a"));
        Assert.Equal("Unavailable 3", (await service.GetAsync("agy", "workspace-b")).Detail);
        Assert.Equal("Unavailable 4", (await service.GetAsync("another-agy", "workspace-b")).Detail);
    }
}
