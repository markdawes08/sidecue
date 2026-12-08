using System.Collections.Concurrent;
using System.Threading.Channels;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Sessions;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Pipeline;

public sealed partial class TranscriptCaptureLifecycleTests
{
    [Fact]
    public async Task RecoveryObserverReceivesFinalRetainedAfterRecoveryBegins()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory { IgnoreResponseCancellation = true };
        var store = new Store();
        var inner = new StoredEffects();
        var notifications = new ConcurrentQueue<TranscriptRecoverySnapshot>();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8);
        effects.RecoveryChanged += notifications.Enqueue;
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        clock.AdvanceTo(100_000);
        await coordinator.ReportPersistenceFailureAsync(timeout.Token);
        Assert.Equal(SessionLifecycleState.RecoveryRequired, coordinator.Snapshot.State);

        FinalSegment late = Final(active.Microphone, 74, 0, 100_000);
        active.Transcriber.Send(late);
        await WaitUntilAsync(() => notifications.Any(snapshot =>
            snapshot.Unsaved.Any(item => item.Header.EventId == late.Header.EventId)), timeout.Token);
        Assert.Contains(effects.RecoverySnapshot.Unsaved, item => item.Header.EventId == late.Header.EventId);
        Assert.Empty(store.Entries);
        active.Transcriber.Complete();
        await WaitUntilAsync(() => active.Mic.Disposed && active.Remote.Disposed, timeout.Token);
    }

    [Fact]
    public async Task EndDeadlineFencesFinalAdmittedBeforeRecoveryRegistration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        using var timer = new ManualTimeProvider();
        var factory = new CaptureFactory();
        var store = new Store();
        var inner = new StoredEffects();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8, timer);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        clock.AdvanceTo(100_000);
        FinalSegment admitted = Final(active.Microphone, 73, 0, 100_000);
        Assert.True(active.Gate.TryBeginStaging(admitted));
        Assert.Empty(effects.RecoverySnapshot.Unsaved);

        Task ending = coordinator.EndAsync(timeout.Token);
        await timer.TimerCreated.Task.WaitAsync(timeout.Token);
        timer.Expire();
        await ending.WaitAsync(timeout.Token);
        Assert.Equal(SessionLifecycleState.RecoveryRequired, coordinator.Snapshot.State);
        Assert.True(effects.RecoverySnapshot.RecoveryRequired);
        Assert.Null(inner.Finalized);
        try
        {
            Assert.True(await effects.TrackPending(admitted, active.Gate, timeout.Token));
        }
        finally
        {
            active.Gate.EndStaging();
        }
        Assert.Contains(effects.RecoverySnapshot.Unsaved, item => item.Header.EventId == admitted.Header.EventId);
        Assert.Empty(store.Entries);
        active.Transcriber.Complete();
    }

    [Fact]
    public async Task EndDeadlineRetainsOrReportsFinalWaitingForStagingSpace()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        using var timer = new ManualTimeProvider();
        var factory = new CaptureFactory();
        var store = new Store { BlockFirstWrite = true, IgnoreWriteCancellation = true };
        var inner = new StoredEffects();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8, timer,
            recoveryMaximumBytes: 4_096, recoveryMaximumItems: 3,
            recoveryReserveBytes: 1_024, recoveryReserveItems: 1);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        clock.AdvanceTo(100_000);
        active.Transcriber.Send(Final(active.Microphone, 70, 0, 100_000));
        await store.WriteEntered.Task.WaitAsync(timeout.Token);
        active.Transcriber.Send(Final(active.Microphone, 71, 0, 100_000));
        FinalSegment waiting = Final(active.Microphone, 72, 0, 100_000);
        active.Transcriber.Send(waiting);
        await WaitUntilAsync(() => active.Transcriber.Emitted.Length >= 3, timeout.Token);

        Task ending = coordinator.EndAsync(timeout.Token);
        await timer.TimerCreated.Task.WaitAsync(timeout.Token);
        timer.Expire();
        await ending.WaitAsync(timeout.Token);
        Assert.Equal(SessionLifecycleState.RecoveryRequired, coordinator.Snapshot.State);
        Assert.True(effects.RecoverySnapshot.RecoveryRequired);
        Assert.Null(inner.Finalized);
        await WaitUntilAsync(() => effects.RecoverySnapshot.Unsaved.Any(item => item.Header.EventId == waiting.Header.EventId)
            || effects.RecoverySnapshot.LostItems > 0, timeout.Token);
        var recovery = effects.RecoverySnapshot;
        Assert.True(recovery.Unsaved.Any(item => item.Header.EventId == waiting.Header.EventId) || recovery.CoverageIncomplete);
        Assert.InRange(recovery.RetainedBytes, 0, 4_096);

        store.AllowWrite.TrySetResult();
        active.Transcriber.Complete();
        await WaitUntilAsync(() => active.Mic.Disposed && active.Remote.Disposed, timeout.Token);
    }

    [Fact]
    public async Task FailedInitialSnapshotLeavesConfirmedVersionUnknown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var inner = new StoredEffects();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, new UnreadableStore(),
            (_, _) => ValueTask.CompletedTask, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        await WaitUntilAsync(() => coordinator.Snapshot.State == SessionLifecycleState.RecoveryRequired, timeout.Token);
        Assert.Equal(EventErrorCategory.StorageUnavailable, coordinator.Snapshot.Error);
        Assert.True(effects.RecoverySnapshot.RecoveryRequired);
        Assert.False(effects.RecoverySnapshot.LastConfirmedVersionKnown);
        Assert.Empty(factory.Batches);
    }

    [Fact]
    public async Task TargetedLookupAdvancesRecoveryVersionFromItsConsistentRead()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var store = new Store();
        var inner = new StoredEffects();
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; }, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);
        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        Assert.Equal(0, effects.RecoverySnapshot.LastConfirmedCommitVersion.Value);

        var previouslyCommitted = Final(active.Microphone, 75, 0, 100_000);
        _ = await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, previouslyCommitted), timeout.Token);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        var partial = new PartialSegment(new TranscriptEventHeader(ContractVersion.Current, active.Microphone,
            new EventId(new Guid("77777777-7777-7777-7777-777777777777")), new EventSequence(76)),
            new SegmentId(new Guid("88888888-8888-8888-8888-888888888888")), new SegmentRevision(1),
            Interval(0, 100_000), "Synthetic pending");
        active.Transcriber.Send(partial);
        Assert.Equal(TranscriptPipelineUpdateKind.Partial, (await updates.Reader.ReadAsync(timeout.Token)).Kind);
        Assert.True(effects.RecoverySnapshot.LastConfirmedVersionKnown);
        Assert.Equal(1, effects.RecoverySnapshot.LastConfirmedCommitVersion.Value);
        active.Transcriber.Complete();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedOrMismatchedLookupEntersRecoveryWithoutTrustingItsVersion(bool fail)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var store = new Store { FailLookups = fail, ReturnWrongLookupIdentity = !fail };
        var inner = new StoredEffects();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);
        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        var partial = new PartialSegment(new TranscriptEventHeader(ContractVersion.Current, active.Microphone,
            new EventId(new Guid("77777777-7777-7777-7777-777777777777")), new EventSequence(1)),
            new SegmentId(new Guid("88888888-8888-8888-8888-888888888888")), new SegmentRevision(1),
            Interval(0, 100_000), "Synthetic pending");
        active.Transcriber.Send(partial);
        await WaitUntilAsync(() => coordinator.Snapshot.State == SessionLifecycleState.RecoveryRequired, timeout.Token);
        Assert.Equal(fail ? EventErrorCategory.StorageUnavailable : EventErrorCategory.ProtocolConflict, coordinator.Snapshot.Error);
        Assert.True(effects.RecoverySnapshot.LastConfirmedVersionKnown);
        Assert.Equal(0, effects.RecoverySnapshot.LastConfirmedCommitVersion.Value);
        Assert.Empty(store.Entries);
        active.Transcriber.Complete();
    }

    [Fact]
    public async Task ProlongedWriteTriggersRecoveryAndCannotBeRetriedUntilItsOutcomeSettles()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var store = new Store { BlockFirstWrite = true, IgnoreWriteCancellation = true };
        var inner = new StoredEffects();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8, writeTimeout: TimeSpan.FromMilliseconds(100));
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        clock.AdvanceTo(100_000);
        FinalSegment inFlight = Final(active.Microphone, 63, 0, 100_000);
        active.Transcriber.Send(inFlight);
        await store.WriteEntered.Task.WaitAsync(timeout.Token);
        await WaitUntilAsync(() => coordinator.Snapshot.State == SessionLifecycleState.RecoveryRequired, timeout.Token);
        Assert.Equal(EventErrorCategory.StorageUnavailable, coordinator.Snapshot.Error);
        Assert.Contains(effects.RecoverySnapshot.Unsaved, item => item.Header.EventId == inFlight.Header.EventId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => effects.ReconcileAsync(timeout.Token));
        Assert.Empty(store.Entries);

        store.AllowWrite.TrySetResult();
        await WaitUntilAsync(() => store.Entries.Length == 1, timeout.Token);
        await effects.ReconcileAsync(timeout.Token);
        Assert.Single(store.Entries);
        Assert.Empty(effects.RecoverySnapshot.Unsaved);
        Assert.Equal(new TranscriptCommitVersion(1), effects.RecoverySnapshot.LastConfirmedCommitVersion);
        active.Transcriber.Complete();
    }

    [Fact]
    public async Task BrieflySlowStoreAppliesBoundedBackpressureAndCommitsEveryFinal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var store = new Store { BlockFirstWrite = true };
        var inner = new StoredEffects();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8,
            recoveryMaximumBytes: 4_096, recoveryMaximumItems: 3,
            recoveryReserveBytes: 1_024, recoveryReserveItems: 1);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        active.Transcriber.Send(Final(active.Microphone, 50, 0, 100_000));
        await store.WriteEntered.Task.WaitAsync(timeout.Token);
        active.Transcriber.Send(Final(active.Microphone, 51, 0, 100_000));
        active.Transcriber.Send(Final(active.Microphone, 52, 0, 100_000));
        await WaitUntilAsync(() => active.Transcriber.Emitted.Length >= 3, timeout.Token);
        await Task.Delay(100, timeout.Token);
        Assert.Equal(SessionLifecycleState.Listening, coordinator.Snapshot.State);
        Assert.False(effects.RecoverySnapshot.RecoveryRequired);
        Assert.InRange(effects.RecoverySnapshot.RetainedBytes, 0, 4_096);
        Assert.Empty(store.Entries);

        store.AllowWrite.TrySetResult();
        await WaitUntilAsync(() => store.Entries.Length == 3, timeout.Token);
        Assert.Equal(SessionLifecycleState.Listening, coordinator.Snapshot.State);
        Assert.False(effects.RecoverySnapshot.RecoveryRequired);
        Assert.False(effects.RecoverySnapshot.CoverageIncomplete);
        Assert.Equal(0, effects.RecoverySnapshot.LostItems);
        active.Transcriber.Complete();
        clock.AdvanceTo(100_000);
        await coordinator.EndAsync(timeout.Token);
    }

    [Fact]
    public async Task RecoveryFencesAnAlreadyQueuedFinalizationBeforeItCanCommit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory { IgnoreResponseCancellation = true };
        var store = new Store();
        var inner = new StoredEffects { BlockFinalization = true };
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        active.Transcriber.Complete();
        clock.AdvanceTo(100_000);
        Task ending = coordinator.EndAsync(timeout.Token);
        await inner.FinalizationEntered.Task.WaitAsync(timeout.Token);
        await coordinator.ReportPersistenceFailureAsync(timeout.Token);
        Assert.True(inner.RecoveryFenced);
        Assert.Equal(SessionLifecycleState.RecoveryRequired, coordinator.Snapshot.State);
        inner.AllowFinalization.TrySetResult();
        await ending.WaitAsync(timeout.Token);
        Assert.Null(inner.Finalized);
        Assert.Equal(SessionLifecycleState.RecoveryRequired, coordinator.Snapshot.State);
    }

    [Fact]
    public async Task FailedWriteImmediatelyFencesCaptureWhilePauseStopAndProviderRemainPending()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory { IgnoreResponseCancellation = true };
        var store = new FaultingStore(failAt: 2);
        var inner = new StoredEffects();
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; }, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        FinalSegment committed = Final(active.Microphone, 30, 0, 100_000);
        FinalSegment failed = Final(active.Microphone, 31, 0, 100_000);
        active.Transcriber.Send(committed);
        await WaitUntilAsync(() => store.Entries.Length == 1, timeout.Token);
        active.Transcriber.Send(failed);
        await store.FailureEntered.Task.WaitAsync(timeout.Token);

        active.Mic.BlockStop = true;
        clock.AdvanceTo(100_000);
        Task pause = coordinator.PauseAsync(timeout.Token);
        await active.Mic.StopEntered.Task.WaitAsync(timeout.Token);
        store.ReleaseFailure.TrySetResult();
        await WaitUntilAsync(() => coordinator.Snapshot.State == SessionLifecycleState.RecoveryRequired, timeout.Token);
        Assert.Equal(EventErrorCategory.StorageUnavailable, coordinator.Snapshot.Error);
        Assert.False(active.Gate.IsCapturing);
        Assert.False(pause.IsCompleted);
        Assert.False(active.Mic.Disposed);
        Assert.Single(store.Entries);

        active.Mic.AllowStop.TrySetResult();
        active.Transcriber.Complete();
        await pause.WaitAsync(timeout.Token);
        await WaitUntilAsync(() => active.Mic.Disposed && active.Remote.Disposed, timeout.Token);
        await WaitUntilAsync(() => effects.RecoverySnapshot.Unsaved.Any(item => item.Header.EventId == failed.Header.EventId), timeout.Token);
        await WaitUntilAsync(() => effects.RecoverySnapshot.ShutdownStatuses.Length == 2, timeout.Token);
        var recovery = effects.RecoverySnapshot;
        Assert.True(recovery.RecoveryRequired);
        Assert.True(recovery.LastConfirmedVersionKnown);
        Assert.Equal(new TranscriptCommitVersion(1), recovery.LastConfirmedCommitVersion);
        Assert.Contains(recovery.Unsaved, item => item.Header.EventId == failed.Header.EventId);
        Assert.Contains(recovery.ShutdownStatuses, item => item.Source == active.Microphone);
        Assert.Contains(recovery.ShutdownStatuses, item => item.Source == active.Playback);
        Assert.DoesNotContain(store.Entries, item => item.Write.Event.Header.EventId == failed.Header.EventId);
        while (updates.Reader.TryRead(out var update))
            Assert.False(update.Kind == TranscriptPipelineUpdateKind.Committed && update.Event.Header.EventId == failed.Header.EventId);
    }

    [Fact]
    public async Task AmbiguousCommittedWriteStaysUnsavedUntilReconciledByIdentity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var store = new FaultingStore(failAt: 1, commitBeforeFailure: true);
        var inner = new StoredEffects();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        FinalSegment ambiguous = Final(active.Microphone, 32, 0, 100_000);
        clock.AdvanceTo(100_000);
        active.Transcriber.Send(ambiguous);
        await store.FailureEntered.Task.WaitAsync(timeout.Token);
        store.ReleaseFailure.TrySetResult();
        await WaitUntilAsync(() => coordinator.Snapshot.State == SessionLifecycleState.RecoveryRequired, timeout.Token);
        await WaitUntilAsync(() => effects.RecoverySnapshot.Unsaved.Any(item => item.Header.EventId == ambiguous.Header.EventId), timeout.Token);
        Assert.Equal(new TranscriptCommitVersion(0), effects.RecoverySnapshot.LastConfirmedCommitVersion);
        Assert.Single(store.Entries);
        Assert.Equal(ambiguous.Header.EventId, store.Entries[0].Write.Event.Header.EventId);

        store.Restore();
        await effects.ReconcileAsync(timeout.Token);
        Assert.Empty(effects.RecoverySnapshot.Unsaved);
        Assert.True(effects.RecoverySnapshot.RecoveryRequired);
        Assert.Equal(new TranscriptCommitVersion(1), effects.RecoverySnapshot.LastConfirmedCommitVersion);
        Assert.Single(store.Entries);
        Assert.Equal(ambiguous.Header.EventId, store.LastReplayedIdentity);
        active.Transcriber.Complete();
    }

    [Fact]
    public async Task ReconciliationNeverCommitsAnUnsentQueuedFinal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory { IgnoreResponseCancellation = true };
        var store = new FaultingStore(failAt: 1);
        var inner = new StoredEffects();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        FinalSegment eligible = Final(active.Microphone, 35, 0, 100_000);
        FinalSegment unsent = Final(active.Microphone, 36, 100_000, 200_000);
        clock.AdvanceTo(100_000);
        active.Transcriber.Send(eligible);
        await store.FailureEntered.Task.WaitAsync(timeout.Token);
        active.Transcriber.Send(unsent);
        await WaitUntilAsync(() => active.Transcriber.Emitted.Length >= 2, timeout.Token);
        store.ReleaseFailure.TrySetResult();
        await WaitUntilAsync(() => coordinator.Snapshot.State == SessionLifecycleState.RecoveryRequired, timeout.Token);
        active.Transcriber.Complete();
        await WaitUntilAsync(() => active.Mic.Disposed && active.Remote.Disposed, timeout.Token);

        store.Restore();
        await effects.ReconcileAsync(timeout.Token);
        Assert.Contains(store.Entries, item => item.Write.Event.Header.EventId == eligible.Header.EventId);
        Assert.DoesNotContain(store.Entries, item => item.Write.Event.Header.EventId == unsent.Header.EventId);
    }

    [Fact]
    public async Task ReconciliationDoesNotCommitAConfirmedSendBeyondTheRecoveryCutoff()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var store = new FaultingStore(failAt: 1);
        var inner = new StoredEffects();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        FinalSegment beyondCutoff = Final(active.Microphone, 37, 0, 100_000);
        active.Transcriber.Send(beyondCutoff);
        await store.FailureEntered.Task.WaitAsync(timeout.Token);
        clock.AdvanceTo(50_000);
        store.ReleaseFailure.TrySetResult();
        await WaitUntilAsync(() => coordinator.Snapshot.State == SessionLifecycleState.RecoveryRequired, timeout.Token);
        await WaitUntilAsync(() => effects.RecoverySnapshot.Unsaved.Any(item => item.Header.EventId == beyondCutoff.Header.EventId), timeout.Token);
        store.Restore();

        await Assert.ThrowsAsync<InvalidOperationException>(() => effects.ReconcileAsync(timeout.Token));
        Assert.Empty(store.Entries);
        Assert.Contains(effects.RecoverySnapshot.Unsaved, item => item.Header.EventId == beyondCutoff.Header.EventId);
        Assert.Equal(new TranscriptCommitVersion(0), effects.RecoverySnapshot.LastConfirmedCommitVersion);
        active.Transcriber.Complete();
    }

    [Fact]
    public async Task OlderReplayReceiptDoesNotLowerLastConfirmedCommitAfterFailure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var store = new FaultingStore(failAt: 4);
        var inner = new StoredEffects();
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; }, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        clock.AdvanceTo(100_000);
        FinalSegment first = Final(active.Microphone, 60, 0, 100_000);
        FinalSegment second = Final(active.Microphone, 61, 0, 100_000);
        FinalSegment failed = Final(active.Microphone, 62, 0, 100_000);
        active.Transcriber.Send(first);
        active.Transcriber.Send(second);
        await WaitUntilAsync(() => store.Entries.Length == 2, timeout.Token);
        active.Transcriber.Send(first);
        TranscriptPipelineUpdate observed;
        do { observed = await updates.Reader.ReadAsync(timeout.Token); }
        while (observed.Kind != TranscriptPipelineUpdateKind.AlreadyCommitted);
        Assert.Equal(new TranscriptCommitVersion(1), observed.Receipt!.CommitVersion);
        active.Transcriber.Send(failed);
        await store.FailureEntered.Task.WaitAsync(timeout.Token);
        store.ReleaseFailure.TrySetResult();
        await WaitUntilAsync(() => coordinator.Snapshot.State == SessionLifecycleState.RecoveryRequired, timeout.Token);
        Assert.Equal(new TranscriptCommitVersion(2), effects.RecoverySnapshot.LastConfirmedCommitVersion);
        Assert.Contains(effects.RecoverySnapshot.Unsaved, item => item.Header.EventId == failed.Header.EventId);
        active.Transcriber.Complete();
    }

    [Fact]
    public async Task RecoveryReserveExhaustionIsBoundedAndReportsIncompleteCoverage()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory { IgnoreResponseCancellation = true };
        var store = new FaultingStore(failAt: 1);
        var inner = new StoredEffects();
        var notifications = new ConcurrentQueue<TranscriptRecoverySnapshot>();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8,
            recoveryMaximumBytes: 4_096, recoveryMaximumItems: 3,
            recoveryReserveBytes: 1_024, recoveryReserveItems: 1);
        effects.RecoveryChanged += notifications.Enqueue;
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        active.Remote.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 2, timeout.Token);
        clock.AdvanceTo(100_000);
        FinalSegment first = Final(active.Microphone, 40, 0, 100_000);
        active.Transcriber.Send(first);
        await store.FailureEntered.Task.WaitAsync(timeout.Token);
        for (int number = 41; number < 43; number++)
            active.Transcriber.Send(Final(active.Microphone, number, 0, 100_000));
        await WaitUntilAsync(() => active.Transcriber.Emitted.Length >= 3, timeout.Token);
        Task recoveryStop = coordinator.ReportPersistenceFailureAsync(timeout.Token);
        await WaitUntilAsync(() => coordinator.Snapshot.State == SessionLifecycleState.RecoveryRequired, timeout.Token);
        active.Transcriber.Send(Final(active.Playback, 43, 0, 100_000));
        await WaitUntilAsync(() => effects.RecoverySnapshot.LostItems > 0, timeout.Token);
        await WaitUntilAsync(() => notifications.Any(snapshot => snapshot.LostItems > 0), timeout.Token);
        store.ReleaseFailure.TrySetResult();
        active.Transcriber.Complete();
        await recoveryStop.WaitAsync(timeout.Token);
        await WaitUntilAsync(() => active.Mic.Disposed && active.Remote.Disposed, timeout.Token);
        await WaitUntilAsync(() => effects.RecoverySnapshot.CoverageIncomplete, timeout.Token);
        var recovery = effects.RecoverySnapshot;
        Assert.True(recovery.RecoveryRequired);
        Assert.True(recovery.CoverageIncomplete);
        Assert.True(recovery.LostItems > 0);
        Assert.InRange(recovery.RetainedBytes, 0, 4_096);
        Assert.InRange(recovery.Unsaved.Length, 0, 3);
        Assert.Empty(store.Entries);
    }

    private sealed class FaultingStore(int failAt, bool commitBeforeFailure = false) : ISessionStore
    {
        private readonly Store inner = new();
        private int attempts;
        private int restored;
        public TaskCompletionSource FailureEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFailure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public EventId? LastReplayedIdentity { get; private set; }
        public CommittedTranscriptEntry[] Entries => inner.Entries;
        public void SetSessionRegistered(bool value) => inner.SessionRegistered = value;
        public void Restore() => Interlocked.Exchange(ref restored, 1);

        public async Task<CommitReceipt> CommitTranscriptAsync(TranscriptWrite write, CancellationToken ct)
        {
            int attempt = Interlocked.Increment(ref attempts);
            if (Volatile.Read(ref restored) != 0)
            {
                LastReplayedIdentity = write.Event.Header.EventId;
                return await inner.CommitTranscriptAsync(write, ct);
            }
            if (attempt != failAt) return await inner.CommitTranscriptAsync(write, ct);
            if (commitBeforeFailure) _ = await inner.CommitTranscriptAsync(write, ct);
            FailureEntered.TrySetResult();
            await ReleaseFailure.Task;
            throw new IOException("Synthetic storage failure.");
        }

        public Task<SessionSnapshot> ReadSessionAsync(SessionId id, CancellationToken ct) =>
            inner.ReadSessionAsync(id, ct);

        public Task<SessionSnapshot?> ReadExistingSessionAsync(SessionId id, CancellationToken ct) =>
            inner.ReadExistingSessionAsync(id, ct);

        public Task<FinalizedSegmentLookup> LookupFinalizedSegmentAsync(SourceIdentity source, SegmentId segmentId, CancellationToken ct) =>
            inner.LookupFinalizedSegmentAsync(source, segmentId, ct);
    }

    private sealed class UnreadableStore : ISessionStore
    {
        public Task<CommitReceipt> CommitTranscriptAsync(TranscriptWrite write, CancellationToken ct) =>
            Task.FromException<CommitReceipt>(new IOException("Synthetic storage failure."));

        public Task<SessionSnapshot> ReadSessionAsync(SessionId id, CancellationToken ct) =>
            Task.FromException<SessionSnapshot>(new IOException("Synthetic storage failure."));

        public Task<SessionSnapshot?> ReadExistingSessionAsync(SessionId id, CancellationToken ct) =>
            Task.FromException<SessionSnapshot?>(new IOException("Synthetic storage failure."));

        public Task<FinalizedSegmentLookup> LookupFinalizedSegmentAsync(SourceIdentity source, SegmentId segmentId, CancellationToken ct) =>
            Task.FromException<FinalizedSegmentLookup>(new IOException("Synthetic storage failure."));
    }
}
