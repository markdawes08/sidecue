using Sidecue.Application.Abstractions;
using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Sessions;

public sealed class SessionFinalizationDeadlineTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(4);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedOutFinalizationStaysInRecoveryAfterLateSettlement(bool lateFault)
    {
        await using var fixture = new Fixture(FinalizationBehavior.Blocked);
        CancellationToken ct = TestContext.Current.CancellationToken;
        await fixture.Controller.StartAsync(ct);
        Task ending = fixture.Controller.EndAsync(ct);
        await fixture.Effects.FinalizeEntered.Task.WaitAsync(Deadline, ct);
        Task settlement = fixture.Controller.WaitForFinalizationSettlementAsync(ct);
        Assert.False(settlement.IsCompleted);

        await ending.WaitAsync(Deadline, ct);
        AssertRecovery(fixture, EventErrorCategory.StorageUnavailable);
        Assert.False(settlement.IsCompleted);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await fixture.Controller.WaitForFinalizationSettlementAsync(cancelled.Token));
        Assert.False(settlement.IsCompleted);

        await fixture.Controller.EndAsync(ct);
        Assert.Equal(1, fixture.Effects.FinalizeCalls);
        if (lateFault) fixture.Effects.FinalizeRelease.TrySetException(new IOException("Synthetic private detail"));
        else fixture.Effects.FinalizeRelease.TrySetResult();
        await settlement.WaitAsync(Deadline, ct);
        AssertRecovery(fixture, EventErrorCategory.StorageUnavailable);
        Assert.Equal(1, fixture.Effects.FinalizeCalls);
    }

    [Fact]
    public async Task DisposalFirstPreservesItsRecoveryReasonAndPendingSettlement()
    {
        await using var fixture = new Fixture(FinalizationBehavior.Blocked, finalizationTimeout: TimeSpan.FromSeconds(1));
        CancellationToken ct = TestContext.Current.CancellationToken;
        await fixture.Controller.StartAsync(ct);
        Task ending = fixture.Controller.EndAsync(ct);
        await fixture.Effects.FinalizeEntered.Task.WaitAsync(Deadline, ct);
        Task settlement = fixture.Controller.WaitForFinalizationSettlementAsync(ct);

        await fixture.Controller.DisposeAsync().AsTask().WaitAsync(Deadline, ct);
        LifecycleSnapshot disposed = fixture.Controller.Snapshot;
        AssertRecovery(fixture, EventErrorCategory.Cancelled);
        Assert.False(ending.IsCompleted);
        Assert.False(settlement.IsCompleted);
        await ending.WaitAsync(Deadline, ct);
        Assert.Equal(disposed, fixture.Controller.Snapshot);

        fixture.Effects.FinalizeRelease.TrySetResult();
        await settlement.WaitAsync(Deadline, ct);
        Assert.Equal(disposed, fixture.Controller.Snapshot);
        Assert.Equal(1, fixture.Effects.FinalizeCalls);
    }

    [Fact]
    public async Task EarlierRecoveryRemainsAuthoritativeWhileFinalizationSettles()
    {
        await using var fixture = new Fixture(FinalizationBehavior.Blocked);
        CancellationToken ct = TestContext.Current.CancellationToken;
        await fixture.Controller.StartAsync(ct);
        Task ending = fixture.Controller.EndAsync(ct);
        await fixture.Effects.FinalizeEntered.Task.WaitAsync(Deadline, ct);
        Task settlement = fixture.Controller.WaitForFinalizationSettlementAsync(ct);
        await fixture.Controller.ReportTranscriptFailureAsync(EventErrorCategory.DeviceUnavailable);
        await ending.WaitAsync(Deadline, ct);
        AssertRecovery(fixture, EventErrorCategory.DeviceUnavailable);
        Assert.False(settlement.IsCompleted);

        fixture.Effects.FinalizeRelease.TrySetException(new IOException("Synthetic private detail"));
        await settlement.WaitAsync(Deadline, ct);
        AssertRecovery(fixture, EventErrorCategory.DeviceUnavailable);
        Assert.Equal(1, fixture.Effects.FinalizeCalls);
    }

    [Fact]
    public async Task SignalIsPublishedWhenEndIsAcceptedAndCompletesIfRecoverySkipsFinalization()
    {
        await using var fixture = new Fixture(FinalizationBehavior.Success, blockDrain: true);
        CancellationToken ct = TestContext.Current.CancellationToken;
        await fixture.Controller.StartAsync(ct);
        Task ending = fixture.Controller.EndAsync(ct);
        await fixture.Effects.DrainEntered.Task.WaitAsync(Deadline, ct);
        Task settlement = fixture.Controller.WaitForFinalizationSettlementAsync(ct);
        Assert.False(settlement.IsCompleted);

        await fixture.Controller.ReportPersistenceFailureAsync(ct);
        fixture.Effects.DrainRelease.TrySetResult(new DrainOutcome(true));
        await ending.WaitAsync(Deadline, ct);
        await settlement.WaitAsync(Deadline, ct);
        AssertRecovery(fixture, EventErrorCategory.StorageUnavailable);
        Assert.Equal(0, fixture.Effects.FinalizeCalls);
    }

    [Fact]
    public async Task SignalIsPendingWhileAnAcceptedEndWaitsForStart()
    {
        await using var fixture = new Fixture(FinalizationBehavior.Success, blockStart: true);
        CancellationToken ct = TestContext.Current.CancellationToken;
        Task starting = fixture.Controller.StartAsync(ct);
        await fixture.Effects.StartEntered.Task.WaitAsync(Deadline, ct);
        Task ending = fixture.Controller.EndAsync(ct);
        Task settlement = fixture.Controller.WaitForFinalizationSettlementAsync(ct);
        Assert.False(settlement.IsCompleted);
        Assert.Equal(0, fixture.Effects.FinalizeCalls);

        fixture.Effects.StartRelease.TrySetResult();
        await Task.WhenAll(starting, ending).WaitAsync(Deadline, ct);
        await settlement.WaitAsync(Deadline, ct);
        Assert.Equal(SessionLifecycleState.Completed, fixture.Controller.Snapshot.State);
        Assert.Equal(1, fixture.Effects.FinalizeCalls);
    }

    [Fact]
    public async Task NormalFinalizationCompletesOnceAndSynchronousPreAdmissionFailureSettles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var success = new Fixture(FinalizationBehavior.Success);
        await success.Controller.StartAsync(ct);
        await success.Controller.EndAsync(ct);
        await success.Controller.WaitForFinalizationSettlementAsync(ct).WaitAsync(Deadline, ct);
        await success.Controller.EndAsync(ct);
        Assert.Equal(SessionLifecycleState.Completed, success.Controller.Snapshot.State);
        Assert.Equal(1, success.Effects.FinalizeCalls);

        await using var failure = new Fixture(FinalizationBehavior.ThrowBeforeAdmission);
        await failure.Controller.StartAsync(ct);
        await failure.Controller.EndAsync(ct);
        await failure.Controller.WaitForFinalizationSettlementAsync(ct).WaitAsync(Deadline, ct);
        AssertRecovery(failure, EventErrorCategory.StorageUnavailable);
        Assert.Equal(1, failure.Effects.FinalizeCalls);
    }

    private static void AssertRecovery(Fixture fixture, EventErrorCategory category)
    {
        Assert.Equal(SessionLifecycleState.RecoveryRequired, fixture.Controller.Snapshot.State);
        Assert.Equal(category, fixture.Controller.Snapshot.Error);
        Assert.False(fixture.Effects.Acquiring);
    }

    private enum FinalizationBehavior { Success, Blocked, ThrowBeforeAdmission }

    private sealed class Fixture : IAsyncDisposable
    {
        public Fixture(FinalizationBehavior behavior, TimeSpan? finalizationTimeout = null, bool blockDrain = false, bool blockStart = false)
        {
            var session = new SessionId(Guid.NewGuid());
            Effects = new FakeEffects(behavior, blockDrain, blockStart);
            Controller = new SessionLifecycleCoordinator(session, new Clock(session), Effects,
                TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(2), finalizationTimeout ?? TimeSpan.FromMilliseconds(300));
        }
        public FakeEffects Effects { get; }
        public SessionLifecycleCoordinator Controller { get; }
        public async ValueTask DisposeAsync()
        {
            Effects.FinalizeRelease.TrySetResult();
            Effects.DrainRelease.TrySetResult(new DrainOutcome(true));
            Effects.StartRelease.TrySetResult();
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

    private sealed class FakeEffects(FinalizationBehavior behavior, bool blockDrain, bool blockStart) : ISessionLifecycleEffects
    {
        private int finalizeCalls;
        private int acquiring;
        public int FinalizeCalls => Volatile.Read(ref finalizeCalls);
        public bool Acquiring => Volatile.Read(ref acquiring) != 0;
        public TaskCompletionSource FinalizeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinalizeRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DrainEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<DrainOutcome> DrainRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StartRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task PersistStartAsync(SessionId session, CancellationToken cancellationToken)
        {
            StartEntered.TrySetResult();
            return blockStart ? StartRelease.Task : Task.CompletedTask;
        }
        public Task<ICaptureLease> OpenCaptureAsync(SessionId session, CancellationToken cancellationToken) => Task.FromResult<ICaptureLease>(new Lease(this));
        public void FenceCapture(SessionId session, CaptureStopReason reason, TimelinePosition cutoff) => Interlocked.Exchange(ref acquiring, 0);
        public Task PauseAsync(SessionId session, TimelinePosition cutoff, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<DrainOutcome> StopAndDrainAsync(SessionId session, TimelinePosition cutoff, TimeSpan deadline, CancellationToken cancellationToken)
        {
            DrainEntered.TrySetResult();
            return blockDrain ? DrainRelease.Task : Task.FromResult(new DrainOutcome(true));
        }
        public Task FinalizeAndEnqueueAsync(SessionId session, DrainOutcome outcome, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref finalizeCalls);
            FinalizeEntered.TrySetResult();
            return behavior switch
            {
                FinalizationBehavior.Success => Task.CompletedTask,
                FinalizationBehavior.Blocked => FinalizeRelease.Task,
                FinalizationBehavior.ThrowBeforeAdmission => throw new IOException("Synthetic private detail"),
                _ => throw new InvalidOperationException()
            };
        }
        public Task ClearDerivedContextAsync(SessionId session, ContextEpoch epoch, TimelinePosition boundary, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task HideAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopForRecoveryAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MarkInterruptedAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        private sealed class Lease(FakeEffects owner) : ICaptureLease
        {
            public void Activate() => Interlocked.Exchange(ref owner.acquiring, 1);
            public Task StopAsync(CaptureStopReason reason, CancellationToken cancellationToken) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
