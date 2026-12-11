using System.Collections.Immutable;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Pipeline;

public sealed class TranscriptPresentationCursorTests
{
    [Fact]
    public async Task FailedApplicationResumesAfterTheLastAppliedEntryAtTheOriginalCutoff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var session = new SessionId(new Guid("11111111-1111-1111-1111-111111111111"));
        var source = new SourceIdentity(session, new SourceId(new Guid("22222222-2222-2222-2222-222222222222")),
            new StreamEpoch(0));
        var timeline = new TimelineEpochId(new Guid("33333333-3333-3333-3333-333333333333"));
        var interval = new TimelineInterval(new TimelinePosition(timeline, new SessionOffset(0)),
            new TimelinePosition(timeline, new SessionOffset(100_000)));
        ImmutableArray<CommittedTranscriptEntry> entries = [Gap(1), Gap(2), Gap(3)];
        var feed = new TranscriptPresentationFeed(session);
        feed.Initialize(new SessionSnapshot(ContractVersion.Current, session, new TranscriptCommitVersion(2),
            entries.Slice(0, 2)));
        var reader = new JournalReader(entries);
        var cursor = new TranscriptPresentationCursor(feed, reader);
        var limits = new TranscriptCutoffReadLimits(2, 4_096);
        var applied = new List<long>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => cursor.CatchUpAsync(limits, (entry, token) =>
        {
            if (entry.CommitVersion.Value == 2) throw new InvalidOperationException("Synthetic display failure.");
            return Apply(entry, token);
        }, ct));
        Assert.Equal(1, cursor.LastApplied.Value);
        Assert.True(cursor.CatchUpPending);

        TranscriptEvent later = entries[2].Write.Event;
        feed.Confirm(later, new CommitReceipt(ContractVersion.Current, source, later.Header.EventId,
            entries[2].CommitVersion, TranscriptCommitDisposition.Applied));

        await cursor.CatchUpAsync(limits, Apply, ct);
        Assert.Equal(2, cursor.LastApplied.Value);
        Assert.True(cursor.CatchUpPending);
        Assert.Equal<long>([1, 2], applied);

        await cursor.CatchUpAsync(limits, Apply, ct);
        Assert.False(cursor.CatchUpPending);
        Assert.Equal<long>([1, 2, 3], applied);
        Assert.Equal<(long, long)>([(0, 2), (1, 2), (2, 3)], reader.Reads);

        ValueTask Apply(CommittedTranscriptEntry entry, CancellationToken _)
        {
            applied.Add(entry.CommitVersion.Value);
            return ValueTask.CompletedTask;
        }

        CommittedTranscriptEntry Gap(int version)
        {
            var header = new TranscriptEventHeader(ContractVersion.Current, source,
                new EventId(new Guid(version, 0, 0, new byte[8])), new EventSequence(version));
            var gap = new TranscriptGap(header, interval, GapReason.TransportDisconnected, TimingCertainty.Unknown);
            return new CommittedTranscriptEntry(new TranscriptCommitVersion(version),
                new TranscriptWrite(ContractVersion.Current, gap));
        }
    }

    private sealed class JournalReader(ImmutableArray<CommittedTranscriptEntry> entries) : ITranscriptPageReader
    {
        public List<(long After, long Cutoff)> Reads { get; } = [];

        public Task<TranscriptJournalPage?> ReadPageAsync(SessionId session, TranscriptCommitVersion cutoff,
            TranscriptCommitVersion after, TranscriptCutoffReadLimits limits, CancellationToken cancellationToken)
        {
            Reads.Add((after.Value, cutoff.Value));
            int start = checked((int)after.Value);
            int count = checked((int)Math.Min(cutoff.Value - after.Value, limits.MaxEntries));
            return Task.FromResult<TranscriptJournalPage?>(new TranscriptJournalPage(session, cutoff, after,
                entries.Slice(start, count)));
        }
    }
}
