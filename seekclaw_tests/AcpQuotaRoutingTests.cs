using System.Text.Json.Nodes;
using SeekClaw.Runtime.Acp;
using SeekClaw.Runtime.Agents;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests
{
    [Fact]
    public async Task AcpQuota_RequiresLocalDesktopAndEnabledAcp_AndReturnsNormalizedData()
    {
        var connection = await StartServerAsync(null);
        var server = _server!;
        var executable = Path.Combine(_tempDir, "fake-agy");
        server.AcpProbeOverride = (_, _) => Task.FromResult<(string?, string?)>((executable, "1.5.20"));
        server.AcpClientOverride = (_, _, _, _) => throw new InvalidOperationException("Quota must not open an ACP session.");
        var reads = 0;
        server.AcpQuotaOverride = (path, cwd) =>
        {
            Assert.Equal(executable, path);
            Assert.True(Path.IsPathFullyQualified(cwd));
            Assert.Equal("quota", Path.GetFileName(cwd));
            Interlocked.Increment(ref reads);
            return Task.FromResult<AcpQuotaSnapshot>(new([
                new("Gemini Models", ["Gemini 4 Neon"], [new("weekly", 0, 123L, false), new("fiveHour", null, null, true)])
            ]));
        };

        var desktop = new JsonObject { ["clientSurface"] = "desktop", ["global"] = true };
        var disabled = await AcpRequest(connection, 1, "acp.quota", desktop);
        Assert.Empty(ParseData(disabled)["groups"]!.AsArray());
        Assert.Equal(0, reads);

        var enabled = await AcpRequest(connection, 2, "acp.update", new() { ["enabled"] = true });
        Assert.True(ParseData(enabled)["enabled"]!.GetValue<bool>());
        var restricted = await AcpRequest(connection, 3, "acp.quota", new() { ["clientSurface"] = "lan" });
        Assert.Equal("error", restricted["event"]!.GetValue<string>());
        Assert.Equal(0, reads);

        var quota = ParseData(await AcpRequest(connection, 4, "acp.quota", desktop));
        var group = Assert.Single(quota["groups"]!.AsArray())!;
        Assert.Equal("Gemini Models", group["label"]!.GetValue<string>());
        Assert.Equal("Gemini 4 Neon", Assert.Single(group["models"]!.AsArray())!.GetValue<string>());
        Assert.Equal(0, group["limits"]![0]!["remainingPercent"]!.GetValue<double>());
        Assert.Equal(123L, group["limits"]![0]!["resetsAt"]!.GetValue<long>());
        Assert.True(group["limits"]![1]!["disabled"]!.GetValue<bool>());
        Assert.Null(group["limits"]![1]!["remainingPercent"]);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task PendingAcpQuota_DoesNotDelayNativeSwitchOrReturnStaleQuota()
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("native", false, null)));
        var server = _server!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quota = new TaskCompletionSource<AcpQuotaSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.AcpProbeOverride = (_, _) => Task.FromResult<(string?, string?)>((Path.Combine(_tempDir, "fake-agy"), "1.5.20"));
        server.AcpClientOverride = (_, _, _, _) => throw new InvalidOperationException("Quota must not open an ACP session.");
        server.AcpQuotaOverride = (_, _) =>
        {
            started.TrySetResult();
            return quota.Task;
        };
        await AcpRequest(connection, 1, "acp.update", new() { ["enabled"] = true });
        await connection.SendAsync(2, "acp.quota", new() { ["clientSurface"] = "desktop", ["global"] = true });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var switched = await AcpRequest(connection, 3, "acp.update", new() { ["enabled"] = false }).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(ParseData(switched)["enabled"]!.GetValue<bool>());
            await connection.SendAsync(4, "chat", new()
            {
                ["clientSurface"] = "desktop", ["expectedBackend"] = "native", ["message"] = "continue natively"
            });
            var chat = await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 4
                && item["event"]?.GetValue<string>() is "done" or "error");
            Assert.Equal("done", chat["event"]!.GetValue<string>());
            Assert.Equal("native", chat["data"]!.GetValue<string>());
            Assert.False(quota.Task.IsCompleted);
        }
        finally
        {
            quota.TrySetResult(new([new("Gemini Models", ["Gemini 4 Neon"], [new("weekly", 25, null, false)])]));
        }
        var result = ParseData(await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 2));
        Assert.Empty(result["groups"]!.AsArray());
    }

}
