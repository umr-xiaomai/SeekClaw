using SeekClaw.Runtime.Execution;

namespace SeekClaw.Tests;

public sealed class ActiveTurnIdentityTests
{
    [Fact]
    public void LifecycleRequiresExplicitTransitionsAndCompletesOnce()
    {
        var identity = new ActiveTurnIdentity();
        Assert.Equal(ActiveTurnPhase.Reserved, identity.Phase);
        Assert.True(identity.IsActive);

        Assert.False(identity.TryBind("  "));
        Assert.True(identity.TryBind("turn"));
        Assert.Equal(ActiveTurnPhase.Bound, identity.Phase);
        Assert.Equal("turn", identity.ClientTurnId);
        Assert.False(identity.TryBind("other"));

        Assert.True(identity.TryStartExecuting());
        Assert.Equal(ActiveTurnPhase.Executing, identity.Phase);
        Assert.False(identity.TryStartExecuting());

        Assert.True(identity.TryBeginFinalizing());
        Assert.Equal(ActiveTurnPhase.Finalizing, identity.Phase);
        Assert.False(identity.IsActive);
        Assert.False(identity.TryBeginFinalizing());
        Assert.False(identity.TryStartExecuting());

        Assert.True(identity.TryComplete());
        Assert.Equal(ActiveTurnPhase.Completed, identity.Phase);
        Assert.False(identity.TryComplete());

        var untracked = new ActiveTurnIdentity();
        Assert.True(untracked.TryStartExecuting());
        Assert.Equal(ActiveTurnPhase.Executing, untracked.Phase);
    }

    [Fact]
    public void ReusedClientTurnIdGetsIndependentExecutionIdentity()
    {
        const string clientTurnId = "0f5bd70d-0d6f-4b69-8d4a-68c3e19b74a6";
        var first = new ActiveTurnIdentity();
        var second = new ActiveTurnIdentity();

        Assert.True(first.TryBind(clientTurnId));
        Assert.True(first.TryStartExecuting());
        Assert.True(first.TryBeginFinalizing());
        Assert.True(second.TryBind(clientTurnId));

        Assert.NotEqual(first.ExecutionId, second.ExecutionId);
        Assert.False(first.Matches(second.ExecutionId));
        Assert.False(second.Matches(first.ExecutionId));
    }
}
