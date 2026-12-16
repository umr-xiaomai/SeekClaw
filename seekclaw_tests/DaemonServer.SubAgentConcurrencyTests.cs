using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests
{
    [Fact]
    public async Task SubAgentConcurrencyRoutesValidateScopeAndBroadcastSessionChanges()
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));
        var observer = await ConnectServerAsync(_server!);
        var runtime = _runtime!;
        var session = runtime.Sessions.Create(runtime.Workspace).Header.Id;
        var other = runtime.Sessions.Create(runtime.Workspace).Header.Id;
        var child = runtime.Sessions.Create(runtime.Workspace, parentSessionId: session).Header.Id;
        await observer.SendAsync(1, "ping");
        Assert.Equal("pong", (string?)(await observer.ReadAsync())["event"]);

        async Task<JsonObject> Call(long requestId, string action, JsonObject parameters)
        {
            await connection.SendAsync(requestId, $"subagent.concurrency.{action}", parameters);
            return await connection.ReadUntilAsync(message => (long?)message["id"] == requestId);
        }

        var defaults = ParseData(await Call(10, "get", new() { ["id"] = session }));
        Assert.Null(defaults["sessionLimit"]);
        Assert.Equal(3, (int?)defaults["normalLimit"]);
        Assert.Equal(3, (int?)defaults["ultraLimit"]);
        Assert.Equal(3, (int?)defaults["defaultLimit"]);
        Assert.Equal(100, (int?)defaults["maxLimit"]);
        Assert.Null(defaults["globalLimit"]);
        Assert.Null(defaults["normalProviderLimit"]);
        Assert.Null(defaults["ultraProviderLimit"]);
        Assert.Equal(10, (int?)defaults["turnStartLimit"]);

        var changed = ParseData(await Call(11, "set", new() { ["id"] = session, ["limit"] = 100 }));
        Assert.Equal(100, (int?)changed["sessionLimit"]);
        Assert.Equal(100, (int?)changed["normalLimit"]);
        Assert.Equal(100, (int?)changed["ultraLimit"]);
        Assert.Equal(100, (int?)changed["turnStartLimit"]);
        var broadcast = await observer.ReadUntilAsync(message => (string?)message["event"] == "subagent.concurrency.changed");
        Assert.Equal(session, (string?)broadcast["sessionId"]);

        var otherSnapshot = ParseData(await Call(12, "get", new() { ["id"] = other }));
        Assert.Null(otherSnapshot["sessionLimit"]);
        Assert.Equal(3, (int?)otherSnapshot["normalLimit"]);
        var reset = ParseData(await Call(13, "set", new() { ["id"] = session, ["limit"] = null }));
        Assert.Null(reset["sessionLimit"]);
        Assert.Equal(3, (int?)reset["normalLimit"]);
        Assert.Equal(3, (int?)reset["ultraLimit"]);

        Assert.Equal("error", (string?)(await Call(14, "set", new() { ["id"] = session, ["limit"] = 101 }))["event"]);
        Assert.Equal("error", (string?)(await Call(15, "get", new() { ["id"] = session, ["global"] = true }))["event"]);
        Assert.Equal("error", (string?)(await Call(16, "get", new() { ["id"] = child }))["event"]);
        Assert.Equal("error", (string?)(await Call(17, "set", new() { ["id"] = session }))["event"]);
        Assert.Equal("error", (string?)(await Call(18, "set", new() { ["id"] = session, ["limit"] = 0 }))["event"]);
        Assert.Equal("error", (string?)(await Call(19, "set", new() { ["id"] = session, ["limit"] = 1.5 }))["event"]);
        Assert.Equal("error", (string?)(await Call(20, "set", new() { ["id"] = session, ["limit"] = "3" }))["event"]);
        var minimum = ParseData(await Call(21, "set", new() { ["id"] = session, ["limit"] = 1 }));
        Assert.Equal(1, (int?)minimum["sessionLimit"]);
    }
}
