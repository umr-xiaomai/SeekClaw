using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Events;

namespace SeekClaw.Runtime.Daemon;

public sealed partial class DaemonServer
{
    private readonly record struct TurnKey(string Scope, string SessionId, string ClientTurnId);
    private readonly ConcurrentDictionary<TurnKey, TrackedTurn> _trackedTurns = new();

    // Persist only the receipt. Live output stays bounded in memory and is replaced
    // by the canonical session history when the turn finishes.
    private sealed class TrackedTurn(TurnKey key, ActiveTurn turn, bool background)
    {
        private const int PreviewLimit = 32 * 1024;
        private readonly Lock _gate = new();
        private readonly StringBuilder _text = new();
        private readonly Dictionary<string, string> _tools = new(StringComparer.Ordinal);
        private long _revision;
        private string? _phase;
        private int _step;
        private string _status = "running";
        public TurnKey Key { get; } = key;
        public ActiveTurn Turn { get; } = turn;
        public bool Background { get; } = background;
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Observe(RuntimeEvent evt)
        {
            lock (_gate)
            {
                switch (evt)
                {
                    case AssistantTextDeltaEvent delta:
                        _text.Append(delta.Delta.AsSpan(Math.Max(0, delta.Delta.Length - PreviewLimit)));
                        if (_text.Length > PreviewLimit) _text.Remove(0, _text.Length - PreviewLimit);
                        break;
                    case AssistantStreamResetEvent reset:
                        _text.Length = Math.Max(0, _text.Length - reset.TextLength);
                        break;
                    case ModelInvocationStartedEvent model:
                        if (model.Step != _step) _text.Clear();
                        _step = model.Step;
                        break;
                    case WorkflowEvent workflow:
                        _phase = workflow.Label;
                        break;
                    case ToolCallStartedEvent tool when _tools.Count < 64:
                        _tools[tool.CallId] = tool.ToolName;
                        break;
                    case ToolCallCompletedEvent tool:
                        _tools.Remove(tool.CallId);
                        break;
                    default:
                        return;
                }
                _revision++;
            }
        }

        public bool Finish(string status)
        {
            lock (_gate)
            {
                if (_status != "running") return false;
                _status = status;
                return true;
            }
        }

        public JsonObject Snapshot(long? knownRevision)
        {
            lock (_gate)
            {
                var result = new JsonObject { ["status"] = _status, ["revision"] = _revision, ["background"] = Background };
                if (_status != "running") result["inputStored"] = Turn.Session.PendingTurnReceipt is null;
                if (_status != "running" || knownRevision == _revision) return result;
                result["text"] = _text.ToString();
                result["phase"] = _phase;
                result["step"] = _step;
                result["tools"] = new JsonArray(_tools.Select(tool => (JsonNode)new JsonObject
                {
                    ["callId"] = tool.Key, ["name"] = tool.Value,
                }).ToArray());
                return result;
            }
        }
    }

    private static string ReadClientTurnId(JsonObject parameters)
    {
        var raw = TryGetString(parameters, "clientTurnId");
        if (!Guid.TryParseExact(raw, "D", out var id) || id == Guid.Empty)
            throw new DaemonRequestException("A valid clientTurnId is required.");
        return id.ToString("D");
    }

    private TurnKey ResolveTurnKey(JsonObject parameters)
    {
        var sessionId = TryGetString(parameters, "sessionId");
        if (string.IsNullOrWhiteSpace(sessionId)) throw new DaemonRequestException("A sessionId is required.");
        return new(SeekClawDatabase.ScopeKey(ResolveWorkspace(parameters)), sessionId, ReadClientTurnId(parameters));
    }

    private static SqliteCommand ReceiptCommand(SqliteConnection connection, TurnKey key, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$scope", key.Scope);
        command.Parameters.AddWithValue("$session", key.SessionId);
        command.Parameters.AddWithValue("$turn", key.ClientTurnId);
        return command;
    }

    private void TrackTurn(ActiveTurn turn, string clientTurnId, bool background)
    {
        var key = new TurnKey(turn.Session.Scope, turn.Session.Header.Id, clientTurnId);
        var tracked = new TrackedTurn(key, turn, background);
        if (!_trackedTurns.TryAdd(key, tracked)) throw new DaemonRequestException("This turn is already running.");
        try
        {
            using var connection = _runtime.Database.OpenConnection();
            using var command = ReceiptCommand(connection, key, """
                INSERT INTO turn_receipts (scope, session_id, client_turn_id, status)
                VALUES ($scope, $session, $turn, 'running')
                ON CONFLICT DO NOTHING
                """);
            if (command.ExecuteNonQuery() != 1)
                throw new DaemonRequestException("This turn was already accepted. Check agent.turnStatus.");
            turn.Tracking = tracked;
            turn.Session.PendingTurnReceipt = key.ClientTurnId;
        }
        catch
        {
            _trackedTurns.TryRemove(key, out _);
            tracked.Stopped.TrySetResult();
            throw;
        }
    }

    private void FinishTrackedTurn(TrackedTurn tracked, string status)
    {
        if (!tracked.Finish(status)) return;
        try
        {
            using var connection = _runtime.Database.OpenConnection();
            using var command = ReceiptCommand(connection, tracked.Key, """
                UPDATE turn_receipts SET status = $status
                WHERE scope = $scope AND session_id = $session AND client_turn_id = $turn
                """);
            command.Parameters.AddWithValue("$status", status);
            command.ExecuteNonQuery();
        }
        catch (SqliteException ex)
        {
            Console.Error.WriteLine($"Could not finish turn receipt: {ex.SqliteErrorCode}.");
        }
    }

    private string TurnStatus(JsonObject parameters)
    {
        var key = ResolveTurnKey(parameters);
        if (_trackedTurns.TryGetValue(key, out var tracked))
            return tracked.Snapshot(parameters["revision"]?.GetValue<long>()).ToJsonString();
        using var connection = _runtime.Database.OpenConnection();
        using var command = ReceiptCommand(connection, key, """
            SELECT status, input_stored FROM turn_receipts
            WHERE scope = $scope AND session_id = $session AND client_turn_id = $turn
            """);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return new JsonObject { ["status"] = "unknown" }.ToJsonString();
        var status = reader.GetString(0);
        // A persisted running receipt without a live owner survived a daemon restart.
        if (status == "running" && _trackedTurns.TryGetValue(key, out tracked))
            return tracked.Snapshot(null).ToJsonString();
        return new JsonObject
        {
            ["status"] = status == "running" ? "interrupted" : status,
            ["inputStored"] = reader.GetBoolean(1),
        }.ToJsonString();
    }

    private async Task StopTrackedTurnsAsync()
    {
        var turns = _trackedTurns.Values.ToArray();
        foreach (var tracked in turns) tracked.Turn.TryCancel();
        await Task.WhenAll(turns.Select(tracked => tracked.Stopped.Task)).ConfigureAwait(false);
    }
}
