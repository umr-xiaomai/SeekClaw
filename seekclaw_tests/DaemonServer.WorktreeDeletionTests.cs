using System.Text.Json.Nodes;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Workspaces;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests
{
    private async Task<(TestConnection Connection, SeekClawRuntime Runtime)> StartWorktreeServerAsync(bool global = false)
    {
        var root = CreateWorkspace(global ? "global-state" : "test project");
        var app = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        await WorktreeManager.GitAsync(root, ["init"], CancellationToken.None);
        File.WriteAllText(Path.Combine(app, "package.json"), "{}");
        File.WriteAllText(Path.Combine(app, "source.txt"), "original");
        File.WriteAllText(Path.Combine(root, ".gitignore"), "*.local\n");
        await WorktreeManager.GitAsync(root, ["add", "."], CancellationToken.None);
        await WorktreeManager.GitAsync(root, ["-c", "user.name=Test", "-c", "user.email=test@localhost",
            "commit", "-m", "initial"], CancellationToken.None);
        var connection = await StartServerAsync(null, app, worktreeRoot: Path.Combine(_tempDir, "managed"));
        Assert.Equal(app, _runtime!.Workspace.Root);
        return (connection, _runtime!);
    }

    private static async Task<JsonObject> DeleteArchiveAsync(TestConnection connection, string id, int requestId = 1)
    {
        await connection.SendAsync(requestId, "session.delete", new JsonObject { ["id"] = id, ["requireArchived"] = true });
        return await connection.ReadAsync();
    }

    [Fact]
    public async Task ArchivedSessions_ForceDeleteRemovesOnlyOwnedWorktreesIncludingDirtyAndLockedChildren()
    {
        var (connection, runtime) = await StartWorktreeServerAsync();
        var workspace = runtime.Workspace;
        var root = workspace.Root;
        var parent = runtime.Sessions.Create(workspace).Header.Id;
        var child = runtime.Sessions.Create(workspace, parentSessionId: parent).Header.Id;
        var other = runtime.Sessions.Create(workspace).Header.Id;
        var sibling = await runtime.Worktrees.CreateAsync(root, other);
        var tree = await runtime.Worktrees.CreateAsync(root, parent);
        var execution = tree["workspacePath"]!.GetValue<string>();
        var isolated = await runtime.Worktrees.CreateAsync(execution, child);
        File.WriteAllText(Path.Combine(execution, "source.txt"), "edited");
        File.WriteAllText(Path.Combine(execution, "ignored.local"), "ignored");
        File.WriteAllText(Path.Combine(isolated["path"]!.GetValue<string>(), "new.txt"), "untracked");
        await WorktreeManager.GitAsync(root, ["worktree", "lock", isolated["path"]!.GetValue<string>()], CancellationToken.None);

        await connection.SendAsync(1, "session.archive", new JsonObject { ["id"] = parent });
        Assert.True(ParseData(await connection.ReadAsync())["archived"]!.GetValue<bool>());
        var response = await DeleteArchiveAsync(connection, parent, 2);
        Assert.Equal(parent, (string?)response["data"]);
        Assert.Null(runtime.Sessions.GetHeader(workspace, parent));
        Assert.Null(runtime.Sessions.GetHeader(workspace, child));
        Assert.NotNull(runtime.Sessions.GetHeader(workspace, other));
        Assert.Null(runtime.Worktrees.Get(root, parent));
        Assert.Null(runtime.Worktrees.Get(execution, child));
        Assert.Equal(other, (string?)Assert.Single(runtime.Worktrees.List())["taskId"]);
        var listing = await WorktreeManager.GitAsync(root, ["worktree", "list", "--porcelain"], CancellationToken.None);
        foreach (var removed in new[] { tree, isolated })
        {
            Assert.False(Directory.Exists(removed["path"]!.GetValue<string>()));
            Assert.DoesNotContain(removed["id"]!.GetValue<string>(), listing);
        }
        Assert.Contains(sibling["id"]!.GetValue<string>(), listing);
        Assert.Equal("original", File.ReadAllText(Path.Combine(sibling["workspacePath"]!.GetValue<string>(), "source.txt")));
        Assert.Equal("original", File.ReadAllText(Path.Combine(root, "source.txt")));
        Assert.Empty(await WorktreeManager.GitAsync(root, ["for-each-ref", "refs/seekclaw/worktrees/"], CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchivedSessions_ForceDeleteCleansIsolatedChildWithoutParentWorktree(bool global)
    {
        var (connection, runtime) = await StartWorktreeServerAsync(global);
        var workspace = global ? runtime.Workspaces.CreateGlobal(Path.Combine(_tempDir, "global-state")) : runtime.Workspace;
        var id = runtime.Sessions.Create(workspace).Header.Id;
        var child = runtime.Sessions.Create(workspace, parentSessionId: id).Header.Id;
        var tree = await runtime.Worktrees.CreateAsync(workspace.Root, child);
        runtime.Sessions.UpdateMetadata(workspace, id, archived: true);
        var target = new JsonObject { ["id"] = id, ["requireArchived"] = true };
        if (global) target["global"] = true;
        else target["workspace"] = workspace.Root;

        using (await runtime.Worktrees.AcquireExecutionAsync(workspace.Root, child, CancellationToken.None))
        {
            await connection.SendAsync(1, "session.delete", target.DeepClone().AsObject());
            Assert.Contains("使用中", (string?)(await connection.ReadAsync())["data"]);
            Assert.True(runtime.Sessions.GetHeader(workspace, id)!.Archived);
            Assert.True(Directory.Exists(tree["path"]!.GetValue<string>()));
        }
        await connection.SendAsync(2, "session.delete", target);
        Assert.Equal(id, (string?)(await connection.ReadAsync())["data"]);
        Assert.False(Directory.Exists(tree["path"]!.GetValue<string>()));
        Assert.Null(runtime.Sessions.GetHeader(workspace, child));
        Assert.Empty(runtime.Worktrees.List());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchivedSessions_ForceDeleteDropsSnapshotAndChildEvenWhenParentCheckoutIsGone(bool restore)
    {
        var (connection, runtime) = await StartWorktreeServerAsync();
        var workspace = runtime.Workspace;
        var root = workspace.Root;
        var id = runtime.Sessions.Create(workspace).Header.Id;
        var child = runtime.Sessions.Create(workspace, parentSessionId: id).Header.Id;
        var tree = await runtime.Worktrees.CreateAsync(root, id);
        var isolated = await runtime.Worktrees.CreateAsync(tree["workspacePath"]!.GetValue<string>(), child);
        var archived = await runtime.Worktrees.ArchiveAsync(root, id);
        var reference = archived["snapshotRef"]!.GetValue<string>();
        if (restore) await runtime.Worktrees.RestoreAsync(root, id);
        runtime.Sessions.UpdateMetadata(workspace, id, archived: true);

        var response = await DeleteArchiveAsync(connection, id);
        Assert.Equal(id, (string?)response["data"]);
        Assert.False(Directory.Exists(tree["path"]!.GetValue<string>()));
        Assert.False(Directory.Exists(isolated["path"]!.GetValue<string>()));
        Assert.Empty(await WorktreeManager.GitAsync(root, ["for-each-ref", reference], CancellationToken.None));
        Assert.Empty(runtime.Worktrees.List());
    }

    [Fact]
    public async Task ArchivedSessions_ForceDeleteRefusesChangedSnapshotBeforeTouchingCheckoutAndRetriesAfterPartialCleanup()
    {
        var (connection, runtime) = await StartWorktreeServerAsync();
        var workspace = runtime.Workspace;
        var root = workspace.Root;
        var id = runtime.Sessions.Create(workspace).Header.Id;
        await runtime.Worktrees.CreateAsync(root, id);
        var archived = await runtime.Worktrees.ArchiveAsync(root, id);
        var tree = await runtime.Worktrees.RestoreAsync(root, id);
        var reference = archived["snapshotRef"]!.GetValue<string>();
        var path = tree["path"]!.GetValue<string>();
        runtime.Sessions.UpdateMetadata(workspace, id, archived: true);
        await WorktreeManager.GitAsync(root, ["update-ref", reference, "HEAD"], CancellationToken.None);
        var rejected = await DeleteArchiveAsync(connection, id);
        Assert.Contains("快照已更改", (string?)rejected["data"]);
        Assert.True(Directory.Exists(path));
        Assert.True(runtime.Sessions.GetHeader(workspace, id)!.Archived);
        Assert.NotNull(runtime.Worktrees.Get(root, id));

        await WorktreeManager.GitAsync(root, ["update-ref", "-d", reference], CancellationToken.None);
        Assert.Equal(Path.Combine(_tempDir, "managed", tree["id"]!.GetValue<string>()), path);
        var outside = Path.Combine(_tempDir, "moved-checkout");
        Directory.Move(path, outside);
        var retry = await DeleteArchiveAsync(connection, id, 2);
        Assert.Equal(id, (string?)retry["data"]);
        Assert.True(Directory.Exists(outside));
        Assert.Empty(runtime.Worktrees.List());
        var listing = await WorktreeManager.GitAsync(root, ["worktree", "list", "--porcelain"], CancellationToken.None);
        Assert.DoesNotContain(tree["id"]!.GetValue<string>(), listing);
    }

    [Fact]
    public async Task ArchivedSessions_ForceDeleteRejectsRestoredBusyOrReplacedWorktreesBeforeRemovalAndCanRetry()
    {
        var (connection, runtime) = await StartWorktreeServerAsync();
        var workspace = runtime.Workspace;
        var root = workspace.Root;
        var id = runtime.Sessions.Create(workspace).Header.Id;
        var tree = await runtime.Worktrees.CreateAsync(root, id);
        var path = tree["path"]!.GetValue<string>();
        var key = tree["id"]!.GetValue<string>();
        var source = Path.Combine(tree["workspacePath"]!.GetValue<string>(), "source.txt");
        File.WriteAllText(source, "keep");
        Assert.Contains("已恢复", (string?)(await DeleteArchiveAsync(connection, id))["data"]);
        runtime.Sessions.UpdateMetadata(workspace, id, archived: true);
        using (await runtime.Worktrees.AcquireExecutionAsync(root, id, CancellationToken.None))
            Assert.Contains("使用中", (string?)(await DeleteArchiveAsync(connection, id, 2))["data"]);
        using (await runtime.Turns.AcquireAsync(runtime.Database.FilePath + "|" + SeekClawDatabase.ScopeKey(workspace) + "|" + id, CancellationToken.None))
            Assert.Contains("使用中", (string?)(await DeleteArchiveAsync(connection, id, 3))["data"]);
        tree["path"] = root;
        runtime.ExecutionRecords.Put("worktree", key, SeekClawDatabase.PathKey(root), tree);
        Assert.Contains("不匹配", (string?)(await DeleteArchiveAsync(connection, id, 4))["data"]);
        Assert.True(runtime.Sessions.GetHeader(workspace, id)!.Archived);
        Assert.Equal("keep", File.ReadAllText(source));
        Assert.Equal("original", File.ReadAllText(Path.Combine(root, "source.txt")));

        tree["path"] = path;
        runtime.ExecutionRecords.Put("worktree", key, SeekClawDatabase.PathKey(root), tree);
        await WorktreeManager.GitAsync(root, ["worktree", "remove", "--force", "--", path], CancellationToken.None);
        Assert.Equal(id, (string?)(await DeleteArchiveAsync(connection, id, 5))["data"]);
        Assert.Empty(runtime.Worktrees.List());
        Assert.Null(runtime.Sessions.GetHeader(workspace, id));
    }
}
