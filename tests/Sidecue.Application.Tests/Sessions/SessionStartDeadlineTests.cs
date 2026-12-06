using Sidecue.Application.Abstractions;
using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Sessions;

public sealed class SessionStartDeadlineTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(4);

    [Fact]
    public async Task EndDuringUnresolvedStartEntersRecoveryAndWaitsForSettlement()
    {
        await using var fixture = new Fixture(StartBehavior.AsyncBlocked);
        CancellationToken ct = TestContext.Current.CancellationToken;
        Task starting = fixture.Controller.StartAsync(ct);
        await fixture.Effects.Entered.Task.WaitAsync(Deadline, ct);
        Task settlement = fixture.Controller.WaitForStartSettlementAsync(ct);
        Assert.False(settlement.IsCompleted);

        Task ending = fixture.Controller.EndAsync(ct);
        await Task.WhenAll(starting, ending).WaitAsync(Deadline, ct);
        AssertRecoveryWithoutCaptureOrFinalization(fixture);
        Assert.False(settlement.IsCompleted);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await fixture.Controller.WaitForStartSettlementAsync(cancelled.Token));
        Assert.False(settlement.IsCompleted);

        fixture.Effects.Release.TrySetResult();
        await settlement.WaitAsync(Deadline, ct);
        await fixture.Controller.EndAsync(ct);
        await fixture.Controller.StartAsync(ct);
        Assert.Equal(1, fixture.Effects.PersistCalls);
        AssertRecoveryWithoutCaptureOrFinalization(fixture);
    }

    [Fact]
    public async Task EndWithStartSettledBeforeDeadlineFinalizesWithoutOpeningCapture()
    {
        await using var fixture = new Fixture(StartBehavior.AsyncBlocked);
        CancellationToken ct = TestContext.Current.CancellationToken;
        Task starting = fixture.Controller.StartAsync(ct);
        await fixture.Effects.Entered.Task.WaitAsync(Deadline, ct);
        Task ending = fixture.Controller.EndAsync(ct);
        Assert.Equal(SessionLifecycleState.Stopping, fixture.Controller.Snapshot.State);
        fixture.Effects.Release.TrySetResult();
        await Task.WhenAll(starting, ending).WaitAsync(Deadline, ct);
        await fixture.Controller.WaitForStartSettlementAsync(ct).WaitAsync(Deadline, ct);
        Assert.Equal(SessionLifecycleState.Completed, fixture.Controller.Snapshot.State);
        Assert.Equal(0, fixture.Effects.OpenCalls);
        Assert.Equal(1, fixture.Effects.DrainCalls);
        Assert.Equal(1, fixture.Effects.FinalizeCalls);
    }

    [Fact]
    public async Task SynchronousBlockedEffectDoesNotBlockCallerAndPauseEntersRecovery()
    {
        await using var fixture = new Fixture(StartBehavior.SyncBlocked);
        CancellationToken ct = TestContext.Current.CancellationToken;
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task starting = Task.Run(() =>
        {
            Task operation = fixture.Controller.StartAsync(ct);
            returned.TrySetResult();
            return operation;
        }, CancellationToken.None);
        try
        {
            await fixture.Effects.Entered.Task.WaitAsync(Deadline, ct);
            await returned.Task.WaitAsync(Deadline, ct);
            Task pause = fixture.Controller.PauseAsync(ct);
            await Task.WhenAll(starting, pause).WaitAsync(Deadline, ct);
            AssertRecoveryWithoutCaptureOrFinalization(fixture);
            Assert.False(fixture.Controller.WaitForStartSettlementAsync(ct).IsCompleted);

            fixture.Effects.Release.TrySetResult();
            await fixture.Controller.WaitForStartSettlementAsync(ct).WaitAsync(Deadline, ct);
            AssertRecoveryWithoutCaptureOrFinalization(fixture);
        }
        finally { fixture.Effects.Release.TrySetResult(); }
    }

    [Fact]
    public async Task DisposeDuringUnresolvedStartFencesLateFaultAndSettlementHidesException()
    {
        var fixture = new Fixture(StartBehavior.AsyncBlocked, TimeSpan.FromSeconds(1));
        CancellationToken ct = TestContext.Current.CancellationToken;
        Task starting = fixture.Controller.StartAsync(ct);
        await fixture.Effects.Entered.Task.WaitAsync(Deadline, ct);
        Task settlement = fixture.Controller.WaitForStartSettlementAsync(ct);
        try
        {
            await fixture.Controller.DisposeAsync().AsTask().WaitAsync(Deadline, ct);
            LifecycleSnapshot disposedSnapshot = fixture.Controller.Snapshot;
            AssertRecoveryWithoutCaptureOrFinalization(fixture, EventErrorCategory.Cancelled);
            Assert.False(starting.IsCompleted);
            await starting.WaitAsync(Deadline, ct);
            Assert.Equal(disposedSnapshot, fixture.Controller.Snapshot);
            Assert.False(settlement.IsCompleted);

            fixture.Effects.Release.TrySetException(new IOException("Synthetic storage failure."));
            await settlement.WaitAsync(Deadline, ct);
            Assert.Equal(disposedSnapshot, fixture.Controller.Snapshot);
            AssertRecoveryWithoutCaptureOrFinalization(fixture, EventErrorCategory.Cancelled);
        }
        finally
        {
            fixture.Effects.Release.TrySetResult();
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task TimeoutBeforeDisposeKeepsStorageFailureAfterLateSettlement()
    {
        var fixture = new Fixture(StartBehavior.AsyncBlocked);
        CancellationToken ct = TestContext.Current.CancellationToken;
        try
        {
            Task starting = fixture.Controller.StartAsync(ct);
            await fixture.Effects.Entered.Task.WaitAsync(Deadline, ct);
            Task settlement = fixture.Controller.WaitForStartSettlementAsync(ct);
            await starting.WaitAsync(Deadline, ct);
            AssertRecoveryWithoutCaptureOrFinalization(fixture);
            await fixture.Controller.DisposeAsync().AsTask().WaitAsync(Deadline, ct);
            LifecycleSnapshot disposedSnapshot = fixture.Controller.Snapshot;
            Assert.False(settlement.IsCompleted);
            fixture.Effects.Release.TrySetResult();
            await settlement.WaitAsync(Deadline, ct);
            Assert.Equal(disposedSnapshot, fixture.Controller.Snapshot);
            AssertRecoveryWithoutCaptureOrFinalization(fixture);
        }
        finally { await fixture.DisposeAsync(); }
    }

    [Fact]
    public async Task SettledStartOpensOnlyOnSuccessAndNormalEndStillFinalizes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var success = new Fixture(StartBehavior.Success);
        await success.Controller.StartAsync(ct);
        await success.Controller.WaitForStartSettlementAsync(ct).WaitAsync(Deadline, ct);
        Assert.Equal(SessionLifecycleState.Listening, success.Controller.Snapshot.State);
        Assert.Equal(1, success.Effects.OpenCalls);
        await success.Controller.EndAsync(ct);
        Assert.Equal(SessionLifecycleState.Completed, success.Controller.Snapshot.State);
        Assert.Equal(1, success.Effects.DrainCalls);
        Assert.Equal(1, success.Effects.FinalizeCalls);

        await using var failed = new Fixture(StartBehavior.Failure);
        await failed.Controller.StartAsync(ct);
        await failed.Controller.WaitForStartSettlementAsync(ct).WaitAsync(Deadline, ct);
        AssertRecoveryWithoutCaptureOrFinalization(failed);
    }

    private static void AssertRecoveryWithoutCaptureOrFinalization(Fixture fixture,
        EventErrorCategory expectedError = EventErrorCategory.StorageUnavailable)
    {
        Assert.Equal(SessionLifecycleState.RecoveryRequired, fixture.Controller.Snapshot.State);
        Assert.Equal(expectedError, fixture.Controller.Snapshot.Error);
        Assert.Equal(0, fixture.Effects.OpenCalls);
        Assert.Equal(0, fixture.Effects.DrainCalls);
        Assert.Equal(0, fixture.Effects.FinalizeCalls);
    }

    private enum StartBehavior { Success, Failure, AsyncBlocked, SyncBlocked }

    private sealed class Fixture : IAsyncDisposable
    {
        public Fixture(StartBehavior behavior, TimeSpan? startTimeout = null)
        {
            var session = new SessionId(Guid.NewGuid());
            Effects = new FakeEffects(behavior);
            Controller = new SessionLifecycleCoordinator(session, new Clock(session), Effects,
                TimeSpan.FromMilliseconds(300), startTimeout ?? TimeSpan.FromMilliseconds(300));
        }

        public FakeEffects Effects { get; }
        public SessionLifecycleCoordinator Controller { get; }

        public async ValueTask DisposeAsync()
        {
            Effects.Release.TrySetResult();
            await Controller.DisposeAsync();
        }
    }

    private sealed class Clock(SessionId session) : ISessionClock
    {
        public SessionClockAnchor Anchor { get; } = new(session,
            new TimelinePosition(new TimelineEpochId(Guid.NewGuid()), new SessionOffset(0)),
            new UtcTimestamp(DateTimeOffset.UnixEpoch));
        public TimelinePosition GetPosition() => Anchor.Origin;
        public UtcTimestamp GetUtcNow() => Anchor.UtcAtOrigin;
    }

    private sealed class FakeEffects(StartBehavior behavior) : ISessionLifecycleEffects
    {
        private int persistCalls;
        private int openCalls;
        private int drainCalls;
        private int finalizeCalls;
        public int PersistCalls => Volatile.Read(ref persistCalls);
        public int OpenCalls => Volatile.Read(ref openCalls);
        public int DrainCalls => Volatile.Read(ref drainCalls);
        public int FinalizeCalls => Volatile.Read(ref finalizeCalls);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PersistStartAsync(SessionId session, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref persistCalls);
            Entered.TrySetResult();
            if (behavior == StartBehavior.SyncBlocked) Release.Task.GetAwaiter().GetResult();
            return behavior switch
            {
                StartBehavior.Failure => Task.FromException(new IOException("Synthetic storage failure.")),
                StartBehavior.AsyncBlocked => Release.Task,
                _ => Task.CompletedTask
            };
        }

        public Task<ICaptureLease> OpenCaptureAsync(SessionId session, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref openCalls);
            return Task.FromResult<ICaptureLease>(new Lease());
        }
        public void FenceCapture(SessionId session, CaptureStopReason reason, TimelinePosition cutoff) { }
        public Task PauseAsync(SessionId session, TimelinePosition cutoff, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<DrainOutcome> StopAndDrainAsync(SessionId session, TimelinePosition cutoff, TimeSpan deadline, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref drainCalls);
            return Task.FromResult(new DrainOutcome(true));
        }
        public Task FinalizeAndEnqueueAsync(SessionId session, DrainOutcome outcome, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref finalizeCalls);
            return Task.CompletedTask;
        }
        public Task ClearDerivedContextAsync(SessionId session, ContextEpoch epoch, TimelinePosition boundary, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task HideAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopForRecoveryAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MarkInterruptedAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        private sealed class Lease : ICaptureLease
        {
            public void Activate() { }
            public Task StopAsync(CaptureStopReason reason, CancellationToken cancellationToken) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
