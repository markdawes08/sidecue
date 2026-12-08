using Sidecue.Application.Sessions;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Pipeline;

public sealed partial class TranscriptCaptureLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureRequiresARegisteredSessionEvenWithNoTranscript(bool registered)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var factory = new CaptureFactory();
        var store = new Store { SessionRegistered = registered };
        await using var effects = new TranscriptCaptureEffects(Session, new StoredEffects(), factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, new Clock(), effects, TimeSpan.FromSeconds(2));

        await coordinator.StartAsync(timeout.Token);

        if (registered)
        {
            Batch run = Assert.Single(factory.Batches);
            Assert.True(run.Gate.IsCapturing);
            Assert.Equal(SessionLifecycleState.Listening, coordinator.Snapshot.State);
            Assert.True(effects.RecoverySnapshot.LastConfirmedVersionKnown);
            Assert.Equal(new TranscriptCommitVersion(0), effects.RecoverySnapshot.LastConfirmedCommitVersion);
            run.Transcriber.Complete();
            await coordinator.EndAsync(timeout.Token);
        }
        else
        {
            Assert.Empty(factory.Batches);
            Assert.Equal(SessionLifecycleState.RecoveryRequired, coordinator.Snapshot.State);
            Assert.Equal(EventErrorCategory.StorageUnavailable, coordinator.Snapshot.Error);
            Assert.False(effects.RecoverySnapshot.LastConfirmedVersionKnown);
        }
    }

    [Fact]
    public async Task ReconciliationKeepsRetainedTextUnsavedUntilTheSessionCanBeRead()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var store = new FaultingStore(failAt: 1);
        await using var effects = new TranscriptCaptureEffects(Session, new StoredEffects(), factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        await coordinator.StartAsync(timeout.Token);

        Batch run = Assert.Single(factory.Batches);
        run.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => run.Transcriber.Sent.Length == 1, timeout.Token);
        clock.AdvanceTo(100_000);
        FinalSegment retained = Final(run.Microphone, 151, 0, 100_000);
        run.Transcriber.Send(retained);
        await store.FailureEntered.Task.WaitAsync(timeout.Token);
        store.ReleaseFailure.SetResult();
        await WaitUntilAsync(() => coordinator.Snapshot.State == SessionLifecycleState.RecoveryRequired, timeout.Token);
        run.Transcriber.Complete();
        await WaitUntilAsync(() => run.Mic.Disposed && run.Remote.Disposed, timeout.Token);
        Assert.Same(retained, Assert.Single(effects.RecoverySnapshot.Unsaved));

        store.SetSessionRegistered(false);
        store.Restore();
        await Assert.ThrowsAsync<InvalidOperationException>(() => effects.ReconcileAsync(timeout.Token));
        Assert.Null(store.LastReplayedIdentity);
        Assert.Empty(store.Entries);
        Assert.Same(retained, Assert.Single(effects.RecoverySnapshot.Unsaved));
        Assert.Equal(new TranscriptCommitVersion(0), effects.RecoverySnapshot.LastConfirmedCommitVersion);

        store.SetSessionRegistered(true);
        await effects.ReconcileAsync(timeout.Token);
        Assert.Equal(retained.Header.EventId, store.LastReplayedIdentity);
        Assert.Same(retained, Assert.Single(store.Entries).Write.Event);
        Assert.Empty(effects.RecoverySnapshot.Unsaved);
        Assert.Equal(new TranscriptCommitVersion(1), effects.RecoverySnapshot.LastConfirmedCommitVersion);
    }
}
