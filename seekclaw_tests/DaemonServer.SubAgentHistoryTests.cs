using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests
{
    [Theory]
    [InlineData("subagent", "spawn")]
    [InlineData("subagent", "followup")]
    [InlineData("invoke_subagent", null)]
    public async Task SubAgentHistoryRetainsBindingFieldsAndDefersLongInput(string name, string? action)
    {
        var connection = await StartServerAsync((_, _, _, _) => Task.FromResult(new AgentTurnResult("ok", false, null)));
        var runtime = _runtime!;
        var session = runtime.Sessions.Create(runtime.Workspace);
        var binding = new JsonObject
        {
            ["id"] = "child-task",
            ["role"] = "coder",
            ["name"] = "Planner",
            ["model"] = "provider/model",
        };
        if (action is not null) binding["action"] = action;
        var arguments = (JsonObject)binding.DeepClone();
        arguments["task"] = new string('x', 10_000);
        arguments["context"] = new string('y', 10_000);
        var input = arguments.ToJsonString();
        runtime.Sessions.Append(session, ChatMessage.User("prompt", null, startsTurn: true));
        runtime.Sessions.Append(session, new ChatMessage
        {
            Role = ChatRole.Assistant,
            ToolCalls = [new("call", name, input)],
        });

        await connection.SendAsync(1, "session.get", new JsonObject
        {
            ["id"] = session.Header.Id,
            ["history"] = new JsonObject { ["limit"] = 2 },
        });
        var page = ParseData(await connection.ReadUntilAsync(message => (long?)message["id"] == 1));
        Assert.True(page["messages"]![0]!["startsTurn"]!.GetValue<bool>());
        var row = page["messages"]![1]!;
        var call = row["toolCalls"]![0]!;
        Assert.Null(call["input"]);
        Assert.True(JsonNode.DeepEquals(binding, JsonNode.Parse(call["detail"]!.GetValue<string>())));

        await connection.SendAsync(2, "session.history.detail", new JsonObject
        {
            ["id"] = session.Header.Id,
            ["messageId"] = row["historyMessageId"]!.DeepClone(),
            ["kind"] = "toolInput",
            ["index"] = call["historyInputIndex"]!.DeepClone(),
        });
        var detail = ParseData(await connection.ReadUntilAsync(message => (long?)message["id"] == 2));
        Assert.Equal(input, detail["input"]!.GetValue<string>());
    }
}
