using Microsoft.Data.Sqlite;
using Sidecue.Application.Abstractions;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Infrastructure.Tests.Transcripts;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Context;

public sealed class TranscriptSnapshotTests
{
    private const string AppVersion = "0.1.0-snapshot-test";
    private static readonly SessionId Session = new(Id(1));
    private static readonly SourceId Source = new(Id(2));
    private static readonly TimelineEpochId Timeline = new(Id(3));
    private static readonly SourceIdentity Capture = new(Session, Source, new StreamEpoch(0));

    [SqlCipherFact]
    public async Task SnapshotKeepsOriginalPagesWhileWriterAndOtherConnectionChangeDatabase()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct);
        await Commit(store, 1, ct);
        await Commit(store, 2, ct);
        Assert.Null(await store.OpenTranscriptSnapshotAsync(new SessionId(Id(90)), new TranscriptCommitVersion(0), TimeSpan.FromSeconds(10), ct));
        Assert.Null(await store.OpenTranscriptSnapshotAsync(Session, new TranscriptCommitVersion(3), TimeSpan.FromSeconds(10), ct));
        await using var snapshot = Assert.IsAssignableFrom<ITranscriptReadSnapshot>(await store.OpenTranscriptSnapshotAsync(Session,
            new TranscriptCommitVersion(2), TimeSpan.FromSeconds(10), ct));
        var limit = new TranscriptCutoffReadLimits(1, TranscriptCutoffReadLimits.MaximumEncodedBytes);
        var first = await snapshot.ReadPageAsync(new TranscriptCommitVersion(0), limit, ct);
        Assert.Equal(1, Assert.Single(first.Entries).CommitVersion.Value);
        Assert.True(first.HasMore);

        // A durable append uses the serialized writer; it must complete while the read transaction is held.
        await Commit(store, 3, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        // Mutate an unread revision using a separate connection to distinguish a pinned view from
        // two independent page transactions. These synthetic edits are strictly test fixtures.
        using (SqliteConnection connection = database.Store.OpenExisting())
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE transcript_segment_revisions SET text = 'changed' WHERE event_id = $event;";
            command.Parameters.AddWithValue("$event", Id(202).ToByteArray(bigEndian: true));
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var second = await snapshot.ReadPageAsync(first.NextAfter, limit, ct);
        Assert.Equal(2, second.Cutoff.Value);
        Assert.Equal("text-2", Assert.IsType<FinalSegment>(Assert.Single(second.Entries).Write.Event).Text);
        Assert.False(second.HasMore);
        var later = Assert.IsType<TranscriptJournalPage>(await store.ReadPageAsync(Session, new TranscriptCommitVersion(3),
            new TranscriptCommitVersion(1), limit, ct));
        Assert.Equal("changed", Assert.IsType<FinalSegment>(Assert.Single(later.Entries).Write.Event).Text);
    }

    [SqlCipherFact]
    public async Task SnapshotAdmissionDisposalExpiryAndCancellationReleaseTheSlot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct);
        await Commit(store, 1, ct);
        var cutoff = new TranscriptCommitVersion(1);
        var first = Assert.IsAssignableFrom<ITranscriptReadSnapshot>(await store.OpenTranscriptSnapshotAsync(Session, cutoff, TimeSpan.FromSeconds(10), ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.OpenTranscriptSnapshotAsync(Session, cutoff, TimeSpan.FromSeconds(10), ct));
        await first.DisposeAsync();
        await AssertClosed(first, ct);

        var expired = Assert.IsAssignableFrom<ITranscriptReadSnapshot>(await store.OpenTranscriptSnapshotAsync(Session, cutoff, TimeSpan.FromSeconds(2), ct));
        // A held WAL reader prevents truncation after a new commit. Expiry must release
        // the transaction itself, not merely set a closed flag or free its admission slot.
        await Commit(store, 2, ct);
        Assert.Equal(1L, CheckpointBusy(database));
        await WaitForCheckpoint(database, ct);
        await using var next = await OpenWhenReleased(store, cutoff, ct);
        await AssertClosed(expired, ct);
        await expired.DisposeAsync();
        await next.DisposeAsync();

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelled = Assert.IsAssignableFrom<ITranscriptReadSnapshot>(await store.OpenTranscriptSnapshotAsync(Session, cutoff, TimeSpan.FromSeconds(10), lifetime.Token));
        await Commit(store, 3, ct);
        Assert.Equal(1L, CheckpointBusy(database));
        lifetime.Cancel();
        await WaitForCheckpoint(database, ct);
        await using var afterCancel = await OpenWhenReleased(store, cutoff, ct);
        await AssertClosed(cancelled, ct);
        await cancelled.DisposeAsync();
        await store.DisposeAsync();
        await AssertClosed(afterCancel, ct);
    }

    [SqlCipherFact]
    public async Task SnapshotPageLimitsAndCancellationAreEnforced()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct);
        await Commit(store, 1, ct);
        await Commit(store, 2, ct);
        await using var snapshot = Assert.IsAssignableFrom<ITranscriptReadSnapshot>(await store.OpenTranscriptSnapshotAsync(Session,
            new TranscriptCommitVersion(2), TimeSpan.FromSeconds(10), ct));
        var error = await Assert.ThrowsAsync<TranscriptCutoffLimitExceededException>(() => snapshot.ReadPageAsync(new TranscriptCommitVersion(0),
            new TranscriptCutoffReadLimits(1, 1), ct));
        Assert.Equal(TranscriptCutoffLimitKind.EncodedBytes, error.Kind);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => snapshot.ReadPageAsync(new TranscriptCommitVersion(0), TranscriptCutoffReadLimits.Default, cancelled.Token));
        await using var next = await OpenWhenReleased(store, new TranscriptCommitVersion(2), ct);
    }

    private static long CheckpointBusy(EncryptedTestDatabase database)
    {
        using SqliteConnection connection = database.Store.OpenExisting();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout=0;";
        command.ExecuteNonQuery();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        using SqliteDataReader reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return reader.GetInt64(0);
    }

    private static async Task WaitForCheckpoint(EncryptedTestDatabase database, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (CheckpointBusy(database) != 0)
        {
            await Task.Delay(20, deadline.Token);
        }
    }

    private static async Task AssertClosed(ITranscriptReadSnapshot snapshot, CancellationToken ct)
    {
        Exception? error = await Record.ExceptionAsync(() => snapshot.ReadPageAsync(new TranscriptCommitVersion(0), TranscriptCutoffReadLimits.Default, ct));
        Assert.True(error is ObjectDisposedException or OperationCanceledException, $"Expected a closed snapshot but observed {error?.GetType().Name ?? "no error"}.");
    }

    private static async Task<ITranscriptReadSnapshot> OpenWhenReleased(SqliteSessionStore store, TranscriptCommitVersion cutoff, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            try
            {
                return Assert.IsAssignableFrom<ITranscriptReadSnapshot>(await store.OpenTranscriptSnapshotAsync(Session, cutoff, TimeSpan.FromSeconds(10), deadline.Token));
            }
            catch (InvalidOperationException)
            {
                await Task.Delay(20, deadline.Token);
            }
        }
    }

    private static async Task Commit(SqliteSessionStore store, int number, CancellationToken ct)
    {
        var header = new TranscriptEventHeader(ContractVersion.Current, Capture, new EventId(Id(200 + number)), new EventSequence(number));
        var start = new TimelinePosition(Timeline, new SessionOffset(1));
        var end = new TimelinePosition(Timeline, new SessionOffset(5));
        var item = new FinalSegment(header, new SegmentId(Id(100 + number)), new SegmentRevision(1),
            [new TimelineInterval(start, end)], TimingCertainty.Exact, $"text-{number}");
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
