using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.Text.Json.Nodes;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Coordination;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.Scheduling;
using SeekClaw.Runtime.SubAgents;

namespace SeekClaw.Tests;

public sealed class ExecutionBackendGateTests : IDisposable
{
    private const string WorkerRoot = "SEEKCLAW_BACKEND_GATE_WORKER_ROOT";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "seekclaw-backend-gate", Guid.NewGuid().ToString("N"));
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task GateDefaultsToNativeAndSwapsOnlyAfterAllSharedLeasesExit()
    {
        var writer = new ExecutionBackendGate(_root);
        var observer = new ExecutionBackendGate(_root);
        Assert.Equal(new ExecutionBackendSettings(), writer.ReadSettings());
        await Assert.ThrowsAsync<ExecutionBackendUnavailableException>(() => observer.EnterAcpAsync());
        using var first = await writer.EnterNativeAsync();
        using var second = await observer.EnterSelectedAsync();
        Assert.Equal(ExecutionBackend.Native, second.Backend);

        using var deadline = new CancellationTokenSource(TestTimeout);
        var candidate = new ExecutionBackendSettings(true, "chosen-agy");
        var switching = writer.UpdateAsync(candidate, ct: deadline.Token);
        Assert.True(observer.ReadStatus().IsSwitching);
        Assert.False(observer.ReadSettings().Enabled);
        await Assert.ThrowsAsync<ExecutionBackendUnavailableException>(() => observer.EnterSelectedAsync());
        Assert.Throws<ExecutionBackendUnavailableException>(() => writer.EnterNative());
        first.Dispose();
        Assert.False(switching.IsCompleted);
        second.Dispose();
        await switching;

        using var acp = await observer.EnterSelectedAsync();
        using var otherAcp = await writer.EnterAcpAsync();
        Assert.Equal(ExecutionBackend.Acp, acp.Backend);
        Assert.Equal(candidate, acp.Settings);
        Assert.Equal(candidate, new ExecutionBackendGate(_root).ReadSettings());
        Assert.False(observer.ReadStatus().IsSwitching);
        await Assert.ThrowsAsync<ExecutionBackendUnavailableException>(() => observer.EnterNativeAsync());
    }

    [Fact]
    public async Task FailedValidationAndCancelledDrainPreserveTheCommittedMode()
    {
        var gate = new ExecutionBackendGate(_root);
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.UpdateAsync(new ExecutionBackendSettings(true),
            (_, _) => Task.FromException(new InvalidOperationException("invalid executable"))));
        Assert.False(gate.ReadStatus().IsSwitching);
        Assert.False(gate.ReadSettings().Enabled);

        using var busy = gate.EnterNative();
        using var cancel = new CancellationTokenSource(TestTimeout);
        var update = gate.UpdateAsync(new ExecutionBackendSettings(true), ct: cancel.Token);
        Assert.True(gate.ReadStatus().IsSwitching);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => update);
        Assert.False(gate.ReadStatus().IsSwitching);
        using var admitted = gate.EnterNative();
        Assert.False(admitted.Settings.Enabled);
    }

    [Fact]
    public async Task PartialUpdatesReadCommittedSettingsUnderTheWriterLock()
    {
        var gate = new ExecutionBackendGate(_root);
        var other = new ExecutionBackendGate(_root);
        var finishValidation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TestTimeout);
        var update = gate.UpdateAsync(s => s with { ExecutablePath = "chosen-agy" },
            (_, ct) => finishValidation.Task.WaitAsync(ct), deadline.Token);
        Assert.False(other.ReadStatus().IsSwitching);
        using (other.EnterNative())
            await Assert.ThrowsAsync<ExecutionBackendUnavailableException>(() => other.UpdateAsync(s => s with { Enabled = true }));
        finishValidation.SetResult();
        await update;
        await other.UpdateAsync(s => s with { Enabled = true });
        Assert.Equal(new ExecutionBackendSettings(true, "chosen-agy"), gate.ReadSettings());
    }

    [Fact]
    public async Task MalformedPersistedSettingsFailClosedAndCanBeExplicitlyRepaired()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "execution-backend.json"), "{\"enabled\":\"true\"}");
        var gate = new ExecutionBackendGate(_root);
        await Assert.ThrowsAsync<InvalidDataException>(() => gate.EnterSelectedAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => gate.EnterNativeAsync());
        await gate.UpdateAsync(new ExecutionBackendSettings());
        using var admitted = gate.EnterNative();
        Assert.Equal(ExecutionBackend.Native, admitted.Backend);
    }

    [Fact]
    public async Task ForcedProcessExitReleasesItsLeaseAndAllowsTheSwitch()
    {
        Directory.CreateDirectory(_root);
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var command = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        command.ArgumentList.Add("vstest");
        command.ArgumentList.Add(typeof(ExecutionBackendGateTests).Assembly.Location);
        command.ArgumentList.Add($"--TestCaseFilter:FullyQualifiedName={typeof(ExecutionBackendGateTests).FullName}.{nameof(HoldNativeLeaseWorker)}");
        command.Environment[WorkerRoot] = _root;
        using var process = Process.Start(command)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TestTimeout);
        try
        {
            while (!File.Exists(Path.Combine(_root, "worker-ready")))
            {
                if (process.HasExited)
                    throw new InvalidOperationException($"Lease worker ended before admission: {await output} {await error}");
                await Task.Delay(25, deadline.Token);
            }

            var gate = new ExecutionBackendGate(_root);
            var update = gate.UpdateAsync(new ExecutionBackendSettings(true), ct: deadline.Token);
            Assert.True(gate.ReadStatus().IsSwitching);
            Assert.False(update.IsCompleted);
            await Assert.ThrowsAsync<ExecutionBackendUnavailableException>(() => gate.EnterNativeAsync());
            process.Kill(entireProcessTree: true);
            await update;
            using var admitted = await gate.EnterAcpAsync();
            Assert.Equal(ExecutionBackend.Acp, admitted.Backend);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TestTimeout);
        }
    }

    [Fact]
    public async Task HoldNativeLeaseWorker()
    {
        if (Environment.GetEnvironmentVariable(WorkerRoot) is not { } root) return;
        using var lease = new ExecutionBackendGate(root).EnterNative();
        File.WriteAllText(Path.Combine(root, "worker-ready"), "ready");
        await Task.Delay(TestTimeout + TestTimeout);
    }

    [Fact]
    public async Task DetachedSubagentHoldsItsOwnLeaseAndRejectsASecondSpawnDuringDrain()
    {
        using var deadline = new CancellationTokenSource(TestTimeout);
        var gate = new ExecutionBackendGate(_root);
        var records = new ExecutionRecordStore(new SeekClawDatabase(Path.Combine(_root, "runtime.db")));
        await using var manager = new SubAgentTaskManager(records, backendGate: gate);
        var maintenance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = Guid.NewGuid().ToString("N");
        using (gate.EnterNative())
            await manager.StartAsync("parent", new JsonObject { ["id"] = id }, _ =>
            {
                workStarted.SetResult();
                return Task.FromResult(new AgentTurnResult("done", Cancelled: false, Error: null) { Maintenance = maintenance.Task.WaitAsync(deadline.Token) });
            }, deadline.Token);
        await workStarted.Task.WaitAsync(deadline.Token);

        var update = gate.UpdateAsync(new ExecutionBackendSettings(true), ct: deadline.Token);
        try
        {
            Assert.True(gate.ReadStatus().IsSwitching);
            var deniedId = Guid.NewGuid().ToString("N");
            await Assert.ThrowsAsync<ExecutionBackendUnavailableException>(() => manager.StartAsync("parent",
                new JsonObject { ["id"] = deniedId },
                _ => throw new InvalidOperationException("Denied work ran."), deadline.Token));
            Assert.Null(records.Get("subagent", deniedId));
            Assert.False(update.IsCompleted);
        }
        finally { maintenance.TrySetResult(); }
        await update;
        Assert.Equal("completed", manager.Get("parent", id)["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task SchedulerRejectsManualRunsAndLeavesPausedTicksUntouched()
    {
        Directory.CreateDirectory(_root);
        await using var runtime = SeekClawRuntime.Create(_root,
            new ConfigStore(Path.Combine(_root, "config.json"), Path.Combine(_root, "state.json")),
            Path.Combine(_root, "runtime.db"));
        var dueAt = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var task = new ScheduledTask { Id = "due-task", Name = "test", Workspace = _root, Prompt = "test", NextRunAt = dueAt };
        var store = new FixedScheduleStore(task);
        var gate = runtime.BackendGate;
        await gate.UpdateAsync(new ExecutionBackendSettings(true));
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var scheduler = new ScheduleService(store, runtime, new FileLockCoordinator(), new LlmHttpFactory(),
            new CircuitBreaker(new RetryConfig()), (_, _, _, _) =>
            {
                ran.SetResult();
                return Task.FromResult(new AgentTurnResult("done", Cancelled: false, Error: null));
            }, new FixedClock(dueAt));

        Assert.Throws<ExecutionBackendUnavailableException>(() => scheduler.StartRun(task.Id));
        await Assert.ThrowsAsync<ExecutionBackendUnavailableException>(() => scheduler.RunNowAsync(task.Id, CancellationToken.None));
        await scheduler.TickAsync(CancellationToken.None);
        Assert.False(ran.Task.IsCompleted);
        Assert.Equal(dueAt, task.NextRunAt);
        Assert.Null(task.LastStatus);

        await gate.UpdateAsync(new ExecutionBackendSettings());
        await scheduler.TickAsync(CancellationToken.None);
        Assert.True(ran.Task.IsCompletedSuccessfully);
        Assert.Equal(ScheduleRunStatus.Success, task.LastStatus);
    }

    public void Dispose()
    {
        // SQLite pools keep the Windows test database open after runtime disposal.
        var databasePath = Path.Combine(_root, "runtime.db");
        if (File.Exists(databasePath))
        {
            using var connection = new SeekClawDatabase(databasePath).OpenConnection();
            SqliteConnection.ClearPool(connection);
        }
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FixedScheduleStore(ScheduledTask task) : IScheduleStore
    {
        public IReadOnlyList<ScheduledTask> List() => [task];
        public ScheduledTask? Get(string id) => id == task.Id ? task : null;

        public ScheduledTask? RecordRun(string id, string status, string? error = null, string? output = null)
        {
            if (id != task.Id) return null;
            task.LastStatus = status;
            task.NextRunAt = task.NextRunAt?.AddMinutes(1);
            return task;
        }

        public ScheduledTask Upsert(string? id, string name, string? workspace, string prompt, string cron, bool enabled,
            string? sessionId = null, bool runInWorktree = false, string notificationPolicy = "always") => throw new NotSupportedException();

        public ScheduledTask SetEnabled(string id, bool enabled) => throw new NotSupportedException();
        public void Remove(string id) => throw new NotSupportedException();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
