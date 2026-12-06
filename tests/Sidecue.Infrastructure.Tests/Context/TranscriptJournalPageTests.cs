using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Sidecue.Application.Abstractions;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Infrastructure.Tests.Transcripts;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Context;

public sealed class TranscriptJournalPageTests
{
    private const string AppVersion = "0.1.0-journal-page-test";
    private static readonly SessionId Session = new(Id(1));
    private static readonly SourceId Source = new(Id(2));
    private static readonly TimelineEpochId Timeline = new(Id(3));
    private static readonly SourceIdentity Capture = new(Session, Source, new StreamEpoch(0));

    [SqlCipherFact]
    public async Task PagesRespectCutoffAndCursorWhileLaterEntriesAreAppended()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct);
        var limits = new TranscriptCutoffReadLimits(2, TranscriptCutoffReadLimits.MaximumEncodedBytes);
        Assert.Null(await Read(store, new SessionId(Id(80)), 0, 0, limits, ct));
        var empty = Assert.IsType<TranscriptJournalPage>(await Read(store, Session, 0, 0, limits, ct));
        Assert.Empty(empty.Entries);
        Assert.Equal(0, empty.NextAfter.Value);
        Assert.False(empty.HasMore);
        Assert.Null(await Read(store, Session, 1, 0, limits, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Read(store, Session, 0, 1, limits, ct));

        for (int i = 1; i <= 3; i++) await Commit(store, i, ct);
        var first = Assert.IsType<TranscriptJournalPage>(await Read(store, Session, 3, 0, limits, ct));
        Assert.Equal(Session, first.SessionId);
        Assert.Equal(3, first.Cutoff.Value);
        Assert.Equal(0, first.After.Value);
        Assert.Equal(new long[] { 1, 2 }, first.Entries.Select(entry => entry.CommitVersion.Value));
        Assert.Equal(2, first.NextAfter.Value);
        Assert.True(first.HasMore);
        Assert.Throws<ArgumentException>(() => new TranscriptJournalPage(Session, new TranscriptCommitVersion(3),
            new TranscriptCommitVersion(0), ImmutableArray<CommittedTranscriptEntry>.Empty));
        Assert.Throws<ArgumentException>(() => new TranscriptJournalPage(Session, new TranscriptCommitVersion(3),
            new TranscriptCommitVersion(1), first.Entries));
        Assert.Throws<ArgumentException>(() => new TranscriptJournalPage(new SessionId(Id(80)), new TranscriptCommitVersion(3),
            new TranscriptCommitVersion(0), first.Entries));
        Assert.DoesNotContain("A\0\u20ac", first.ToString(), StringComparison.Ordinal);
        await Commit(store, 4, ct);
        var second = Assert.IsType<TranscriptJournalPage>(await Read(store, Session, 3, 2, limits, ct));
        Assert.Equal(new long[] { 3 }, second.Entries.Select(entry => entry.CommitVersion.Value));
        Assert.Equal(3, second.NextAfter.Value);
        Assert.False(second.HasMore);
        var end = Assert.IsType<TranscriptJournalPage>(await Read(store, Session, 3, 3, limits, ct));
        Assert.Empty(end.Entries);
        Assert.Equal(3, end.NextAfter.Value);
        Assert.False(end.HasMore);
        Assert.Null(await Read(store, Session, 5, 0, limits, ct));
        Assert.Equal(new long[] { 1, 2, 3, 4 }, (await store.ReadSessionAsync(Session, ct)).Entries.Select(entry => entry.CommitVersion.Value));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(store, Session, 3, 0, limits, cancelled.Token));

        using SqliteConnection connection = database.Store.OpenExistingTranscriptStore(AppVersion, ct);
        foreach (string sql in new[] { TranscriptJournal.ReadPageSizesSql, TranscriptJournal.ReadPageSql })
        {
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + sql;
            command.Parameters.AddWithValue("$session", Session.Value.ToByteArray(bigEndian: true));
            command.Parameters.AddWithValue("$after", 1L);
            command.Parameters.AddWithValue("$cutoff", 3L);
            command.Parameters.AddWithValue("$end", 3L);
            command.Parameters.AddWithValue("$limit", 2);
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
    public async Task EncodedByteBudgetEndsPageBeforeNextRecordAndAcceptsExactBoundary()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct);
        await Commit(store, 1, ct);
        await Commit(store, 2, ct);
        // Four 16-byte identities, "final", "exact", "[[1,5]]", and five UTF-8 bytes.
        const long encoded = 4 * 16 + 5 + 5 + 7 + 5;
        var exact = new TranscriptCutoffReadLimits(2, 2 * encoded);
        var all = Assert.IsType<TranscriptJournalPage>(await Read(store, Session, 2, 0, exact, ct));
        Assert.Equal(new long[] { 1, 2 }, all.Entries.Select(entry => entry.CommitVersion.Value));
        Assert.Equal("A\0\u20ac", Assert.IsType<FinalSegment>(all.Entries[0].Write.Event).Text);
        var oneShort = new TranscriptCutoffReadLimits(2, 2 * encoded - 1);
        var first = Assert.IsType<TranscriptJournalPage>(await Read(store, Session, 2, 0, oneShort, ct));
        Assert.Single(first.Entries);
        Assert.True(first.HasMore);
        var second = Assert.IsType<TranscriptJournalPage>(await Read(store, Session, 2, first.NextAfter.Value, oneShort, ct));
        Assert.Equal(2, Assert.Single(second.Entries).CommitVersion.Value);
        Assert.False(second.HasMore);
        var tooSmall = new TranscriptCutoffReadLimits(2, encoded - 1);
        var error = await Assert.ThrowsAsync<TranscriptCutoffLimitExceededException>(() => Read(store, Session, 2, 0, tooSmall, ct));
        Assert.Equal(TranscriptCutoffLimitKind.EncodedBytes, error.Kind);
        Assert.Equal(2, (await store.ReadSessionAsync(Session, ct)).Entries.Length);
    }

    [SqlCipherFact]
    public async Task OversizedMalformedNextRecordIsNotDecodedAndCannotBeSkipped()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using (SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct))
        {
            await Commit(store, 1, ct);
            await Commit(store, 2, ct);
        }
        using (SqliteConnection connection = database.Store.OpenExistingTranscriptStore(AppVersion, ct))
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE transcript_segment_revisions SET text = CAST(x'80' AS TEXT), speaker_key = $speaker WHERE event_id = $event;";
            command.Parameters.AddWithValue("$speaker", new string('s', 512));
            command.Parameters.AddWithValue("$event", Id(202).ToByteArray(bigEndian: true));
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await using SqliteSessionStore reopened = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct);
        var limits = new TranscriptCutoffReadLimits(2, 128);
        var first = Assert.IsType<TranscriptJournalPage>(await Read(reopened, Session, 2, 0, limits, ct));
        Assert.Equal(1, Assert.Single(first.Entries).CommitVersion.Value);
        Assert.True(first.HasMore);
        var error = await Assert.ThrowsAsync<TranscriptCutoffLimitExceededException>(() => Read(reopened, Session, 2, first.NextAfter.Value, limits, ct));
        Assert.Equal(TranscriptCutoffLimitKind.EncodedBytes, error.Kind);
        await Assert.ThrowsAsync<EncryptedDatabaseException>(() => Read(reopened, Session, 2, 1, TranscriptCutoffReadLimits.Default, ct));
    }

    [SqlCipherFact]
    public async Task StructuralCorruptionIsRejectedEvenOutsideRequestedPage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using (SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct))
            for (int i = 1; i <= 3; i++) await Commit(store, i, ct);
        using (SqliteConnection connection = database.Store.OpenExistingTranscriptStore(AppVersion, ct))
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA foreign_keys=OFF; DELETE FROM transcript_events WHERE session_id = $session AND commit_version = 2;";
            command.Parameters.AddWithValue("$session", Session.Value.ToByteArray(bigEndian: true));
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await using SqliteSessionStore reopened = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct);
        await Assert.ThrowsAsync<EncryptedDatabaseException>(() => Read(reopened, Session, 1, 0, TranscriptCutoffReadLimits.Default, ct));
    }

    private static Task<TranscriptJournalPage?> Read(SqliteSessionStore store, SessionId session, long cutoff,
        long after, TranscriptCutoffReadLimits limits, CancellationToken ct) => store.ReadPageAsync(session,
            new TranscriptCommitVersion(cutoff), new TranscriptCommitVersion(after), limits, ct);

    private static async Task Commit(SqliteSessionStore store, int number, CancellationToken ct)
    {
        var header = new TranscriptEventHeader(ContractVersion.Current, Capture, new EventId(Id(200 + number)), new EventSequence(number));
        var start = new TimelinePosition(Timeline, new SessionOffset(1));
        var end = new TimelinePosition(Timeline, new SessionOffset(5));
        var item = new FinalSegment(header, new SegmentId(Id(100 + number)), new SegmentRevision(1),
            [new TimelineInterval(start, end)], TimingCertainty.Exact, "A\0\u20ac");
        await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, item), ct);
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

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
}
