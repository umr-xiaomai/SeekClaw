using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Execution;
using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.SubAgents;

namespace SeekClaw.Tests;

public sealed class SubAgentConcurrencyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("seekclaw-subagent-concurrency-").FullName;

    [Fact]
    public async Task SimultaneousStartsCompeteForOneSlotAndCancellationReleasesIt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancelStartup = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var ct = timeout.Token;
        await using var manager = CreateManager();
        using var budget = new SubAgentTurnBudget();
        manager.SetConcurrency("parent", 1);
        var launch = Signal();
        var preparing = Signal();
        var blocked = Signal();
        var finish = Signal();
        var rejects = 0;
        async Task Start(string id)
        {
            await launch.Task.WaitAsync(ct);
            try
            {
                await manager.StartAsync("parent", async token =>
                {
                    preparing.SetResult();
                    await finish.Task.WaitAsync(token);
                    return Plan(id);
                }, cancelStartup.Token, budget);
            }
            catch (SubAgentBusyException ex)
            {
                Assert.Contains("parent session is busy (1", ex.Message);
                Interlocked.Increment(ref rejects);
                blocked.SetResult();
            }
            catch (OperationCanceledException) when (cancelStartup.IsCancellationRequested) { }
        }

        var first = Task.Run(() => Start("one"), ct);
        var second = Task.Run(() => Start("two"), ct);
        try
        {
            launch.SetResult();
            await Task.WhenAll(preparing.Task, blocked.Task).WaitAsync(ct);
            Assert.Equal(new SubAgentConcurrencySnapshot(1, 0, 1, 0), manager.GetConcurrency("parent"));
            Assert.Empty(manager.List("parent"));
            Assert.Equal(3, manager.GetConcurrency("different-parent").Limit);
        }
        finally
        {
            cancelStartup.Cancel();
            await Task.WhenAll(first, second).WaitAsync(ct);
        }

        Assert.Equal(1, rejects);
        Assert.Equal(new SubAgentConcurrencySnapshot(1, 0, 0, 0), manager.GetConcurrency("parent"));
        await manager.StartAsync("parent", _ => Task.FromResult(Plan("replacement")), ct, budget);
        await manager.WaitForCurrentRunAsync("parent", "replacement", ct);
        Assert.Equal(1, manager.GetConcurrency("parent").TurnStarted);
    }

    [Fact]
    public async Task LoweringTheLimitDoesNotCancelAdmittedRunsAndResetRestoresDefault()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var manager = CreateManager();
        var release = Signal();
        var firstEntered = Signal();
        var secondEntered = Signal();
        Task<JsonObject> Hold(string parent, string name, TaskCompletionSource entered) =>
            manager.StartAsync(parent, _ => Task.FromResult(Plan(name, async token =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
            })), ct);

        try
        {
            await Hold("parent", "one", firstEntered);
            await Hold("parent", "two", secondEntered);
            await Task.WhenAll(firstEntered.Task, secondEntered.Task).WaitAsync(ct);
            Assert.Equal(new SubAgentConcurrencySnapshot(1, 2, 0, null), manager.SetConcurrency("parent", 1));
            Assert.Equal(3, manager.GetConcurrency("other-parent").Limit);
            await Assert.ThrowsAsync<SubAgentBusyException>(() => Hold("parent", "three", Signal()));
            Assert.Equal("running", (string?)manager.Get("parent", "one")["status"]);
            Assert.Equal("running", (string?)manager.Get("parent", "two")["status"]);

            await manager.CancelAsync("parent", "one", ct);
            await Assert.ThrowsAsync<SubAgentBusyException>(() => Hold("parent", "three", Signal()));
            await manager.CancelAsync("parent", "two", ct);
            var thirdEntered = Signal();
            await Hold("parent", "three", thirdEntered);
            await thirdEntered.Task.WaitAsync(ct);
            Assert.Equal(1, manager.GetConcurrency("parent").Running);
            Assert.Equal(5, manager.SetConcurrency("parent", 5).Limit);
            Assert.Equal(5, manager.GetConcurrency("parent").Limit);
            Assert.Equal(new SubAgentConcurrencySnapshot(null, 1, 0, null), manager.SetConcurrency("parent", null));
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task HundredConcurrentChildrenAreIndependentOfOtherSessions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var manager = CreateManager();
        using var budget = new SubAgentTurnBudget();
        var release = Signal();
        Task<JsonObject> Hold(string parent, int number, SubAgentTurnBudget? turn = null) =>
            manager.StartAsync(parent, _ => Task.FromResult(Plan($"{parent}-{number}", token => release.Task.WaitAsync(token))), ct, turn);

        Assert.Throws<ArgumentOutOfRangeException>(() => manager.SetConcurrency("parent", 101));
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.SetConcurrency("parent", 0));
        manager.SetConcurrency("parent", 100);
        try
        {
            for (var i = 0; i < 100; i++) await Hold("parent", i, budget);
            await Assert.ThrowsAsync<SubAgentBusyException>(() => Hold("parent", 100));
            for (var i = 0; i < 3; i++) await Hold("other", i);
            await Assert.ThrowsAsync<SubAgentBusyException>(() => Hold("other", 3));
            Assert.Equal(new SubAgentConcurrencySnapshot(100, 100, 0, 100), manager.GetConcurrency("parent"));
            Assert.Equal(new SubAgentConcurrencySnapshot(null, 3, 0, null), manager.GetConcurrency("other"));
            await manager.CancelAsync("parent", "parent-0", ct);
            await Hold("parent", 100);
            Assert.Equal(100, manager.GetConcurrency("parent").Running);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task UltraBudgetCountsSuccessfulNewTasksAcrossWavesAndClearsAtTurnEnd()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var manager = CreateManager();
        using (var budget = new SubAgentTurnBudget())
        {
            manager.SetConcurrency("parent", 1);
            for (var i = 0; i < SubAgentTurnBudget.MaxStarts(1) - 1; i++)
            {
                var id = $"task-{i}";
                await manager.StartAsync("parent", _ => Task.FromResult(Plan(id)), ct, budget);
                await manager.WaitForCurrentRunAsync("parent", id, ct);
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartAsync("parent",
                _ => throw new InvalidOperationException("Mock startup failure"), ct, budget));
            Assert.Equal(9, manager.GetConcurrency("parent").TurnStarted);

            await manager.StartAsync("parent", _ => Task.FromResult(Plan("tenth")), ct, budget);
            await manager.WaitForCurrentRunAsync("parent", "tenth", ct);
            var exhausted = await Assert.ThrowsAsync<SubAgentBusyException>(() => manager.StartAsync("parent",
                _ => throw new InvalidOperationException("Exhausted starts must not enter preparation."), ct, budget));
            Assert.Contains("at most 10", exhausted.Message);
            Assert.Equal(new SubAgentConcurrencySnapshot(1, 0, 0, 10), manager.GetConcurrency("parent"));

            await manager.StartAsync("parent", _ => Task.FromResult(Plan("tenth")), ct);
            await manager.WaitForCurrentRunAsync("parent", "tenth", ct);
            Assert.Equal(10, manager.GetConcurrency("parent").TurnStarted);
        }

        Assert.Equal(new SubAgentConcurrencySnapshot(1, 0, 0, null), manager.GetConcurrency("parent"));
    }

    [Fact]
    public void DelegationWavesRespectLimitChangesAndPreserveToolOrder()
    {
        var calls = new[] { "delegate", "read", "delegate", "delegate", "read", "delegate", "delegate" }
            .Select((kind, index) => new ToolCallRequest(index.ToString(), kind == "delegate" ? InvokeSubAgentTool.ToolName : "read_file", "{}"))
            .ToArray();
        var limit = 2;
        using var waves = Agent.SplitSubAgentToolBatch(calls, () => limit).GetEnumerator();
        Assert.True(waves.MoveNext());
        Assert.Equal(calls[..3], waves.Current);
        limit = 1;
        Assert.True(waves.MoveNext());
        Assert.Equal(calls[3..5], waves.Current);
        Assert.True(waves.MoveNext());
        Assert.Equal(calls[5..6], waves.Current);
        Assert.True(waves.MoveNext());
        Assert.Equal(calls[6..], waves.Current);
        Assert.False(waves.MoveNext());
    }

    private SubAgentTaskManager CreateManager() => new(new ExecutionRecordStore(new SeekClawDatabase(Path.Combine(_root, "data.db"))));

    private static SubAgentTaskManager.StartPlan Plan(string id, Func<CancellationToken, Task>? run = null) =>
        new(new JsonObject { ["id"] = id }, async (_, ct) =>
        {
            if (run is not null) await run(ct);
            return new AgentTurnResult("done", false, null);
        });

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        var path = Path.Combine(_root, "data.db");
        if (File.Exists(path))
        {
            using var connection = new SeekClawDatabase(path).OpenConnection();
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
        }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
