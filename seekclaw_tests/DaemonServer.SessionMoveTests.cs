using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests
{
    [Fact]
    public async Task SessionMove_RoundTripsProjectsAndGlobalWithHistoryAndSubagents()
    {
        var a = CreateWorkspace("move-a");
        var b = CreateWorkspace("move-b");
        string? executedIn = null;
        var connection = await StartServerAsync((_, workspace, _, _) =>
        {
            executedIn = workspace.WorkingDirectory;
            return Task.FromResult(new AgentTurnResult("ok", false, null));
        }, a);
        var runtime = _runtime!;
        var source = runtime.Workspace;
        var target = runtime.Workspaces.Detect(b);
        runtime.Projects.Upsert("a", a, "A");
        runtime.Projects.Upsert("b", b, "B");
        var session = runtime.Sessions.Create(source);
        var id = session.Header.Id;
        runtime.Sessions.Append(session, ChatMessage.User("original prompt"));
        runtime.Sessions.UpdateMetadata(source, id, title: "retained title");
        Assert.True(runtime.Sessions.TrySaveContextCheckpoint(session, 1, session.Messages[0], "summary"));
        var child = runtime.Sessions.Create(source, parentSessionId: id);
        runtime.Sessions.Append(child, ChatMessage.User("child prompt"));
        new ExecutionRecordStore(runtime.Database).Put("subagent", "task", id, new JsonObject
        {
            ["id"] = "task", ["parent"] = id, ["status"] = "completed", ["sessionId"] = child.Header.Id,
            ["workspace"] = a, ["executionWorkspace"] = a, ["sessionWorkspace"] = a, ["sessionGlobal"] = false
        });

        await connection.SendAsync(1, "session.move", new JsonObject { ["workspace"] = a, ["id"] = id, ["targetProjectId"] = "b" });
        Assert.Equal(id, (string?)(await connection.ReadAsync())["data"]);
        Assert.Empty(runtime.Sessions.List(source));
        Assert.Equal("retained title", Assert.Single(runtime.Sessions.List(target)).Title);
        var moved = runtime.Sessions.Load(target, id)!;
        Assert.Equal(b, moved.Header.Workspace);
        Assert.Equal(session.MessageIds, moved.MessageIds);
        Assert.Equal("summary", moved.ContextCheckpoint?.Summary);
        Assert.Equal("child prompt", Assert.Single(runtime.Sessions.Load(target, child.Header.Id)!.Messages).Text);
        Assert.Equal(b, (string?)runtime.SubAgentTasks.Get(id, "task")["sessionWorkspace"]);
        await connection.SendAsync(2, "chat", new JsonObject { ["workspace"] = b, ["sessionId"] = id, ["message"] = "continue" });
        await connection.ReadUntilAsync(item => (string?)item["event"] == "done");
        Assert.Equal(b, executedIn);

        await connection.SendAsync(3, "session.move", new JsonObject { ["workspace"] = b, ["id"] = id, ["targetGlobal"] = true });
        Assert.Equal(id, (string?)(await connection.ReadUntilAsync(item => (long?)item["id"] == 3))["data"]);
        Assert.Empty(runtime.Sessions.List(target));
        Assert.True((bool?)runtime.SubAgentTasks.Get(id, "task")["sessionGlobal"]);
        await connection.SendAsync(4, "session.get", new JsonObject { ["global"] = true, ["id"] = id });
        var global = ParseData(await connection.ReadUntilAsync(item => (long?)item["id"] == 4));
        Assert.Null(global["workspace"]);
        Assert.Null(global["executionWorkspace"]);
        Assert.Equal("original prompt", (string?)global["messages"]![0]!["text"]);

        await connection.SendAsync(5, "session.move", new JsonObject { ["global"] = true, ["id"] = id, ["targetProjectId"] = "a" });
        Assert.Equal(id, (string?)(await connection.ReadUntilAsync(item => (long?)item["id"] == 5))["data"]);
        Assert.Equal(id, Assert.Single(runtime.Sessions.List(source)).Id);
        Assert.Equal(a, runtime.Sessions.Load(source, child.Header.Id)?.Header.Workspace);
    }

    [Fact]
    public async Task SessionMove_RejectsBusyMissingOrConflictingTargetsWithoutLosingHistory()
    {
        var connection = await StartServerAsync(null);
        var runtime = _runtime!;
        var source = runtime.Workspace;
        var target = runtime.Workspaces.Detect(CreateWorkspace("conflict"));
        runtime.Projects.Upsert("target", target.Root, "B");
        var session = runtime.Sessions.Create(source);
        var id = session.Header.Id;
        var child = runtime.Sessions.Create(source, parentSessionId: id);
        runtime.Sessions.Append(session, ChatMessage.User("preserved"));
        async Task Reject(int request, string targetId, string reason)
        {
            await connection.SendAsync(request, "session.move", new JsonObject
            {
                ["workspace"] = source.Root, ["id"] = id, ["targetProjectId"] = targetId
            });
            var reply = await connection.ReadAsync();
            Assert.Equal("error", (string?)reply["event"]);
            Assert.Contains(reason, (string?)reply["data"]);
            Assert.Equal("preserved", Assert.Single(runtime.Sessions.Load(source, id)!.Messages).Text);
            Assert.NotNull(runtime.Sessions.Load(source, child.Header.Id));
            Assert.Null(runtime.Sessions.Load(target, id));
        }
        using (await runtime.Turns.AcquireAsync(runtime.Database.FilePath + "|" + SeekClawDatabase.ScopeKey(source) + "|" + id, default))
            await Reject(1, "target", "正在使用");
        await Reject(2, "missing", "目标项目");
        using var db = runtime.Database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO sessions(scope,id,reasoning_level,created_at,updated_at)
            VALUES ($scope,$id,0,$now,$now);
            """;
        command.Parameters.AddWithValue("$scope", SeekClawDatabase.ScopeKey(target));
        command.Parameters.AddWithValue("$id", child.Header.Id);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
        await Reject(3, "target", "相同 ID");
    }
}
