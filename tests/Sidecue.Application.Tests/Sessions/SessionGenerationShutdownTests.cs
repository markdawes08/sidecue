using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Sessions;

public sealed partial class SessionLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureShutdownSettlesWhileGenerationCancellationCallbackIsHeld(bool recover)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var deadline = TimeSpan.FromSeconds(5);
        await using var fixture = new Fixture();
        var controller = fixture.Controller;
        await controller.StartAsync(cancellationToken);
        using var permit = await controller.BeginGenerationAsync(NewRequest(), cancellationToken);
        Assert.True(controller.MarkGenerationStreaming(permit.Fence));
        var lease = Assert.IsType<FakeEffects.FakeCaptureLease>(fixture.Effects.LatestLease);
        using var releaseCallback = new ManualResetEventSlim();
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackReadToken = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = permit.CancellationToken.Register(() =>
        {
            callbackEntered.TrySetResult();
            try
            {
                if (!releaseCallback.Wait(TimeSpan.FromSeconds(20), CancellationToken.None))
                    throw new TimeoutException("Synthetic generation callback was not released.");
                callbackReadToken.TrySetResult(permit.CancellationToken.WaitHandle.WaitOne(0));
            }
            catch (Exception error)
            {
                callbackReadToken.TrySetException(error);
            }
        });

        // Dispatch the transition so the fixture can release the callback if the
        // implementation regresses to running it inline.
        Task shutdown = Task.Run(() => recover
            ? controller.ReportPersistenceFailureAsync(cancellationToken)
            : controller.EndAsync(cancellationToken), cancellationToken);
        try
        {
            await callbackEntered.Task.WaitAsync(deadline, cancellationToken);
            await lease.Disposed.Task.WaitAsync(deadline, cancellationToken);
            await shutdown.WaitAsync(deadline, cancellationToken);

            Assert.False(callbackReadToken.Task.IsCompleted);
            Assert.True(permit.CancellationToken.IsCancellationRequested);
            Assert.False(controller.IsCurrent(permit.Fence));
            Assert.False(controller.CompleteGeneration(permit.Fence));
            Assert.Null(controller.AnswerSnapshot.Fence);
            Assert.Equal(recover ? CaptureStopReason.Recovery : CaptureStopReason.End, Assert.Single(lease.Stops));
            Assert.Equal(recover ? SessionLifecycleState.RecoveryRequired : SessionLifecycleState.Completed,
                controller.Snapshot.State);
            Assert.Equal(SessionCaptureState.Stopped, controller.Snapshot.Capture);
            Assert.Equal(SessionGenerationState.Cancelled, controller.Snapshot.Generation);
            Assert.Equal(recover ? 0 : 1, fixture.Effects.FinalizeCalls);

            permit.Dispose();
        }
        finally
        {
            releaseCallback.Set();
            await shutdown.WaitAsync(deadline, cancellationToken);
        }

        Assert.True(await callbackReadToken.Task.WaitAsync(deadline, cancellationToken));
    }
}
