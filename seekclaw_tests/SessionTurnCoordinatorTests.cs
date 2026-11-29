using SeekClaw.Runtime.Execution;

namespace SeekClaw.Tests;

public sealed class SessionTurnCoordinatorTests
{
    [Fact]
    public async Task TryAcquireReturnsImmediatelyWhenTheLocalKeyIsHeld()
    {
        var coordinator = new SessionTurnCoordinator();
        var first = await coordinator.AcquireAsync("session", CancellationToken.None);
        try
        {
            var attempt = coordinator.TryAcquireAsync("session", CancellationToken.None);
            Assert.True(attempt.IsCompletedSuccessfully);
            Assert.Null(await attempt);
            using var unrelated = await coordinator.TryAcquireAsync("other-session", CancellationToken.None);
            Assert.NotNull(unrelated);
        }
        finally
        {
            first.Dispose();
        }

        using var next = await coordinator.TryAcquireAsync("session", CancellationToken.None);
        Assert.NotNull(next);
        Assert.Null(await coordinator.TryAcquireAsync("session", CancellationToken.None));
    }

    [Fact]
    public async Task TryAcquireSharesTheFileLockWithBlockingAcquisition()
    {
        var directory = Directory.CreateTempSubdirectory("seekclaw-turn-lock-");
        try
        {
            var blocking = new SessionTurnCoordinator(directory.FullName);
            var trying = new SessionTurnCoordinator(directory.FullName);
            using var held = await blocking.AcquireAsync("session", CancellationToken.None);
            var attempt = trying.TryAcquireAsync("session", CancellationToken.None);
            Assert.True(attempt.IsCompletedSuccessfully);
            Assert.Null(await attempt);

            held.Dispose();
            using var next = await trying.TryAcquireAsync("session", CancellationToken.None);
            Assert.NotNull(next);
            using var cancellation = new CancellationTokenSource();
            var waiter = blocking.AcquireAsync("session", cancellation.Token);
            Assert.False(waiter.IsCompleted);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

            next!.Dispose();
            using var reacquired = await blocking.TryAcquireAsync("session", CancellationToken.None);
            Assert.NotNull(reacquired);
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles("*.lock")) file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public async Task CancelledTryAcquireDoesNotLeakTheLocalKey()
    {
        var coordinator = new SessionTurnCoordinator();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator.TryAcquireAsync("session", new CancellationToken(canceled: true)));
        using var lease = await coordinator.TryAcquireAsync("session", CancellationToken.None);
        Assert.NotNull(lease);
    }
}
