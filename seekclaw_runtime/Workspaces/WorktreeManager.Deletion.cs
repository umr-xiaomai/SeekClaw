using System.Text.Json.Nodes;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Tools;

namespace SeekClaw.Runtime.Workspaces;

public sealed partial class WorktreeManager
{
    private sealed record Removal(string Id, string Repository, string Path, bool Registered, string? Snapshot);

    internal async Task DeleteForSessionAsync(string source, string taskId, IReadOnlySet<string> children,
        Action<IReadOnlyList<string>> deleteSession, CancellationToken ct)
    {
        var leases = new List<IDisposable>();
        var removals = new List<Removal>();
        try
        {
            await LockAsync(Key(source, taskId)).ConfigureAwait(false);
            var parent = Get(source, taskId);
            var parentRemoval = parent is null ? null :
                await PrepareRemovalAsync(source, taskId, parent, null, ct).ConfigureAwait(false);
            if (children.Count > 0)
            {
                // Isolated children can be created before or after the parent switches to its own checkout.
                await AddChildrenAsync(source, null).ConfigureAwait(false);
                if (parentRemoval is not null)
                {
                    var relative = Path.GetRelativePath(parentRemoval.Repository, source);
                    var executionRoot = WorkspacePathGuard.Resolve(parentRemoval.Path, relative);
                    await AddChildrenAsync(executionRoot, parentRemoval).ConfigureAwait(false);
                }
            }
            if (parentRemoval is not null) removals.Add(parentRemoval);

            // Validate the entire family before mutating Git. Keep the leases through the SQLite commit.
            foreach (var removal in removals)
            {
                if (removal.Registered)
                    await GitAsync(removal.Repository, ["worktree", "remove", "--force", "--force", "--", removal.Path], ct)
                        .ConfigureAwait(false);
                if (removal.Snapshot is not null)
                    await GitAsync(removal.Repository, ["update-ref", "--no-deref", "-d",
                        "refs/seekclaw/worktrees/" + removal.Id, removal.Snapshot], ct).ConfigureAwait(false);
            }
            deleteSession(removals.Select(r => r.Id).ToArray());
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }

        async Task LockAsync(string id) =>
            leases.Add(await _operations.TryAcquireAsync(id, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("工作树正在使用中，请稍后重试。"));

        async Task AddChildrenAsync(string root, Removal? owner)
        {
            foreach (var candidate in List(root))
            {
                if (candidate["taskId"]?.GetValue<string>() is not { } childId || !children.Contains(childId)) continue;
                await LockAsync(Key(root, childId)).ConfigureAwait(false);
                if (Get(root, childId) is { } child)
                    removals.Add(await PrepareRemovalAsync(root, childId, child, owner, ct).ConfigureAwait(false));
            }
        }
    }

    private async Task<Removal> PrepareRemovalAsync(string source, string taskId, JsonObject record, Removal? parent,
        CancellationToken ct)
    {
        var id = Key(source, taskId);
        var path = Path.Combine(_root, id);
        if (record["id"]?.GetValue<string>() != id || record["taskId"]?.GetValue<string>() != taskId
            || record["source"]?.GetValue<string>() is not { } storedSource || !SamePath(storedSource, source)
            || record["path"]?.GetValue<string>() is not { } storedPath || !SamePath(storedPath, path)
            || record["repository"]?.GetValue<string>() is not { } repository || !IsWithin(repository, source)
            || IsWithin(path, source) || parent is not null && !SamePath(parent.Path, repository))
            throw new InvalidOperationException("工作树记录与任务不匹配，已停止删除。");
        ValidatePath(path);
        if (InUse(path, taskId))
            throw new InvalidOperationException("请先停止工作树中正在运行的命令和子代理。");

        // Child records may point at a parent checkout that has already been archived.
        repository = parent?.Repository ?? repository;
        var exists = Directory.Exists(path);
        if (File.Exists(path) || exists && (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)
            || !File.Exists(Path.Combine(path, ".git"))))
            throw new InvalidOperationException("工作树目录已被替换，已停止删除。");
        if (exists) await ValidateRegistrationAsync(path, repository, ct).ConfigureAwait(false);

        // A previous attempt may already have removed the checkout or its snapshot.
        var listing = await GitAsync(repository, ["worktree", "list", "--porcelain", "-z"], ct).ConfigureAwait(false);
        var registered = listing.Split('\0').Any(field => field.StartsWith("worktree ", StringComparison.Ordinal)
            && SamePath(field["worktree ".Length..], path));
        if (exists && !registered)
            throw new InvalidOperationException("Git 未登记该工作树，已停止删除。");

        var reference = "refs/seekclaw/worktrees/" + id;
        var snapshot = record["snapshotCommit"]?.GetValue<string>();
        if (snapshot is not null || record["snapshotRef"] is not null)
        {
            if (record["snapshotRef"]?.GetValue<string>() != reference || snapshot is null)
                throw new InvalidOperationException("工作树快照与任务不匹配，已停止删除。");
            var actual = (await GitAsync(repository, ["for-each-ref", "--format=%(objectname)", reference], ct)
                .ConfigureAwait(false)).Trim();
            if (actual.Length == 0) snapshot = null;
            else if (actual != snapshot) throw new InvalidOperationException("工作树快照已更改，已停止删除。");
        }
        return new Removal(id, repository, path, registered, snapshot);
    }

    private static bool SamePath(string left, string right) =>
        SeekClawDatabase.PathKey(left) == SeekClawDatabase.PathKey(right);
}
