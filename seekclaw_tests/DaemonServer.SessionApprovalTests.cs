using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests
{
    [Fact]
    public async Task SessionApprovalMode_ScopesChangesAndPreservesModeWhenResumingOrForking()
    {
        var workspace = CreateWorkspace("approval-project", "{\"mode\":\"manual\"}");
        var otherWorkspace = CreateWorkspace("another-project");
        var connection = await StartServerAsync(
            (session, _, _, _) => Task.FromResult(new AgentTurnResult(session.Header.ApprovalMode!, false, null)), workspace);
        long request = 0;

        async Task<JsonObject> Call(string method, JsonObject? parameters = null, string expected = "result")
        {
            var id = ++request;
            await connection.SendAsync(id, method, parameters);
            var result = await connection.ReadUntilAsync(response => (long?)response["id"] == id
                && (string?)response["event"] is "result" or "error" or "done");
            Assert.Equal(expected, (string?)result["event"]);
            return result;
        }

        var first = await Call("session.new");
        var firstId = (string)first["data"]!;
        Assert.Equal("manual", (string?)first["details"]?["approvalMode"]);
        var second = await Call("session.new", new JsonObject { ["approvalMode"] = "guardrail" });
        var secondId = (string)second["data"]!;

        await Call("agent.mode.switch", new JsonObject { ["sessionId"] = firstId, ["mode"] = "readonly" });
        await Call("agent.mode.switch", new JsonObject { ["global"] = true, ["mode"] = "full" });
        Assert.Equal("full", (string?)(await Call("agent.mode.get", new JsonObject { ["global"] = true }))["data"]);
        Assert.Equal("manual", (string?)(await Call("agent.mode.get"))["data"]);
        Assert.Equal("guardrail", (string?)(await Call("agent.mode.get", new JsonObject { ["sessionId"] = secondId }))["data"]);
        await Call("agent.mode.switch", new JsonObject { ["sessionId"] = firstId, ["workspace"] = otherWorkspace, ["mode"] = "full" }, "error");
        await Call("agent.mode.switch", new JsonObject { ["sessionId"] = firstId, ["mode"] = "unknown" }, "error");
        await Call("agent.mode.switch", new JsonObject { ["sessionId"] = "", ["mode"] = "full" }, "error");

        var fork = ParseData(await Call("session.fork", new JsonObject { ["id"] = firstId }));
        Assert.Equal("readonly", (string?)fork["approvalMode"]);
        await Call("session.resume", new JsonObject { ["id"] = firstId });
        Assert.Equal("readonly", (string?)(await Call("chat", new JsonObject { ["message"] = "test" }, "done"))["data"]);
        Assert.Equal("readonly", (string?)ParseData(await Call("session.get", new JsonObject { ["id"] = firstId }))["approvalMode"]);
    }

    [Fact]
    public async Task SessionApprovalMode_OnlyBlocksDowngradingTheParentOfAnActiveBroaderChild()
    {
        var connection = await StartServerAsync(null);
        var runtime = _runtime!;
        var workspace = runtime.Workspace;
        var parent = runtime.Sessions.Create(workspace, approvalMode: "full");
        var other = runtime.Sessions.Create(workspace, approvalMode: "full");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await runtime.SubAgentTasks.StartAsync(parent.Header.Id,
            new JsonObject { ["id"] = "active-child", ["mode"] = "full", ["runMode"] = "full" },
            async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new AgentTurnResult("", false, null);
            }, timeout.Token);

        async Task<JsonObject> Switch(long request, string sessionId)
        {
            await connection.SendAsync(request, "agent.mode.switch", new JsonObject
            {
                ["sessionId"] = sessionId, ["mode"] = "readonly",
            });
            return await connection.ReadUntilAsync(message => (long?)message["id"] == request
                && (string?)message["event"] is "result" or "error");
        }

        var rejected = await Switch(1, parent.Header.Id);
        Assert.Equal("error", (string?)rejected["event"]);
        Assert.Contains("broader permissions", (string)rejected["data"]!);
        Assert.Equal("full", runtime.Sessions.GetHeader(workspace, parent.Header.Id)!.ApprovalMode);
        Assert.Equal("result", (string?)(await Switch(2, other.Header.Id))["event"]);
        Assert.Equal("readonly", runtime.Sessions.GetHeader(workspace, other.Header.Id)!.ApprovalMode);

        await runtime.SubAgentTasks.CancelAsync(parent.Header.Id, "active-child", timeout.Token);
        Assert.Equal("result", (string?)(await Switch(3, parent.Header.Id))["event"]);
        Assert.Equal("readonly", runtime.Sessions.GetHeader(workspace, parent.Header.Id)!.ApprovalMode);
    }
}
