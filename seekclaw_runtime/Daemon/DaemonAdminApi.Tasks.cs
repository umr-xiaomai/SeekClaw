using System.Text.Json.Nodes;
using SeekClaw.Runtime.Mcp;

namespace SeekClaw.Runtime.Daemon;

internal sealed partial class DaemonAdminApi
{
    public async Task<string> MoveSessionAsync(JsonObject parameters, CancellationToken ct)
    {
        var id = RequiredString(parameters, "id");
        var projectId = OptionalString(parameters, "targetProjectId");
        var global = parameters["targetGlobal"]?.GetValue<bool>() == true;
        if (global == (projectId is not null) ||
            (parameters["global"]?.GetValue<bool>() == true) == (OptionalString(parameters, "workspace") is not null))
            throw new DaemonRequestException("请指定原工作区和目标工作区。");
        if (runtime.Sessions is not Sessions.SessionStore store)
            throw new DaemonRequestException("当前运行时不支持移动会话。");
        var source = SessionWorkspace(parameters, allowMissingDirectory: true);
        var target = global ? globalWorkspace : ResolveSessionWorkspacePath(
            runtime.Projects.Get(projectId!)?.Path ?? throw new DaemonRequestException("目标项目已被移除。"), false);
        if (Data.SeekClawDatabase.ScopeKey(source) == Data.SeekClawDatabase.ScopeKey(target))
            throw new DaemonRequestException("两个项目指向同一工作区。");

        var leases = new Stack<IDisposable>();
        try
        {
            leases.Push(await AcquireTaskChangeAsync(source, id, ct).ConfigureAwait(false));
            var group = store.MoveGroup(source, id);
            foreach (var member in group)
            {
                if (member != id) leases.Push(await AcquireTaskChangeAsync(source, member, ct).ConfigureAwait(false));
                leases.Push(await AcquireTaskChangeAsync(target, member, ct).ConfigureAwait(false));
                if (runtime.Worktrees.Get(source.Root, member) is not null || runtime.Worktrees.Get(target.Root, member) is not null)
                    throw new DaemonRequestException("会话或子任务绑定了 Git 工作树，无法直接更换工作区。");
                if (runtime.SubAgentTasks.GetConcurrency(member) is { Starting: > 0 } or { Running: > 0 }
                    || HasActiveTaskProcesses(member))
                    throw new DaemonRequestException("请先停止该任务正在运行的命令和子代理。");
            }
            if (runtime.Schedules.List().Any(task => task.SessionId is { } linked && group.Contains(linked)))
                throw new DaemonRequestException("请先解除定时任务对该会话的绑定。");
            ct.ThrowIfCancellationRequested();
            store.Move(source, target, id, group);
            return id;
        }
        catch (InvalidOperationException ex) { throw new DaemonRequestException(ex.Message); }
        finally
        {
            while (leases.TryPop(out var lease)) lease.Dispose();
        }
    }

    public async Task<string> ManageWorktreeAsync(string action, JsonObject parameters, CancellationToken ct)
    {
        var workspace = SessionWorkspace(parameters);
        if (action == "list") return new JsonArray(runtime.Worktrees.List(workspace.Root).Select(x => (JsonNode)x).ToArray()).ToJsonString();
        var id = RequiredString(parameters, "sessionId");
        using var lease = action == "create" ? await AcquireTaskChangeAsync(workspace, id, ct).ConfigureAwait(false) : null;
        if (runtime.Sessions.Load(workspace, id) is null
            && (action == "create" || runtime.Worktrees.Get(workspace.Root, id) is null))
            throw new DaemonRequestException("Conversation or managed worktree not found.");
        if (workspace.IsGlobal) throw new DaemonRequestException("A project is required for a Git worktree.");
        if (action == "archive" && runtime.Commands.List(id).OfType<JsonObject>().Any(x => x["status"]?.GetValue<string>() == "running"))
            throw new DaemonRequestException("Stop this conversation's active command sessions before archiving its worktree.");
        var result = action switch
        {
            "create" => await runtime.Worktrees.CreateAsync(workspace.Root, id, OptionalString(parameters, "baseRef") ?? "HEAD", ct).ConfigureAwait(false),
            "archive" => await runtime.Worktrees.ArchiveAsync(workspace.Root, id, ct).ConfigureAwait(false),
            "restore" => await runtime.Worktrees.RestoreAsync(workspace.Root, id, ct).ConfigureAwait(false),
            _ => throw new DaemonRequestException("Unknown worktree operation."),
        };
        return result.ToJsonString();
    }

    public async Task<string> ManageCommandAsync(string action, JsonObject parameters, CancellationToken ct)
    {
        var workspace = SessionWorkspace(parameters);
        var owner = RequiredString(parameters, "sessionId");
        if (runtime.Sessions.Load(workspace, owner) is null) throw new DaemonRequestException("Conversation not found.");
        if (action == "list") return runtime.Commands.List(owner).ToJsonString();
        var id = RequiredString(parameters, "commandId");
        var result = action switch
        {
            "read" => await runtime.Commands.ReadAsync(owner, id, parameters["cursor"]?.GetValue<long>(), parameters["waitMs"]?.GetValue<int>() ?? 0, ct).ConfigureAwait(false),
            "write" => await runtime.Commands.WriteAsync(owner, id, OptionalString(parameters, "text") ?? "", parameters["closeInput"]?.GetValue<bool>() ?? false, ct).ConfigureAwait(false),
            "terminate" or "close" => await runtime.Commands.StopAsync(owner, id, action == "close", ct).ConfigureAwait(false),
            _ => throw new DaemonRequestException("Unknown command session operation."),
        };
        return result.ToJsonString();
    }

    public async Task<string> ManageSubAgentAsync(string action, JsonObject parameters, CancellationToken ct)
    {
        var parent = RequiredString(parameters, "sessionId");
        if (runtime.Sessions.Load(SessionWorkspace(parameters), parent) is null) throw new DaemonRequestException("Conversation not found.");
        if (action == "list") return runtime.SubAgentTasks.List(parent).ToJsonString();
        var id = RequiredString(parameters, "taskId");
        return (action switch
        {
            "status" => runtime.SubAgentTasks.Get(parent, id),
            "wait" => await runtime.SubAgentTasks.WaitAsync(parent, id, parameters["waitMs"]?.GetValue<int>() ?? 1000, ct).ConfigureAwait(false),
            "cancel" => await runtime.SubAgentTasks.CancelAsync(parent, id, ct).ConfigureAwait(false),
            _ => throw new DaemonRequestException("Unknown sub-agent operation."),
        }).ToJsonString();
    }

    public async Task<string> ManageMcpAuthenticationAsync(string action, JsonObject parameters, CancellationToken ct)
    {
        if (action == "status") return runtime.McpAuth.LoginStatus(RequiredString(parameters, "state")).ToJsonString();
        var name = RequiredString(parameters, "name");
        var servers = runtime.Mcp.LoadServerConfigs(runtime.Workspace);
        if (!servers.TryGetValue(name, out var server) || server.Transport == "stdio") throw new DaemonRequestException("Remote MCP server not found.");
        if (action == "login") return (await runtime.McpAuth.BeginLoopbackAsync(name, server, ct).ConfigureAwait(false)).ToJsonString();
        if (action != "logout") throw new DaemonRequestException("Unknown MCP authentication operation.");
        await runtime.McpAuth.LogoutAsync(name, server, ct).ConfigureAwait(false);
        await runtime.Mcp.PrepareAsync(runtime.Workspace, ct).ConfigureAwait(false);
        runtime.TaskServices.McpConnections.NotifyStatusChanged();
        return "ok";
    }
}
