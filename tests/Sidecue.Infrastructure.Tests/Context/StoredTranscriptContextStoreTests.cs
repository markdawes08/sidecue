using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Infrastructure.Tests.Transcripts;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Context;

public sealed class StoredTranscriptContextStoreTests
{
    private const string AppVersion = "0.1.0-stored-context-test";
    private static readonly SessionId Session = new(Id(1));
    private static readonly SourceId Source = new(Id(2));
    private static readonly TimelineEpochId Timeline = new(Id(3));
    private static readonly SourceIdentity Capture = new(Session, Source, new StreamEpoch(0));
    private static readonly AssistanceProfileId Profile = new(Id(4));
    private static readonly ProfileVersionId Original = new(Id(5));
    private static readonly ProfileVersionId Edited = new(Id(6));

    [SqlCipherFact]
    public async Task StoredAssemblyUsesPinnedProfileAndExactCutoffWithoutChangingHistory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        using (SqliteConnection connection = database.Store.CreateNewTranscriptStore(AppVersion, ct))
        using (SqliteCommand command = connection.CreateCommand())
        {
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

        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct);
        AssistanceProfileSettings originalSettings = Settings("Synthetic original profile", "synthetic-original");
        AssistanceProfileSettings editedSettings = Settings("Synthetic edited profile", "synthetic-edited");
        await store.SaveVersionAsync(Profile, Original, originalSettings, ct);
        await store.SelectProfileAsync(Profile, ct);
        await store.SaveVersionAsync(Profile, Edited, editedSettings, ct);
        Assert.Equal(Edited, (await store.ReadSelectedAsync(ct))!.Id);

        var beforeClear = Final(1, 101, 0, 5, "Synthetic before clear");
        var selected = Final(2, 102, 20, 30, "Synthetic original transcript");
        var gap = new TranscriptGap(Header(3), Interval(25, 35), GapReason.TransportDisconnected, TimingCertainty.Estimated);
        var amendment = new FinalAmendment(Header(4), selected.SegmentId, new SegmentRevision(2), selected.Revision,
            selected.Intervals, TimingCertainty.Exact, "Synthetic amended transcript");
        var later = Final(5, 103, 40, 45, "Synthetic later transcript");
        foreach (TranscriptEvent item in new TranscriptEvent[] { beforeClear, selected, gap, amendment, later })
            await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, item), ct);

        var counter = new SyntheticCounter();
        var assembler = new StoredTranscriptContextAssembler(store, store, counter);
        ContextSnapshot historical = await assembler.BuildAsync(Request(3, contextStart: 10), ct);
        Assert.Equal(3, historical.TranscriptVersion.Value);
        Assert.Equal(Original, historical.Request.ProfileVersionId);
        Assert.Equal(originalSettings.Live.Generation, historical.Generation);
        Assert.Equal("Synthetic original transcript", Assert.IsType<FinalSegment>(Assert.Single(historical.Transcript).FinalEvent).Text);
        Assert.Equal(2, historical.Transcript[0].CommitVersion.Value);
        Assert.Equal(1, historical.Omissions.Single(item => item.Reason == ContextOmissionReason.BeforeContextBoundary).Count);
        Assert.Equal(1, historical.Omissions.Single(item => item.Reason == ContextOmissionReason.TranscriptGap).Count);
        var gapEvidence = Assert.Single(historical.Gaps);
        Assert.Equal(Capture, gapEvidence.Source);
        Assert.Equal(GapReason.TransportDisconnected, gapEvidence.Reason);
        Assert.Equal(TimingCertainty.Estimated, gapEvidence.Certainty);

        ContextSnapshot latest = await assembler.BuildAsync(Request(5, contextStart: 10), ct);
        Assert.Equal(5, latest.TranscriptVersion.Value);
        Assert.Equal(originalSettings.Live.Generation, latest.Generation);
        Assert.Equal(new long[] { 4, 5 }, latest.Transcript.Select(item => item.CommitVersion.Value));
        Assert.Equal("Synthetic amended transcript", Assert.IsType<FinalAmendment>(latest.Transcript[0].FinalEvent).Text);
        Assert.Equal("Synthetic later transcript", Assert.IsType<FinalSegment>(latest.Transcript[1].FinalEvent).Text);
        Assert.All(counter.Behaviors, behavior => Assert.Equal("Synthetic original profile", behavior));
        Assert.NotEmpty(counter.Behaviors);

        SessionSnapshot persisted = await store.ReadSessionAsync(Session, ct);
        Assert.Equal(5, persisted.CommitVersion.Value);
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, persisted.Entries.Select(entry => entry.CommitVersion.Value));
        Assert.Equal("Synthetic original transcript", Assert.IsType<FinalSegment>(persisted.Entries[1].Write.Event).Text);
        Assert.Equal("Synthetic amended transcript", Assert.IsType<FinalAmendment>(persisted.Entries[3].Write.Event).Text);
        Assert.Equal(Original, historical.Request.ProfileVersionId);
        Assert.Equal("Synthetic original transcript", Assert.IsType<FinalSegment>(historical.Transcript[0].FinalEvent).Text);
    }

    [SqlCipherFact]
    public async Task CutoffReaderDistinguishesMissingEmptyHistoricalAndFutureAndUsesIndex()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using (SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct))
        {
            var missing = new SessionId(Id(80));
            Assert.Null(await store.ReadThroughAsync(missing, new TranscriptCommitVersion(0), TranscriptCutoffReadLimits.Default, ct));
            var empty = Assert.IsType<SessionSnapshot>(await store.ReadThroughAsync(Session, new TranscriptCommitVersion(0), TranscriptCutoffReadLimits.Default, ct));
            Assert.Equal(0, empty.CommitVersion.Value);
            Assert.Empty(empty.Entries);
            Assert.Null(await store.ReadThroughAsync(Session, new TranscriptCommitVersion(1), TranscriptCutoffReadLimits.Default, ct));

            await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, Final(1, 101, 1, 5, "Synthetic first")), ct);
            await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current,
                new TranscriptGap(Header(2), Interval(5, 7), GapReason.QueueOverflow, TimingCertainty.Estimated)), ct);
            await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, Final(3, 103, 8, 10, "Synthetic later")), ct);
            var first = Assert.IsType<SessionSnapshot>(await store.ReadThroughAsync(Session, new TranscriptCommitVersion(1), TranscriptCutoffReadLimits.Default, ct));
            Assert.Equal(1, first.CommitVersion.Value);
            Assert.Equal("Synthetic first", Assert.IsType<FinalSegment>(Assert.Single(first.Entries).Write.Event).Text);
            var latest = Assert.IsType<SessionSnapshot>(await store.ReadThroughAsync(Session, new TranscriptCommitVersion(3), TranscriptCutoffReadLimits.Default, ct));
            Assert.Equal(new long[] { 1, 2, 3 }, latest.Entries.Select(entry => entry.CommitVersion.Value));
            Assert.IsType<TranscriptGap>(latest.Entries[1].Write.Event);
            Assert.Null(await store.ReadThroughAsync(Session, new TranscriptCommitVersion(4), TranscriptCutoffReadLimits.Default, ct));
            Assert.Equal(3, (await store.ReadSessionAsync(Session, ct)).Entries.Length);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ReadThroughAsync(Session, new TranscriptCommitVersion(1), TranscriptCutoffReadLimits.Default, cancelled.Token));
        }
        using SqliteConnection connection = database.Store.OpenExistingTranscriptStore(AppVersion, ct);
        foreach (string sql in new[] { TranscriptJournal.ReadThroughSql, TranscriptJournal.ReadThroughSizesSql })
        {
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + sql;
            command.Parameters.AddWithValue("$session", Session.Value.ToByteArray(bigEndian: true));
            command.Parameters.AddWithValue("$cutoff", 1L);
            using SqliteDataReader reader = command.ExecuteReader();
            var steps = new List<string>();
            while (reader.Read()) steps.Add(reader.GetString(3));
            Assert.Contains(steps, step => step.Contains("SEARCH e", StringComparison.OrdinalIgnoreCase) &&
                step.Contains("INDEX", StringComparison.OrdinalIgnoreCase) &&
                step.Contains("session_id", StringComparison.OrdinalIgnoreCase) &&
                step.Contains("commit_version", StringComparison.OrdinalIgnoreCase));
        }
    }

    [SqlCipherFact]
    public async Task CutoffEntryLimitPreservesHistoryAndUnavailableCutoffs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        await SeedThreeEventsAsync(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct);
        var limits = new TranscriptCutoffReadLimits(2, TranscriptCutoffReadLimits.MaximumEncodedBytes);

        var exact = Assert.IsType<SessionSnapshot>(await store.ReadThroughAsync(Session, new TranscriptCommitVersion(2), limits, ct));
        Assert.Equal(new long[] { 1, 2 }, exact.Entries.Select(entry => entry.CommitVersion.Value));
        var error = await Assert.ThrowsAsync<TranscriptCutoffLimitExceededException>(() =>
            store.ReadThroughAsync(Session, new TranscriptCommitVersion(3), limits, ct));
        Assert.Equal(TranscriptCutoffLimitKind.EntryCount, error.Kind);
        Assert.Null(await store.ReadThroughAsync(new SessionId(Id(80)), new TranscriptCommitVersion(3), limits, ct));
        Assert.Null(await store.ReadThroughAsync(Session, new TranscriptCommitVersion(4), limits, ct));
        Assert.Equal(new long[] { 1, 2, 3 }, (await store.ReadSessionAsync(Session, ct)).Entries.Select(entry => entry.CommitVersion.Value));
    }

    [SqlCipherFact]
    public async Task CutoffByteLimitCountsUtf8AndEmbeddedNulExactly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        using (SqliteConnection connection = database.Store.OpenExistingTranscriptStore(AppVersion, ct))
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = "SELECT octet_length('A' || char(0) || char(8364));";
            Assert.Equal(5L, (long)command.ExecuteScalar()!);
        }
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct);
        await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, Final(1, 101, 1, 5, "A\0\u20ac")), ct);
        await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, Final(2, 102, 10, 15, new string('z', 256))), ct);

        // Four 16-byte identities, "final", "exact", "[[1,5]]", and five UTF-8 text bytes.
        const long bytes = 4 * 16 + 5 + 5 + 7 + 5;
        var exact = Assert.IsType<SessionSnapshot>(await store.ReadThroughAsync(Session, new TranscriptCommitVersion(1), new TranscriptCutoffReadLimits(1, bytes), ct));
        Assert.Equal("A\0\u20ac", Assert.IsType<FinalSegment>(Assert.Single(exact.Entries).Write.Event).Text);
        var error = await Assert.ThrowsAsync<TranscriptCutoffLimitExceededException>(() =>
            store.ReadThroughAsync(Session, new TranscriptCommitVersion(1), new TranscriptCutoffReadLimits(1, bytes - 1), ct));
        Assert.Equal(TranscriptCutoffLimitKind.EncodedBytes, error.Kind);
        SessionSnapshot persisted = await store.ReadSessionAsync(Session, ct);
        Assert.Equal(2, persisted.Entries.Length);
        Assert.Equal("A\0\u20ac", Assert.IsType<FinalSegment>(persisted.Entries[0].Write.Event).Text);
    }

    [SqlCipherFact]
    public async Task CutoffByteLimitIncludesTimingMetadata()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct);
        var intervals = Enumerable.Range(0, 32).Select(index => Interval(index * 2, index * 2 + 1)).ToArray();
        var segment = new FinalSegment(Header(1), new SegmentId(Id(101)), new SegmentRevision(1), intervals, TimingCertainty.Exact, "x");
        await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, segment), ct);

        var error = await Assert.ThrowsAsync<TranscriptCutoffLimitExceededException>(() =>
            store.ReadThroughAsync(Session, new TranscriptCommitVersion(1), new TranscriptCutoffReadLimits(1, 128), ct));
        Assert.Equal(TranscriptCutoffLimitKind.EncodedBytes, error.Kind);
        var restored = Assert.IsType<SessionSnapshot>(await store.ReadThroughAsync(Session, new TranscriptCommitVersion(1), TranscriptCutoffReadLimits.Default, ct));
        Assert.Equal(32, Assert.IsType<FinalSegment>(Assert.Single(restored.Entries).Write.Event).Intervals.Length);
    }

    [SqlCipherFact]
    public async Task OversizedMalformedPayloadFailsCapacityBeforeDecoding()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using (SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct))
            await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, Final(1, 101, 1, 5, "synthetic")), ct);
        using (SqliteConnection connection = database.Store.OpenExistingTranscriptStore(AppVersion, ct))
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE transcript_segment_revisions SET text = CAST(x'80' AS TEXT), speaker_key = $speaker WHERE event_id = $event;";
            command.Parameters.AddWithValue("$speaker", new string('s', 512));
            command.Parameters.AddWithValue("$event", Id(201).ToByteArray(bigEndian: true));
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await using SqliteSessionStore reopened = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct);
        var error = await Assert.ThrowsAsync<TranscriptCutoffLimitExceededException>(() =>
            reopened.ReadThroughAsync(Session, new TranscriptCommitVersion(1), new TranscriptCutoffReadLimits(1, 128), ct));
        Assert.Equal(TranscriptCutoffLimitKind.EncodedBytes, error.Kind);
        await Assert.ThrowsAsync<EncryptedDatabaseException>(() =>
            reopened.ReadThroughAsync(Session, new TranscriptCommitVersion(1), TranscriptCutoffReadLimits.Default, ct));
    }

    [SqlCipherFact]
    public async Task CutoffReaderRejectsWrongCounterEvenBeforeCutoff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        await SeedThreeEventsAsync(database, ct);
        using (SqliteConnection connection = database.Store.OpenExistingTranscriptStore(AppVersion, ct))
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE sessions SET transcript_version = 4 WHERE id = $session;";
            command.Parameters.AddWithValue("$session", Session.Value.ToByteArray(bigEndian: true));
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await using SqliteSessionStore reopened = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct);
        await Assert.ThrowsAsync<EncryptedDatabaseException>(() => reopened.ReadThroughAsync(Session, new TranscriptCommitVersion(1), TranscriptCutoffReadLimits.Default, ct));
    }

    [SqlCipherFact]
    public async Task CutoffReaderRejectsMissingMiddleEvenBeforeCutoff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        await SeedThreeEventsAsync(database, ct);
        using (SqliteConnection connection = database.Store.OpenExistingTranscriptStore(AppVersion, ct))
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA foreign_keys=OFF; DELETE FROM transcript_events WHERE session_id = $session AND commit_version = 2;";
            command.Parameters.AddWithValue("$session", Session.Value.ToByteArray(bigEndian: true));
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await using SqliteSessionStore reopened = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct);
        await Assert.ThrowsAsync<EncryptedDatabaseException>(() => reopened.ReadThroughAsync(Session, new TranscriptCommitVersion(1), TranscriptCutoffReadLimits.Default, ct));
    }

    private static async Task SeedThreeEventsAsync(EncryptedTestDatabase database, CancellationToken ct)
    {
        Initialize(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct);
        await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, Final(1, 101, 1, 5, "Synthetic first")), ct);
        await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current,
            new TranscriptGap(Header(2), Interval(5, 7), GapReason.QueueOverflow, TimingCertainty.Estimated)), ct);
        await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, Final(3, 103, 8, 10, "Synthetic later")), ct);
    }

    [SqlCipherFact]
    public async Task HistoricalPrefixDoesNotDecodeMalformedLaterPayload()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using (SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct))
        {
            await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, Final(1, 101, 1, 5, "Synthetic first")), ct);
            await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, Final(2, 102, 5, 10, "Synthetic later")), ct);
        }
        using (SqliteConnection connection = database.Store.OpenExistingTranscriptStore(AppVersion, ct))
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE transcript_segment_revisions SET text = CAST(x'80' AS TEXT) WHERE event_id = $event;";
            command.Parameters.AddWithValue("$event", Id(202).ToByteArray(bigEndian: true));
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await using SqliteSessionStore reopened = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct);
        var first = Assert.IsType<SessionSnapshot>(await reopened.ReadThroughAsync(Session, new TranscriptCommitVersion(1), TranscriptCutoffReadLimits.Default, ct));
        Assert.Equal("Synthetic first", Assert.IsType<FinalSegment>(Assert.Single(first.Entries).Write.Event).Text);
        await Assert.ThrowsAsync<EncryptedDatabaseException>(() => reopened.ReadThroughAsync(Session, new TranscriptCommitVersion(2), TranscriptCutoffReadLimits.Default, ct));
        await Assert.ThrowsAsync<EncryptedDatabaseException>(() => reopened.ReadSessionAsync(Session, ct));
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

    private sealed class SyntheticCounter : ITranscriptContextTokenCounter
    {
        public ConcurrentQueue<string> Behaviors { get; } = new();

        public int CountInputTokens(AssistRequest request, AssistanceProfileVersion profile, GenerationConfiguration generation,
            IReadOnlyList<TranscriptContextEntry> transcript, PartialSegment? provisional, IReadOnlyList<ContextOmission> omissions,
            IReadOnlyList<ContextGapEvidence> gaps)
        {
            Behaviors.Enqueue(profile.Settings.Behavior);
            return 10 + transcript.Count * 10 + omissions.Count * 2 + gaps.Count * 2;
        }
    }
}
