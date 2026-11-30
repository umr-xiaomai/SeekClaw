using System.Text.Json.Nodes;
using SeekClaw.Runtime.Acp;
using SeekClaw.Runtime.Acp.Antigravity;

namespace SeekClaw.Runtime.Daemon;

public sealed partial class DaemonServer
{
    private readonly AntigravityQuotaService _antigravityQuota = new();
    internal Func<string, string, Task<AcpQuotaSnapshot>>? AcpQuotaOverride { get; set; }

    partial void ResolveAcpRoute(string method, JsonObject request, ref Func<CancellationToken, Task<string>>? handler)
    {
        if (method == "acp.quota") handler = ct => ReadAcpQuotaAsync(Params(request), ct);
    }

    private async Task<string> ReadAcpQuotaAsync(JsonObject parameters, CancellationToken ct)
    {
        if (TryGetString(parameters, "clientSurface") != "desktop")
            throw new DaemonRequestException("Antigravity quota is only available in the local Desktop app.");

        using var waiter = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var token = waiter.Token;
        const string notSelected = "Antigravity ACP is disabled or switching.";
        try
        {
            token.ThrowIfCancellationRequested();
            var status = BackendGate.ReadStatus();
            if (!status.Settings.Enabled || status.IsSwitching) return AcpQuotaJson(new([], notSelected));

            var executable = ResolveAcpExecutable(status.Settings);
            // Quota is account-wide. Give /usage a dedicated directory independent of all projects and chats.
            var cwd = ResolveAcpDirectory(_globalWorkspace, "quota");
            AcpQuotaSnapshot snapshot;
            if (AcpQuotaOverride is { } read)
                snapshot = await read(executable, cwd).WaitAsync(token).ConfigureAwait(false);
            else
            {
                Directory.CreateDirectory(cwd);
                // A background probe may be shared and has its own deadline. Quota never leases the execution backend.
                snapshot = await _antigravityQuota.GetAsync(executable, cwd, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            return AcpQuotaJson(BackendGate.ReadStatus() == status ? snapshot : new([], notSelected));
        }
        catch (Exception ex) when (ex is DaemonRequestException or IOException or UnauthorizedAccessException)
        {
            return AcpQuotaJson(new([], "Antigravity quota is unavailable."));
        }
    }

    private static string AcpQuotaJson(AcpQuotaSnapshot snapshot)
    {
        var groups = new JsonArray();
        foreach (var group in snapshot.Groups)
        {
            var models = new JsonArray();
            foreach (var model in group.Models) models.Add((JsonNode?)model);
            var limits = new JsonArray();
            foreach (var limit in group.Limits)
            {
                var data = new JsonObject { ["kind"] = limit.Kind };
                if (limit.RemainingPercent is { } remaining) data["remainingPercent"] = remaining;
                if (limit.ResetsAt is { } resetsAt) data["resetsAt"] = resetsAt;
                if (limit.Disabled) data["disabled"] = true;
                limits.Add((JsonNode)data);
            }
            groups.Add((JsonNode)new JsonObject { ["label"] = group.Label, ["models"] = models, ["limits"] = limits });
        }
        var result = new JsonObject { ["groups"] = groups };
        if (snapshot.Detail is { } detail) result["detail"] = detail;
        return result.ToJsonString();
    }
}
