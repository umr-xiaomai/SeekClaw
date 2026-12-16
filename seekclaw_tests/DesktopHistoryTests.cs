using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Coordination;
using SeekClaw.Runtime.Daemon;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed class DesktopHistoryTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "seekclaw-desktop-history", Guid.NewGuid().ToString("N"));
    private readonly WorkspaceInfo _workspace;
    private readonly SeekClawRuntime _runtime;
    private readonly DaemonAdminApi _api;

    public DesktopHistoryTests()
    {
        _workspace = new WorkspaceInfo { Root = Path.Combine(_root, "workspace"), ProjectKinds = [] };
        Directory.CreateDirectory(_workspace.Root);
        _runtime = SeekClawRuntime.CreateIsolated(_workspace, configureServices: services => services
            .AddSingleton<IConfigStore>(new ConfigStore(Path.Combine(_root, "config.json"), Path.Combine(_root, "state.json")))
            .AddSingleton(new SeekClawDatabase(Path.Combine(_root, "test.db"))));
        _api = new DaemonAdminApi(_runtime, new WorkspaceManager().CreateGlobal(Path.Combine(_root, "global")), new FileLockCoordinator());
    }

    [Fact]
    public void LatestOlderAndIncrementalPagesUseAbsolutePositions()
    {
        var session = _runtime.Sessions.Create(_workspace);
        for (var i = 0; i < 5; i++) _runtime.Sessions.Append(session, ChatMessage.User($"message {i}"));

        var latest = Get(session, new JsonObject { ["limit"] = 2 });
        Assert.Equal(new[] { 3, 4 }, Positions(latest));
        var older = Get(session, new JsonObject
        {
            ["limit"] = 2,
            ["before"] = latest["history"]!["before"]!.DeepClone(),
            ["version"] = latest["history"]!["version"]!.DeepClone(),
        });
        Assert.Equal(new[] { 1, 2 }, Positions(older));

        _runtime.Sessions.Append(session, ChatMessage.Assistant("new response"));
        _runtime.Sessions.Append(session, ChatMessage.User("new prompt"));
        var delta = Get(session, After(latest, 1));
        Assert.Equal(new[] { 5 }, Positions(delta));
        Assert.True(delta["history"]!["moreAfter"]!.GetValue<bool>());
        var tail = Get(session, After(delta, 1));
        Assert.Equal(new[] { 6 }, Positions(tail));
        Assert.False(tail["history"]!["moreAfter"]!.GetValue<bool>());
        var unchanged = Get(session, After(tail, 1));
        Assert.Empty(Positions(unchanged));
        Assert.Equal(tail["history"]!["after"]!.GetValue<string>(), unchanged["history"]!["after"]!.GetValue<string>());
    }

    [Fact]
    public void TimelineContainsOnlyOlderPromptExcerptsFromTheSameSnapshot()
    {
        var session = _runtime.Sessions.Create(_workspace);
        var image = new ChatImageAttachment("pic", "file.png", "image/png", new string('A', 80_000), 60_000);
        var first = new string('x', 255) + "\U0001F4CB" + new string('y', 40_000);
        _runtime.Sessions.Append(session, ChatMessage.User(first));
        _runtime.Sessions.Append(session, ChatMessage.Assistant("answer not in preview"));
        _runtime.Sessions.Append(session, ChatMessage.ToolResult("call", "test", "tool not in preview", true));
        _runtime.Sessions.Append(session, ChatMessage.User("", [image]));
        const string attachment = "[用户已附加以下本地文件。请直接根据任务需求调用相应的工具（如 read_file、bash 等）读取和处理这些文件，无需让用户手动提供文件路径]：\n- 文件名: \"notes\" | 绝对路径: \"/tmp/notes\"\n\n";
        _runtime.Sessions.Append(session, ChatMessage.User(attachment + "请直接查看、分析并处理以上附加的文件。"));
        _runtime.Sessions.Append(session, ChatMessage.User(attachment + "用户指示：\n查看附件"));
        _runtime.Sessions.Append(session, ChatMessage.User("current"));
        _runtime.Sessions.Append(session, ChatMessage.Assistant("last"));

        Assert.Null(Get(session, new JsonObject { ["limit"] = 2 })["history"]!["earlierTurns"]);
        var latest = Get(session, new JsonObject { ["limit"] = 2, ["includeTimeline"] = true });
        Assert.Equal(new[] { 6, 7 }, Positions(latest));
        var prompts = latest["history"]!["earlierTurns"]!.AsArray();
        Assert.Equal(4, prompts.Count);
        Assert.Equal(new string('x', 255) + "\u2026", prompts[0]!["text"]!.GetValue<string>());
        Assert.True(prompts[1]!["hasImages"]!.GetValue<bool>());
        Assert.True(prompts[2]!["hasFiles"]!.GetValue<bool>());
        Assert.Equal("", prompts[2]!["text"]!.GetValue<string>());
        Assert.Equal("查看附件", prompts[3]!["text"]!.GetValue<string>());
        Assert.DoesNotContain("/tmp/notes", prompts.ToJsonString());
        Assert.True(prompts.ToJsonString().Length < 2048);
        var older = Get(session, new JsonObject
        {
            ["limit"] = 6, ["includeTimeline"] = true,
            ["before"] = latest["history"]!["before"]!.DeepClone(),
            ["version"] = latest["history"]!["version"]!.DeepClone()
        });
        Assert.Null(older["history"]!["earlierTurns"]);
        var fullPrompts = older["messages"]!.AsArray().Where(row => row!["role"]!.GetValue<string>() == "user").ToArray();
        Assert.Equal(fullPrompts.Select(row => row!["historyMessageId"]!.GetValue<string>()),
            prompts.Select(row => row!["historyMessageId"]!.GetValue<string>()));
        Assert.Equal(fullPrompts.Select(row => row!["timestamp"]!.GetValue<long>()),
            prompts.Select(row => row!["timestamp"]!.GetValue<long>()));

        var after = After(latest, 2);
        after["includeTimeline"] = true;
        Assert.Null(Get(session, after.DeepClone().AsObject())["history"]!["earlierTurns"]);
        _runtime.Sessions.ReplaceHistory(session, [ChatMessage.User("replaced"), ChatMessage.Assistant("new"), ChatMessage.User("last")]);
        var refreshed = Get(session, after);
        Assert.True(refreshed["history"]!["reset"]!.GetValue<bool>());
        Assert.Equal("replaced", Assert.Single(refreshed["history"]!["earlierTurns"]!.AsArray())!["text"]!.GetValue<string>());
    }

    [Fact]
    public void ScreenshotConversationDefersAttachmentsAndReadsOnlyTheNewTail()
    {
        var session = _runtime.Sessions.Create(_workspace);
        for (var i = 0; i < 12; i++)
        {
            var data = new byte[512 * 1024];
            new Random(i).NextBytes(data);
            var image = new ChatImageAttachment($"img-{i}", $"mock-{i}.png", "image/png", Convert.ToBase64String(data), data.Length);
            _runtime.Sessions.Append(session, ChatMessage.User($"read screenshot {i}", [image], true));
            _runtime.Sessions.Append(session, new ChatMessage
            {
                Role = ChatRole.Assistant,
                ToolCalls = [new($"call-{i}", "read_file", "{}")],
            });
            _runtime.Sessions.Append(session, ChatMessage.ToolResult($"call-{i}", "read_file", new string('y', 32768), true));
            _runtime.Sessions.Append(session, ChatMessage.Assistant($"summary {i}"));
        }
        var legacy = _api.GetSession(new JsonObject { ["id"] = session.Header.Id });
        var compact = _api.GetSession(new JsonObject { ["id"] = session.Header.Id, ["history"] = new JsonObject { ["limit"] = 64 } });
        var page = JsonNode.Parse(compact)!.AsObject();
        Assert.Equal(48, page["messages"]!.AsArray().Count);
        _runtime.Sessions.Append(session, ChatMessage.Assistant("one more reply"));
        var delta = Get(session, After(page, 64));
        var fullSize = Encoding.UTF8.GetByteCount(legacy);
        var compactSize = Encoding.UTF8.GetByteCount(compact);
        var deltaSize = Encoding.UTF8.GetByteCount(delta.ToJsonString());
        Console.WriteLine($"History JSON bytes: full={fullSize}, page={compactSize}, delta={deltaSize}");
        Assert.True(compactSize < fullSize / 100);
        Assert.True(deltaSize < compactSize / 5);
        Assert.Equal(new[] { 48 }, Positions(delta));
    }

    [Fact]
    public void OldResponseKeepsBodiesAndOptInPageDefersOnlyLargeToolData()
    {
        var session = _runtime.Sessions.Create(_workspace);
        var image = new string('A', 80_000);
        var input = "{\"body\":\"" + new string('x', 10_000) + "\"}";
        var output = new string('o', 12_000);
        var diff = "--- a/file.txt\n+++ b/file.txt\n@@ -1 +1 @@\n-old\n+" + new string('n', 10_000);
        _runtime.Sessions.Append(session, ChatMessage.User("prompt",
            [new("same-id", "first.png", "image/png", image, 60000), new("same-id", "second.png", "image/png", "Zg==", 1)]));
        _runtime.Sessions.Append(session, new ChatMessage
        {
            Role = ChatRole.Assistant, ModelRef = "test/model",
            ToolCalls = [new("call", "apply_patch", input), new("small", "read_file", "{}")],
        });
        _runtime.Sessions.Append(session, ChatMessage.ToolResult("call", "apply_patch", output, true, diff, "file.txt",
            structuredContent: new JsonObject { ["answer"] = 42 }));
        _runtime.Sessions.Append(session, ChatMessage.ToolResult("small", "read_file", "short result", true));

        var full = Get(session);
        var page = Get(session, new JsonObject());
        Assert.Null(full["history"]);
        Assert.Equal(image, full["messages"]![0]!["images"]![0]!["data"]!.GetValue<string>());
        Assert.Equal(input, full["messages"]![1]!["toolCalls"]![0]!["input"]!.GetValue<string>());
        Assert.Equal(output, full["messages"]![2]!["text"]!.GetValue<string>());
        Assert.Equal(diff, full["messages"]![2]!["toolDiff"]!.GetValue<string>());
        Assert.Equal("test/model", page["modelRef"]!.GetValue<string>());
        Assert.True(page.ToJsonString().Length < full.ToJsonString().Length / 5);

        var rows = page["messages"]!.AsArray();
        Assert.Equal("", rows[0]!["images"]![0]!["data"]!.GetValue<string>());
        Assert.Equal("Zg==", Detail(session, rows[0]!, "image", 1)["data"]!.GetValue<string>());
        Assert.Equal(image, Detail(session, rows[0]!, "image", 0)["data"]!.GetValue<string>());
        Assert.Null(rows[1]!["toolCalls"]![0]!["input"]);
        Assert.Equal(input, Detail(session, rows[1]!, "toolInput", 0)["input"]!.GetValue<string>());
        Assert.Equal("{}", rows[1]!["toolCalls"]![1]!["input"]!.GetValue<string>());
        Assert.True(rows[2]!["historyToolResult"]!.GetValue<bool>());
        Assert.Equal(output, Detail(session, rows[2]!, "toolResult")["output"]!.GetValue<string>());
        Assert.Equal(42, Detail(session, rows[2]!, "toolResult")["structuredContent"]!["answer"]!.GetValue<int>());
        Assert.Equal(diff, Detail(session, rows[2]!, "diff")["diff"]!.GetValue<string>());
        Assert.Equal(1, rows[2]!["toolAddedLines"]!.GetValue<int>());
        Assert.Equal(1, rows[2]!["toolRemovedLines"]!.GetValue<int>());
        Assert.Equal("short result", rows[3]!["text"]!.GetValue<string>());
        Assert.Null(rows[3]!["historyToolResult"]);
    }

    [Fact]
    public void CursorsAndBodiesCannotCrossForksOrReviveReplacedRows()
    {
        var session = _runtime.Sessions.Create(_workspace);
        _runtime.Sessions.Append(session, ChatMessage.User("keep", [new("image", "x.png", "image/png", "Zg==", 1)]));
        _runtime.Sessions.Append(session, ChatMessage.Assistant("discard"));
        var first = Get(session, new JsonObject());
        var firstMessage = first["messages"]![0]!;
        var secondMessage = first["messages"]![1]!;
        var fork = _runtime.Sessions.Fork(_workspace, session.Header.Id);

        Assert.True(Get(fork, After(first, 2))["history"]!["reset"]!.GetValue<bool>());
        Assert.Throws<DaemonRequestException>(() => Detail(fork, firstMessage, "image", 0));
        Assert.Throws<DaemonRequestException>(() => Detail(session, firstMessage, "image", 9));

        _runtime.Sessions.Truncate(_workspace, session.Header.Id, 1);
        _runtime.Sessions.Append(session, ChatMessage.Assistant("replacement"));
        var refreshed = Get(session, After(first, 2));
        Assert.True(refreshed["history"]!["reset"]!.GetValue<bool>());
        Assert.Equal("replacement", refreshed["messages"]![1]!["text"]!.GetValue<string>());
        Assert.Throws<DaemonRequestException>(() => Detail(session, secondMessage, "toolInput", 0));
        Assert.Equal("Zg==", Detail(session, firstMessage, "image", 0)["data"]!.GetValue<string>());

        _runtime.Sessions.ReplaceHistory(session, [ChatMessage.User("rewrite")]);
        Assert.True(Get(session, After(refreshed, 2))["history"]!["reset"]!.GetValue<bool>());
        Assert.Throws<DaemonRequestException>(() => Detail(session, firstMessage, "image", 0));
    }

    [Fact]
    public void PagedTruncationRequiresTheOriginalMessageAtItsAbsolutePosition()
    {
        var session = _runtime.Sessions.Create(_workspace);
        for (var i = 0; i < 70; i++)
            _runtime.Sessions.Append(session, ChatMessage.User("keep " + i));
        _runtime.Sessions.Append(session, ChatMessage.User("retry"));
        _runtime.Sessions.Append(session, ChatMessage.Assistant("failed"));
        var page = Get(session, new JsonObject { ["limit"] = 2 });
        var target = page["messages"]![0]!;
        var request = new JsonObject
        {
            ["id"] = session.Header.Id, ["messageId"] = target["historyMessageId"]!.DeepClone(), ["keepCount"] = 0,
        };
        Assert.Throws<InvalidOperationException>(() => _api.TruncateSession(request));
        Assert.Equal(72, _runtime.Sessions.Load(_workspace, session.Header.Id)!.Messages.Count);
        request["keepCount"] = target["transcriptIndex"]!.DeepClone();
        Assert.Equal("70", _api.TruncateSession(request));
        var remaining = _runtime.Sessions.Load(_workspace, session.Header.Id)!;
        Assert.Equal(70, remaining.Messages.Count);
        Assert.Equal("keep 69", remaining.Messages[^1].Text);
        _runtime.Sessions.Append(remaining, ChatMessage.User("replacement"));
        Assert.Throws<InvalidOperationException>(() => _api.TruncateSession(request));
        Assert.Equal("replacement", _runtime.Sessions.Load(_workspace, session.Header.Id)!.Messages[^1].Text);
    }

    private JsonObject Get(AgentSession session, JsonObject? history = null) =>
        JsonNode.Parse(_api.GetSession(new JsonObject { ["id"] = session.Header.Id, ["history"] = history }))!.AsObject();

    private JsonObject Detail(AgentSession session, JsonNode row, string kind, int? index = null) =>
        JsonNode.Parse(_api.GetSessionHistoryDetail(new JsonObject
        {
            ["id"] = session.Header.Id,
            ["messageId"] = row["historyMessageId"]!.DeepClone(),
            ["kind"] = kind,
            ["index"] = index,
        }))!.AsObject();

    private static int[] Positions(JsonObject response) =>
        response["messages"]!.AsArray().Select(row => row!["transcriptIndex"]!.GetValue<int>()).ToArray();

    private static JsonObject After(JsonObject response, int limit) => new()
    {
        ["limit"] = limit,
        ["after"] = response["history"]!["after"]!.DeepClone(),
        ["version"] = response["history"]!["version"]!.DeepClone(),
    };

    public async ValueTask DisposeAsync()
    {
        await _runtime.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
