using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Events;

namespace SeekClaw.Runtime.Daemon;

public sealed partial class DaemonServer
{
    private const int FinishedTurnRetention = 1024;
    private readonly record struct TurnKey(string Scope, string SessionId, string ClientTurnId);
    private readonly ConcurrentDictionary<TurnKey, TrackedTurn> _trackedTurns = new();
    private readonly ConcurrentDictionary<Guid, TrackedTurn> _liveTrackedTurns = new();
    private readonly Lock _trackedTurnGate = new();
    private readonly Dictionary<Guid, FinishedTrackedTurn> _finishedTrackedTurns = new();
    private readonly Queue<Guid> _finishedTrackedOrder = new();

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
        public Guid ExecutionId => Turn.Identity.ExecutionId;
        public string ExecutionIdText => Turn.Identity.ExecutionIdText;
        public bool IsActive => Turn.Identity.IsActive;
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Observe(RuntimeEvent evt)
        {
            lock (_gate)
            {
                if (_status != "running") return;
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

        public bool TryBeginFinalizing(string status)
        {
            lock (_gate)
            {
                if (_status != "running") return false;
                if (!Turn.Identity.TryBeginFinalizing()) return false;
                _status = status;
                return true;
            }
        }

        public FinishedTrackedTurn CaptureFinished()
        {
            lock (_gate)
            {
                return new FinishedTrackedTurn(
                    Key, ExecutionId, _status, _revision, Background, Turn.Session.PendingTurnReceipt is null);
            }
        }

        public JsonObject Snapshot(long? knownRevision)
        {
            lock (_gate)
            {
                var result = new JsonObject
                {
                    ["status"] = _status,
                    ["revision"] = _revision,
                    ["background"] = Background,
                    ["executionId"] = ExecutionIdText,
                };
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

    private sealed record FinishedTrackedTurn(
        TurnKey Key, Guid ExecutionId, string Status, long Revision, bool Background, bool InputStored)
    {
        public JsonObject ToJson() => new()
        {
            ["status"] = Status,
            ["revision"] = Revision,
            ["background"] = Background,
            ["executionId"] = ExecutionId.ToString("D"),
            ["inputStored"] = InputStored,
        };
    }

    private static bool TryRemoveOwned<TKey, TValue>(
        ConcurrentDictionary<TKey, TValue> items, TKey key, TValue expected)
        where TKey : notnull =>
        ((ICollection<KeyValuePair<TKey, TValue>>)items).Remove(new(key, expected));

    private static string ReadClientTurnId(JsonObject parameters)
    {
        var raw = TryGetString(parameters, "clientTurnId");
        if (!Guid.TryParseExact(raw, "D", out var id) || id == Guid.Empty)
            throw new DaemonRequestException("A valid clientTurnId is required.");
        return id.ToString("D");
    }

    private static Guid? ReadExecutionId(JsonObject parameters)
    {
        if (!parameters.ContainsKey("executionId")) return null;
        var raw = TryGetString(parameters, "executionId");
        if (!Guid.TryParseExact(raw, "D", out var id) || id == Guid.Empty)
            throw new DaemonRequestException("A valid executionId is required.");
        return id;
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
        lock (_trackedTurnGate)
        {
            TrackedTurn? previous = null;
            if (_trackedTurns.TryGetValue(key, out var existing))
            {
                if (existing.IsActive) throw new DaemonRequestException("This turn is already running.");
                previous = existing;
            }
            if (!turn.Identity.TryBind(clientTurnId))
                throw new DaemonRequestException("This turn could not bind its clientTurnId.");
            _trackedTurns[key] = tracked;
            try
            {
                using var connection = _runtime.Database.OpenConnection();
                using var command = ReceiptCommand(connection, key, """
                    INSERT INTO turn_receipts (scope, session_id, client_turn_id, status, input_stored)
                    VALUES ($scope, $session, $turn, 'running', 0)
                    ON CONFLICT(scope, session_id, client_turn_id) DO UPDATE SET
                        status = 'running',
                        input_stored = 0
                    """);
                command.ExecuteNonQuery();
                _liveTrackedTurns[tracked.ExecutionId] = tracked;
                turn.Tracking = tracked;
                turn.Session.PendingTurnReceipt = key.ClientTurnId;
            }
            catch
            {
                if (previous is not null) _trackedTurns[key] = previous;
                else _trackedTurns.TryRemove(key, out _);
                tracked.Stopped.TrySetResult();
                throw;
            }
        }
    }

    private bool FinishTrackedTurn(TrackedTurn tracked, string status)
    {
        lock (_trackedTurnGate)
        {
            if (!_trackedTurns.TryGetValue(tracked.Key, out var current) || !ReferenceEquals(current, tracked))
                return false;
            if (!tracked.TryBeginFinalizing(status)) return false;
            RememberFinishedTurnLocked(tracked.CaptureFinished());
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
            return true;
        }
    }

    private void ReleaseTrackedTurn(TrackedTurn tracked)
    {
        lock (_trackedTurnGate)
        {
            if (_trackedTurns.TryGetValue(tracked.Key, out var current) && ReferenceEquals(current, tracked))
                _trackedTurns.TryRemove(tracked.Key, out _);
            _liveTrackedTurns.TryRemove(tracked.ExecutionId, out _);
            tracked.Turn.Identity.TryComplete();
        }
        tracked.Stopped.TrySetResult();
    }

    private void RememberFinishedTurnLocked(FinishedTrackedTurn finished)
    {
        if (_finishedTrackedTurns.ContainsKey(finished.ExecutionId)) return;
        _finishedTrackedTurns[finished.ExecutionId] = finished;
        _finishedTrackedOrder.Enqueue(finished.ExecutionId);
        while (_finishedTrackedTurns.Count > FinishedTurnRetention
               && _finishedTrackedOrder.TryDequeue(out var expired))
        {
            _finishedTrackedTurns.Remove(expired);
        }
    }

    private TrackedTurn? FindLiveTrackedTurn(TurnKey key, Guid executionId) =>
        _liveTrackedTurns.TryGetValue(executionId, out var tracked) && tracked.Key == key ? tracked : null;

    private FinishedTrackedTurn? FindFinishedTrackedTurn(TurnKey key, Guid executionId)
    {
        lock (_trackedTurnGate)
        {
            return _finishedTrackedTurns.TryGetValue(executionId, out var finished) && finished.Key == key
                ? finished
                : null;
        }
    }

    private string TurnStatus(JsonObject parameters)
    {
        var key = ResolveTurnKey(parameters);
        var executionId = ReadExecutionId(parameters);
        if (executionId is { } requestedExecution)
        {
            if (FindLiveTrackedTurn(key, requestedExecution) is { } live)
                return live.Snapshot(parameters["revision"]?.GetValue<long>()).ToJsonString();
            if (FindFinishedTrackedTurn(key, requestedExecution) is { } finished)
                return finished.ToJson().ToJsonString();
            return new JsonObject { ["status"] = "unknown" }.ToJsonString();
        }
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
        var turns = _liveTrackedTurns.Values.ToArray();
        foreach (var tracked in turns) tracked.Turn.TryCancel();
        await Task.WhenAll(turns.Select(tracked => tracked.Stopped.Task)).ConfigureAwait(false);
    }
}
