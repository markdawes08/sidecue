using Sidecue.Application.Assistance;
using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Sessions;

public sealed partial class SessionAnswerIntegrationTests
{
    [Fact]
    public async Task ReplacementAllowsCancellationCallbackToReenterPauseAndFencesOldAnswer()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        await using var fixture = new Fixture(StreamMode.Blocked);
        await fixture.Controller.StartAsync(cancellationToken);
        using var old = await fixture.Controller.BeginGenerationAsync(NewRequest(), cancellationToken);
        Task<AnswerStreamPumpResult> oldRun = fixture.RunAsync(old, cancellationToken);
        var reentered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = default;
        Task<GenerationPermit>? replacing = null;

        try
        {
            await fixture.Provider.Waiting.Task.WaitAsync(timeout, cancellationToken);
            Assert.Equal("Synthetic answer", fixture.Controller.AnswerSnapshot.Text);
            registration = old.CancellationToken.Register(() =>
            {
                try
                {
                    fixture.Controller.PauseAsync(cancellationToken)
                        .WaitAsync(timeout, cancellationToken).GetAwaiter().GetResult();
                    reentered.TrySetResult();
                    releaseCallback.Task.WaitAsync(timeout, cancellationToken).GetAwaiter().GetResult();
                }
                catch (Exception error) { reentered.TrySetException(error); }
                finally { callbackFinished.TrySetResult(); }
            });

            replacing = Task.Run(
                () => fixture.Controller.BeginGenerationAsync(NewRequest(), cancellationToken), cancellationToken);
            GenerationPermit replacement = await replacing.WaitAsync(timeout, cancellationToken);
            await reentered.Task.WaitAsync(timeout, cancellationToken);

            Assert.Equal(SessionLifecycleState.Paused, fixture.Controller.Snapshot.State);
            Assert.True(old.CancellationToken.IsCancellationRequested);
            Assert.False(fixture.Controller.IsCurrent(old.Fence));
            Assert.True(fixture.Controller.IsCurrent(replacement.Fence));

            fixture.Provider.Release.TrySetResult();
            Assert.NotEqual(AnswerStreamPumpOutcome.Completed, (await oldRun.WaitAsync(timeout, cancellationToken)).Outcome);
            Assert.Equal(replacement.Fence, fixture.Controller.AnswerSnapshot.Fence);
            Assert.Equal(AnswerProjectionState.AwaitingStart, fixture.Controller.AnswerSnapshot.State);
            Assert.Empty(fixture.Controller.AnswerSnapshot.Text);
            Assert.False(callbackFinished.Task.IsCompleted);
        }
        finally
        {
            releaseCallback.TrySetResult();
            fixture.Provider.Release.TrySetResult();
            await registration.DisposeAsync();
            if (replacing is not null) (await replacing.WaitAsync(timeout, cancellationToken)).Dispose();
            await oldRun.WaitAsync(timeout, cancellationToken);
        }

        static RequestId NewRequest() => new(Guid.NewGuid());
    }
}
