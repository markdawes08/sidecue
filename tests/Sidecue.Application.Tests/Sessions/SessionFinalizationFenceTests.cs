using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Sessions;

public sealed class SessionFinalizationFenceTests
{
    [Fact]
    public void AnAdmittedCommitCannotReopenARecoveryFenceWhenItSettles()
    {
        var fence = new SessionFinalizationFence(new SessionId(Guid.NewGuid()));
        Assert.True(fence.TryBeginCommit());

        fence.FenceRecovery();
        fence.FinishCommit();

        Assert.True(fence.IsFenced);
        Assert.False(fence.TryBeginCommit());
    }
}
