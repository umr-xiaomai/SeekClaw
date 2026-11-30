#if SEEKCLAW_NATIVE_ONLY
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Tests;

public sealed partial class DaemonServerTests
{
    [Fact]
    public async Task NativeOnlyBuild_UsesNativeChatWithPersistedAcpSettings()
    {
        const string savedSettings = """{"enabled":true,"executablePath":"unused-test-agy"}""";
        var settingsPath = Path.Combine(_tempDir, "execution-backend.json");
        await File.WriteAllTextAsync(settingsPath, savedSettings);

        const string reply = "Native provider response";
        var providers = new StubTitleProviders(new LlmCompletion { Text = reply });
        providers.ReleaseTitle.TrySetResult();
        providers.ReleaseTurn.TrySetResult();
        var connection = await StartServerAsync(null, providers: providers);
        var runtime = _runtime!;
        Assert.False(ExecutionBackendGate.AcpAvailable);
        Assert.Equal(new ExecutionBackendStatus(new(), false), runtime.BackendGate.ReadStatus());
        using var lease = await runtime.BackendGate.EnterNativeAsync();
        Assert.Equal(ExecutionBackend.Native, lease.Backend);
        await Assert.ThrowsAsync<ExecutionBackendUnavailableException>(() => runtime.BackendGate.EnterAcpAsync());
        await Assert.ThrowsAsync<ExecutionBackendUnavailableException>(() => runtime.BackendGate.UpdateAsync(new ExecutionBackendSettings(true)));
        Assert.DoesNotContain(typeof(ExecutionBackendGate).Assembly.GetTypes(),
            type => type.Namespace?.StartsWith("SeekClaw.Runtime.Acp", StringComparison.Ordinal) == true);

        foreach (var method in new[] { "acp.status", "acp.update", "acp.options", "acp.quota" })
        {
            await connection.SendAsync(1, method, new() { ["enabled"] = true });
            var unavailable = await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 1);
            Assert.Equal("error", unavailable["event"]!.GetValue<string>());
            Assert.Equal($"Unknown method: {method}", unavailable["data"]!.GetValue<string>());
        }

        var session = runtime.Sessions.Create(runtime.Workspace);
        const string prompt = "Run a native turn";
        await connection.SendAsync(2, "chat", new JsonObject
        {
            ["sessionId"] = session.Header.Id,
            ["message"] = prompt,
            ["clientSurface"] = "desktop",
            ["expectedBackend"] = "native"
        });
        var terminal = await connection.ReadUntilAsync(item => item["id"]?.GetValue<long>() == 2
            && item["event"]?.GetValue<string>() is "done" or "error");
        Assert.Equal("done", terminal["event"]!.GetValue<string>());
        Assert.Equal(reply, terminal["data"]!.GetValue<string>());
        Assert.Equal(prompt, Assert.Single((await providers.TurnRequest.Task).Messages).Text);
        var saved = runtime.Sessions.Load(runtime.Workspace, session.Header.Id)!;
        Assert.Equal(new[] { prompt, reply }, saved.Messages.Select(message => message.Text));
        Assert.Equal(savedSettings, await File.ReadAllTextAsync(settingsPath));
    }
}
#endif
