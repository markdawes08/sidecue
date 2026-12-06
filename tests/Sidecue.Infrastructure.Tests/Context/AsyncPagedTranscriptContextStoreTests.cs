using Microsoft.Data.Sqlite;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Infrastructure.Tests.Transcripts;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Context;

public sealed class AsyncPagedTranscriptContextStoreTests
{
    private const string AppVersion = "0.1.0-async-paged-context-test";
    private static readonly SessionId Session = new(Id(1));
    private static readonly SourceId Source = new(Id(2));
    private static readonly TimelineEpochId Timeline = new(Id(3));
    private static readonly SourceIdentity Capture = new(Session, Source, new StreamEpoch(0));
    private static readonly AssistanceProfileId Profile = new(Id(4));
    private static readonly ProfileVersionId Original = new(Id(5));
    private static readonly ProfileVersionId Edited = new(Id(6));

    [SqlCipherFact]
    public async Task AsyncPagedFittingCountsHistoricalContextAndLeavesHistoryUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct);
        AssistanceProfileSettings originalSettings = Settings("Synthetic original profile", "synthetic-original");
        await store.SaveVersionAsync(Profile, Original, originalSettings, ct);
        await store.SelectProfileAsync(Profile, ct);
        await store.SaveVersionAsync(Profile, Edited, Settings("Synthetic edited profile", "synthetic-edited"), ct);
        Assert.Equal(Edited, (await store.ReadSelectedAsync(ct))!.Id);

        var before = Final(1, 101, 11, 15, "Synthetic old revision");
        var eligible = Final(2, 102, 20, 30, "Synthetic visible revision");
        var gap = new TranscriptGap(Header(3), Interval(5, 15), GapReason.TransportDisconnected, TimingCertainty.Estimated);
        var crossing = new FinalAmendment(Header(4), before.SegmentId, new SegmentRevision(2), before.Revision,
            [Interval(5, 12)], TimingCertainty.Exact, "Synthetic amended across clear");
        var later = new FinalAmendment(Header(5), eligible.SegmentId, new SegmentRevision(2), eligible.Revision,
            eligible.Intervals, TimingCertainty.Exact, "Synthetic later amendment");
        foreach (TranscriptEvent item in new TranscriptEvent[] { before, eligible, gap, crossing, later })
            await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, item), ct);

        // Force multiple page reads and verify the read lease is gone before counting.
        var reducer = new TranscriptPageReducer(store, new TranscriptCutoffReadLimits(1, TranscriptCutoffReadLimits.MaximumEncodedBytes));
        var counter = new SyntheticCounter(store);
        var assembler = new AsyncPagedTranscriptContextAssembler(reducer, store, counter);
        AssistRequest request = Request(4, 10);
        ContextFitResult result = await assembler.BuildAsync(request, ct);
        Assert.Equal(ContextFitOutcome.Fitted, result.Outcome);
        ContextSnapshot historical = Assert.IsType<ContextSnapshot>(result.Snapshot);
        Assert.Same(Assert.Single(counter.Seen), historical);
        Assert.Equal(Original, Assert.Single(counter.Profiles).Id);
        Assert.Equal("Synthetic original profile", counter.Profiles.Single().Settings.Behavior);
        Assert.Equal(4, historical.TranscriptVersion.Value);
        Assert.Equal(Original, historical.Request.ProfileVersionId);
        Assert.Equal(originalSettings.Live.Generation, historical.Generation);
        var chosen = Assert.Single(historical.Transcript);
        Assert.Equal(2, chosen.CommitVersion.Value);
        Assert.Equal("Synthetic visible revision", Assert.IsType<FinalSegment>(chosen.FinalEvent).Text);
        Assert.Equal(1, historical.Omissions.Single(item => item.Reason == ContextOmissionReason.BeforeContextBoundary).Count);
        Assert.Equal(1, historical.Omissions.Single(item => item.Reason == ContextOmissionReason.TranscriptGap).Count);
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

    private static AssistanceProfileSettings Settings(string behavior, string model)
    {
        var generation = new GenerationConfiguration(new ProviderConfigurationReference("synthetic", "fixture-1"), model, "capability-1");
        var mode = new AssistanceModelSettings(generation, new TokenBudget(100, 20), contextLimit: 120, outputLimit: 20);
        return new AssistanceProfileSettings(behavior, "", "", null, mode, mode);
    }

    private static AssistRequest Request(long cutoff, long contextStart) => new(ContractVersion.Current,
        new AnswerFence(Session, new ContextEpoch(0), new RequestId(Id(7))), AssistAction.AnswerQuestion, Original,
        new TranscriptCommitVersion(cutoff), Position(contextStart), AssistOutputProfile.Concise,
        new TokenBudget(100, 20), "en", "Synthetic question");
    private static FinalSegment Final(int eventId, int segment, long start, long end, string text) =>
        new(Header(eventId), new SegmentId(Id(segment)), new SegmentRevision(1), [Interval(start, end)], TimingCertainty.Exact, text);
    private static TranscriptEventHeader Header(int id) => new(ContractVersion.Current, Capture, new EventId(Id(200 + id)), new EventSequence(id));
    private static TimelineInterval Interval(long start, long end) => new(Position(start), Position(end));
    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    private sealed class SyntheticCounter(SqliteSessionStore store) : IAsyncTranscriptContextTokenCounter
    {
        public List<ContextSnapshot> Seen { get; } = [];
        public List<AssistanceProfileVersion> Profiles { get; } = [];

        public async Task<int> CountInputTokensAsync(ContextSnapshot snapshot, AssistanceProfileVersion profile,
            CancellationToken cancellationToken)
        {
            // The store admits only one view; a new one proves the reducer disposed its view
            // before calling the synthetic counter. No network call is made.
            await using ITranscriptReadSnapshot? probe = await store.OpenTranscriptSnapshotAsync(Session,
                snapshot.TranscriptVersion, TimeSpan.FromSeconds(10), cancellationToken);
            Assert.NotNull(probe);
            Seen.Add(snapshot);
            Profiles.Add(profile);
            return 10 + snapshot.Transcript.Length * 10 + snapshot.Omissions.Length * 2 + snapshot.Gaps.Length * 2;
        }
    }
}
