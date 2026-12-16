using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Runtime.Daemon;

public sealed partial class DaemonServer
{
    private async Task HandleTrackedSteerAsync(JsonObject parameters, long id, ConnectionContext context)
    {
        try
        {
            var key = ResolveTurnKey(parameters);
            if (!Guid.TryParseExact(TryGetString(parameters, "steerId"), "D", out var steerId) || steerId == Guid.Empty)
                throw new DaemonRequestException("A valid steerId is required.");

            ChatMessage? guidance = null;
            if (parameters["statusOnly"]?.GetValue<bool>() != true)
            {
                var text = TryGetString(parameters, "message") ?? TryGetString(parameters, "prompt") ?? "";
                var images = ParseImages(parameters["images"]);
                if (string.IsNullOrWhiteSpace(text) && images.Count == 0)
                    throw new DaemonRequestException("params.message or params.images is required");
                guidance = ChatMessage.User(text, images);
            }

            var status = ResolveSteerReceipt(key, steerId.ToString("D"), guidance, context.ConnectionCt);
            await WriteAsync(context.Writer, id, "result", status, context.ConnectionCt, key.SessionId).ConfigureAwait(false);
        }
        catch (DaemonRequestException ex)
        {
            await WriteAsync(context.Writer, id, "error", ex.Message, context.ConnectionCt).ConfigureAwait(false);
        }
    }

    private string ResolveSteerReceipt(TurnKey key, string steerId, ChatMessage? guidance, CancellationToken ct)
    {
        using var connection = _runtime.Database.OpenConnection();
        // An immediate transaction serializes admission and confirmation, including on
        // separate connections. A negative confirmation fences out a late submission.
        using var transaction = connection.BeginTransaction(deferred: false);
        using var lookup = ReceiptCommand(connection, key, """
            SELECT steer.accepted
            FROM sessions AS session
            LEFT JOIN steer_receipts AS steer
                ON steer.scope = session.scope AND steer.session_id = session.id
                AND steer.client_turn_id = $turn AND steer.steer_id = $steer
            WHERE session.scope = $scope AND session.id = $session
            """);
        lookup.Transaction = transaction;
        lookup.Parameters.AddWithValue("$steer", steerId);
        var receipt = lookup.ExecuteScalar();
        if (receipt is null) return "unknown";
        if (receipt is long accepted) return accepted == 1 ? "accepted" : "notAccepted";

        using var insert = ReceiptCommand(connection, key, """
            INSERT INTO steer_receipts (scope, session_id, client_turn_id, steer_id, accepted)
            VALUES ($scope, $session, $turn, $steer, $accepted)
            """);
        insert.Transaction = transaction;
        insert.Parameters.AddWithValue("$steer", steerId);
        void Record(bool acceptance)
        {
            ct.ThrowIfCancellationRequested();
            insert.Parameters.AddWithValue("$accepted", acceptance ? 1 : 0);
            insert.ExecuteNonQuery();
            transaction.Commit();
        }

        if (guidance is not null && _trackedTurns.GetValueOrDefault(key)?.Turn is { Backend: ExecutionBackend.Native } target
            && target.Tracking?.Key == key && !target.Cancellation.IsCancellationRequested
            && target.Steering.Enqueue(guidance, () => Record(true)) == AgentSteeringEnqueueResult.Accepted)
            return "accepted";

        Record(false);
        return "notAccepted";
    }
}
