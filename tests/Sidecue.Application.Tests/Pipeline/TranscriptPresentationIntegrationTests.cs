using System.Collections.Immutable;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Sessions;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Pipeline;

public sealed partial class TranscriptCaptureLifecycleTests
{
    [Fact]
    public async Task StalledAndDetachedDisplayCatchesUpAfterTwoSourceWritesAndRecovery()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var detached = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var clock = new Clock();
        var factory = new CaptureFactory();
        var store = new FaultingStore(failAt: 6);
        var feed = new TranscriptPresentationFeed(Session, provisionalCapacity: 2);
        var microphoneFinal = Final(Source(1, 0), 201, 0, 100_000);
        _ = await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, microphoneFinal), timeout.Token);
        Assert.Null(feed.ConfirmedVersion);

        await using var effects = new TranscriptCaptureEffects(Session, new StoredEffects(), factory, store, feed, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));
        effects.AttachLifecycle(coordinator);
        await coordinator.StartAsync(timeout.Token);
        Assert.Equal(new TranscriptCommitVersion(1), feed.ConfirmedVersion);
        Batch run = Assert.Single(factory.Batches);
        var reader = new PresentationPageReader(() => store.Entries);
        var display = new TranscriptPresentationCursor(feed, reader);
        var limits = new TranscriptCutoffReadLimits(maxEntries: 1, maxEncodedBytes: 4096);
        var applied = new List<TranscriptEvent>();
        var displayBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDisplay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            run.Mic.Queue(0, 100_000);
            run.Remote.Queue(0, 100_000);
            await WaitUntilAsync(() => run.Transcriber.Sent.Length == 2, timeout.Token);
            clock.AdvanceTo(100_000);
            await display.CatchUpAsync(limits, Apply, timeout.Token);
            Assert.Same(microphoneFinal, Assert.Single(applied));

            FinalSegment playbackFinal = Final(run.Playback, 220, 0, 100_000);
            run.Transcriber.Send(playbackFinal);
            await WaitUntilAsync(() => feed.ConfirmedVersion?.Value == 2, timeout.Token);
            Task stalled = display.CatchUpAsync(limits, StallBeforeApply, detached.Token);
            await displayBlocked.Task.WaitAsync(timeout.Token);
            Assert.Equal(new TranscriptCommitVersion(1), display.LastApplied);

            var segment = new SegmentId(new Guid(202, 1, 0, new byte[8]));
            PartialSegment original = Partial(202, segment, 1);
            PartialSegment latest = Partial(203, segment, 2);
            run.Transcriber.Send(original);
            run.Transcriber.Send(latest);
            await WaitUntilAsync(() => feed.Read().Provisionals.Contains(latest), timeout.Token);
            Assert.Same(latest, Assert.Single(feed.Read().Provisionals));
            var retraction = new PartialSegmentRetraction(SpeechHeader(run.Microphone, 204), segment, latest.Revision);
            run.Transcriber.Send(retraction);
            await WaitUntilAsync(() => feed.Read().Provisionals.Contains(retraction), timeout.Token);
            run.Transcriber.Send(Partial(205, segment, 2));
            var healthy = SpeechStatus(run.Microphone, 206, TranscriptionStreamState.Live);
            run.Transcriber.Send(healthy);
            await WaitUntilAsync(() => feed.Read().SpeechStatuses.Contains(healthy), timeout.Token);
            Assert.Same(retraction, Assert.Single(feed.Read().Provisionals));

            var amendment = new FinalAmendment(SpeechHeader(run.Microphone, 207), microphoneFinal.SegmentId,
                new SegmentRevision(2), microphoneFinal.Revision, microphoneFinal.Intervals,
                TimingCertainty.Exact, "Synthetic amendment");
            run.Transcriber.Send(amendment);
            await WaitUntilAsync(() => feed.ConfirmedVersion?.Value == 3, timeout.Token);
            var gap = new TranscriptGap(SpeechHeader(run.Playback, 221), Interval(0, 100_000),
                GapReason.TransportDisconnected, TimingCertainty.Unknown);
            run.Transcriber.Send(gap);
            await WaitUntilAsync(() => feed.ConfirmedVersion?.Value == 4, timeout.Token);
            Assert.False(stalled.IsCompleted);
            await detached.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stalled.WaitAsync(timeout.Token));
            Assert.Equal(new TranscriptCommitVersion(1), display.LastApplied);

            FinalSegment detachedFinal = Final(run.Playback, 222, 0, 100_000);
            run.Transcriber.Send(detachedFinal);
            await WaitUntilAsync(() => feed.ConfirmedVersion?.Value == 5, timeout.Token);
            for (int i = 208; i <= 210; i++)
                run.Transcriber.Send(Partial(i, new SegmentId(new Guid(i, 1, 0, new byte[8])), 1));
            var degraded = SpeechStatus(run.Microphone, 211, TranscriptionStreamState.Degraded);
            run.Transcriber.Send(degraded);
            await WaitUntilAsync(() => feed.Read().SpeechStatuses.Contains(degraded), timeout.Token);
            var bounded = feed.Read();
            Assert.True(bounded.TransientStateIncomplete);
            Assert.Equal(2, bounded.Provisionals.Length);
            Assert.Equal(new long[] { 209, 210 }, bounded.Provisionals.Select(item => item.Header.Sequence.Value).Order());
            Assert.DoesNotContain(bounded.Provisionals, item => item is PartialSegment value && value.SegmentId == segment);

            FinalSegment failed = Final(run.Microphone, 212, 0, 100_000);
            run.Transcriber.Send(failed);
            await store.FailureEntered.Task.WaitAsync(timeout.Token);
            Assert.Equal(new TranscriptCommitVersion(5), feed.ConfirmedVersion);
            store.ReleaseFailure.TrySetResult();
            await WaitUntilAsync(() => feed.Read().Recovery is { RecoveryRequired: true } recovery &&
                recovery.Unsaved.Contains(failed), timeout.Token);

            var returned = new TranscriptPresentationCursor(feed, reader, display.LastApplied);
            reader.FailAfter = new TranscriptCommitVersion(2);
            await Assert.ThrowsAsync<IOException>(() => returned.CatchUpAsync(limits, Apply, timeout.Token));
            Assert.True(returned.CatchUpPending);
            Assert.Equal(new TranscriptCommitVersion(2), returned.LastApplied);
            await returned.CatchUpAsync(limits, Apply, timeout.Token);
            Assert.Equal(new TranscriptCommitVersion(5), returned.LastApplied);
            Assert.False(returned.CatchUpPending);
            Assert.Equal<TranscriptEvent>([microphoneFinal, playbackFinal, amendment, gap, detachedFinal], applied);
            Assert.Equal(5, store.Entries.Length);
            Assert.Contains(degraded, feed.Read().SpeechStatuses);
            var retained = Assert.IsType<TranscriptRecoverySnapshot>(feed.Read().Recovery);
            Assert.True(retained.RecoveryRequired);
            Assert.Same(failed, Assert.Single(retained.Unsaved));

            store.Restore();
            await effects.ReconcileAsync(timeout.Token);
            Assert.Equal(new TranscriptCommitVersion(6), feed.ConfirmedVersion);
            var reconciled = Assert.IsType<TranscriptRecoverySnapshot>(feed.Read().Recovery);
            Assert.True(reconciled.RecoveryRequired);
            Assert.Empty(reconciled.Unsaved);
            await returned.CatchUpAsync(limits, Apply, timeout.Token);
            Assert.Equal<TranscriptEvent>([microphoneFinal, playbackFinal, amendment, gap, detachedFinal, failed], applied);
        }
        finally
        {
            await detached.CancelAsync();
            store.ReleaseFailure.TrySetResult();
            run.Transcriber.Complete();
        }

        PartialSegment Partial(int identity, SegmentId id, int revision) =>
            new(SpeechHeader(run.Microphone, identity), id, new SegmentRevision(revision),
                Interval(0, 100_000), "Synthetic provisional");

        ValueTask Apply(CommittedTranscriptEntry entry, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            applied.Add(entry.Write.Event);
            return ValueTask.CompletedTask;
        }

        async ValueTask StallBeforeApply(CommittedTranscriptEntry entry, CancellationToken ct)
        {
            displayBlocked.TrySetResult();
            await releaseDisplay.Task.WaitAsync(ct);
            await Apply(entry, ct);
        }
    }

    private sealed class PresentationPageReader(Func<CommittedTranscriptEntry[]> readEntries) : ITranscriptPageReader
    {
        public TranscriptCommitVersion? FailAfter { get; set; }

        public Task<TranscriptJournalPage?> ReadPageAsync(SessionId session, TranscriptCommitVersion cutoff,
            TranscriptCommitVersion after, TranscriptCutoffReadLimits limits, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (FailAfter == after)
            {
                FailAfter = null;
                throw new IOException("Synthetic display page failure.");
            }
            var entries = readEntries().Where(entry => entry.CommitVersion.Value > after.Value &&
                entry.CommitVersion.Value <= cutoff.Value).Take(limits.MaxEntries).ToImmutableArray();
            return Task.FromResult<TranscriptJournalPage?>(new TranscriptJournalPage(session, cutoff, after, entries));
        }
    }
}
