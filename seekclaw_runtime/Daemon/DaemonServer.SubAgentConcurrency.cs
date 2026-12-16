using System.Text.Json.Nodes;
using SeekClaw.Runtime.SubAgents;

namespace SeekClaw.Runtime.Daemon;

public sealed partial class DaemonServer
{
    private Task BroadcastSubAgentConcurrencyAsync(SubAgentConcurrencyChangedEvent change, CancellationToken ct) =>
        BroadcastAsync(0, "subagent.concurrency.changed", "", ct, sessionId: change.ParentSessionId);

    internal Task<string> RunSubAgentConcurrencyAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        using var lease = BackendGate.EnterNative(ct);
        var id = TryGetString(parameters, "id");
        if (string.IsNullOrWhiteSpace(id)) throw new DaemonRequestException("params.id is required.");
        var header = _runtime.Sessions.GetHeader(ResolveWorkspace(parameters), id);
        if (header is null || header.ParentSessionId is not null)
            throw new DaemonRequestException("Parent conversation not found.");

        var tasks = _runtime.SubAgentTasks;
        SubAgentConcurrencySnapshot snapshot;
        if (method == "subagent.concurrency.set")
        {
            if (header.Archived) throw new DaemonRequestException("Restore the conversation before changing sub-agent concurrency.");
            if (!parameters.ContainsKey("limit")) throw new DaemonRequestException("params.limit is required.");
            int? limit = null;
            if (parameters["limit"] is { } node)
            {
                if (node is not JsonValue value || !value.TryGetValue<int>(out var count)
                    || count is < 1 or > SubAgentTaskManager.MaxConcurrentRunsPerParent)
                    throw new DaemonRequestException($"params.limit must be null or an integer from 1 to {SubAgentTaskManager.MaxConcurrentRunsPerParent}.");
                limit = count;
            }
            ct.ThrowIfCancellationRequested();
            snapshot = tasks.SetConcurrency(header.Id, limit);
        }
        else snapshot = tasks.GetConcurrency(header.Id);

        return Task.FromResult(new JsonObject
        {
            ["sessionLimit"] = snapshot.SessionLimit,
            ["defaultLimit"] = SubAgentTaskManager.DefaultConcurrentRunsPerParent,
            ["maxLimit"] = SubAgentTaskManager.MaxConcurrentRunsPerParent,
            ["normalLimit"] = snapshot.Limit,
            ["ultraLimit"] = snapshot.Limit,
            ["running"] = snapshot.Running,
            ["starting"] = snapshot.Starting,
            ["waiting"] = snapshot.Waiting,
            ["turnStarted"] = snapshot.TurnStarted,
            ["turnStartLimit"] = SubAgentTurnBudget.MaxStarts(snapshot.Limit),
        }.ToJsonString());
    }
}
