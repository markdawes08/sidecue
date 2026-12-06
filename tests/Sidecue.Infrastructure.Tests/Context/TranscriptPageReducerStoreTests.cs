using Microsoft.Data.Sqlite;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Infrastructure.Tests.Transcripts;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Context;

public sealed class TranscriptPageReducerStoreTests
{
    private const string AppVersion = "0.1.0-page-reducer-test";
    private static readonly SessionId Session = new(Id(1));
    private static readonly SourceId Source = new(Id(2));
    private static readonly TimelineEpochId Timeline = new(Id(3));
    private static readonly SourceIdentity Capture = new(Session, Source, new StreamEpoch(0));

    [SqlCipherFact]
    public async Task HistoricalCutoffReducesEncryptedPagesWithoutChangingHistory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct);

        var before = new FinalSegment(Header(1), new SegmentId(Id(101)), new SegmentRevision(1),
            [Interval(11, 15)], TimingCertainty.Exact, "Synthetic old revision");
        var eligible = new FinalSegment(Header(2), new SegmentId(Id(102)), new SegmentRevision(1),
            [Interval(20, 30)], TimingCertainty.Exact, "Synthetic visible revision");
        var gap = new TranscriptGap(Header(3), Interval(5, 15), GapReason.TransportDisconnected, TimingCertainty.Estimated);
        var amendedAcrossClear = new FinalAmendment(Header(4), before.SegmentId, new SegmentRevision(2), before.Revision,
            [Interval(5, 12)], TimingCertainty.Exact, "Synthetic amended across clear");
        var laterAmendment = new FinalAmendment(Header(5), eligible.SegmentId, new SegmentRevision(2), eligible.Revision,
            eligible.Intervals, TimingCertainty.Exact, "Synthetic later amendment");
        foreach (TranscriptEvent item in new TranscriptEvent[] { before, eligible, gap, amendedAcrossClear, laterAmendment })
            await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, item), ct);

        // One entry per page forces the amendment and gap to cross page boundaries.
        var reducer = new TranscriptPageReducer(store, new TranscriptCutoffReadLimits(1, TranscriptCutoffReadLimits.MaximumEncodedBytes));
        var historical = await reducer.ReduceAsync(Session, new TranscriptCommitVersion(4), Position(10), ct);
        Assert.Equal(Session, historical.SessionId);
        Assert.Equal(4, historical.Cutoff.Value);
        Assert.Equal(Position(10), historical.ContextStart);
        Assert.Equal(1, historical.BoundaryOmissionCount);
        Assert.Equal(2, historical.LatestSegmentIdentities.Length);
        Assert.Contains(historical.LatestSegmentIdentities, item => item.Source == Capture && item.SegmentId == before.SegmentId);
        Assert.Contains(historical.LatestSegmentIdentities, item => item.Source == Capture && item.SegmentId == eligible.SegmentId);
        var selected = Assert.Single(historical.EligibleRevisions);
        Assert.Equal(2, selected.CommitVersion.Value);
        Assert.Equal("Synthetic visible revision", Assert.IsType<FinalSegment>(selected.Write.Event).Text);
        Assert.Equal(1, historical.GapCount);
        var clipped = Assert.Single(historical.Gaps);
        Assert.Equal(3, clipped.CommitVersion.Value);
        Assert.Equal(Capture, clipped.Source);
        Assert.Equal(10, clipped.Interval.Start.Offset.Value);
        Assert.Equal(15, clipped.Interval.End.Offset.Value);
        Assert.True(clipped.IsStartClipped);
        Assert.Equal(GapReason.TransportDisconnected, clipped.Reason);
        Assert.Equal(TimingCertainty.Estimated, clipped.Certainty);

        SessionSnapshot persisted = await store.ReadSessionAsync(Session, ct);
        Assert.Equal(5, persisted.CommitVersion.Value);
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, persisted.Entries.Select(entry => entry.CommitVersion.Value));
        Assert.Equal("Synthetic old revision", Assert.IsType<FinalSegment>(persisted.Entries[0].Write.Event).Text);
        Assert.Equal("Synthetic later amendment", Assert.IsType<FinalAmendment>(persisted.Entries[4].Write.Event).Text);
    }

    private static void Initialize(EncryptedTestDatabase database, CancellationToken ct)
    {
        using SqliteConnection connection = database.Store.CreateNewTranscriptStore(AppVersion, ct);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO sessions(id, state, started_utc, completeness)
            VALUES ($session, 'starting', 639313344000000000, 'unknown');
            INSERT INTO timeline_epochs(session_id, id, anchor_utc, clock_kind, clock_frequency)
            VALUES ($session, $timeline, 639313344000000000, 'stopwatch', 10000000);
            INSERT INTO audio_streams(session_id, source_id, stream_epoch, timeline_epoch_id, kind, started_offset)
            VALUES ($session, $source, 0, $timeline, 'mic', 0);
            """;
        command.Parameters.AddWithValue("$session", Session.Value.ToByteArray(bigEndian: true));
        command.Parameters.AddWithValue("$timeline", Timeline.Value.ToByteArray(bigEndian: true));
        command.Parameters.AddWithValue("$source", Source.Value.ToByteArray(bigEndian: true));
        command.ExecuteNonQuery();
    }

    private static TranscriptEventHeader Header(int index) =>
        new(ContractVersion.Current, Capture, new EventId(Id(200 + index)), new EventSequence(index));
    private static TimelineInterval Interval(long start, long end) => new(Position(start), Position(end));
    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
}
