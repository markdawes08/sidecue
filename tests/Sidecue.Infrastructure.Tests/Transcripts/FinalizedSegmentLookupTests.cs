using Microsoft.Data.Sqlite;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Infrastructure.Security;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Transcripts;

public sealed class FinalizedSegmentLookupTests
{
    private const string AppVersion = "0.1.0-final-lookup-test";
    private const string SyntheticText = "synthetic-private-transcript-canary";
    private static readonly SessionId FirstSession = new(Id(1));
    private static readonly SessionId SecondSession = new(Id(2));
    private static readonly SourceId FirstSource = new(Id(10));
    private static readonly SourceId OtherSource = new(Id(11));
    private static readonly TimelineEpochId Timeline = new(Id(20));
    private static readonly SourceIdentity Primary = new(FirstSession, FirstSource, new StreamEpoch(0));
    private static readonly SourceIdentity OtherEpoch = new(FirstSession, FirstSource, new StreamEpoch(1));
    private static readonly SourceIdentity OtherDevice = new(FirstSession, OtherSource, new StreamEpoch(0));
    private static readonly SourceIdentity OtherSession = new(SecondSession, FirstSource, new StreamEpoch(0));
    private static readonly SegmentId Segment = new(Id(30));

    [SqlCipherFact]
    public async Task LookupUsesExactSessionSourceEpochAndCurrentSessionVersionAcrossReopen()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var fixture = new TestDatabase(ct);
        await using (SqliteSessionStore store = await fixture.OpenAsync(ct))
        {
            AssertLookup(await store.LookupFinalizedSegmentAsync(Primary, Segment, ct), Primary, Segment, false, 0);
            var absentSource = new SourceIdentity(new SessionId(Id(3)), FirstSource, new StreamEpoch(0));
            AssertLookup(await store.LookupFinalizedSegmentAsync(absentSource, Segment, ct), absentSource, Segment, false, 0);
            Assert.Equal(0, (await store.ReadSessionAsync(absentSource.SessionId, ct)).CommitVersion.Value);

            await store.CommitTranscriptAsync(Write(Final(Primary, 40)), ct);
            AssertLookup(await store.LookupFinalizedSegmentAsync(Primary, Segment, ct), Primary, Segment, true, 1);
            AssertLookup(await store.LookupFinalizedSegmentAsync(OtherEpoch, Segment, ct), OtherEpoch, Segment, false, 1);
            AssertLookup(await store.LookupFinalizedSegmentAsync(OtherDevice, Segment, ct), OtherDevice, Segment, false, 1);
            AssertLookup(await store.LookupFinalizedSegmentAsync(OtherSession, Segment, ct), OtherSession, Segment, false, 0);
            AssertLookup(await store.LookupFinalizedSegmentAsync(Primary, new SegmentId(Id(31)), ct), Primary, new SegmentId(Id(31)), false, 1);

            var amendment = new FinalAmendment(Header(Primary, 41), Segment, new SegmentRevision(1), new SegmentRevision(0),
                [Interval()], TimingCertainty.Exact, SyntheticText + " revised");
            await store.CommitTranscriptAsync(Write(amendment), ct);
            await store.CommitTranscriptAsync(Write(Final(OtherSession, 42)), ct);
            AssertLookup(await store.LookupFinalizedSegmentAsync(Primary, Segment, ct), Primary, Segment, true, 2);
            AssertLookup(await store.LookupFinalizedSegmentAsync(OtherSession, Segment, ct), OtherSession, Segment, true, 1);
            await store.CommitTranscriptAsync(Write(Final(OtherEpoch, 43)), ct);
            await store.CommitTranscriptAsync(Write(Final(OtherDevice, 44)), ct);
            AssertLookup(await store.LookupFinalizedSegmentAsync(Primary, Segment, ct), Primary, Segment, true, 4);
            AssertLookup(await store.LookupFinalizedSegmentAsync(OtherEpoch, Segment, ct), OtherEpoch, Segment, true, 4);
            AssertLookup(await store.LookupFinalizedSegmentAsync(OtherDevice, Segment, ct), OtherDevice, Segment, true, 4);

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.LookupFinalizedSegmentAsync(Primary, Segment, cancelled.Token));
        }

        await using SqliteSessionStore reopened = await fixture.OpenAsync(ct);
        FinalizedSegmentLookup result = await reopened.LookupFinalizedSegmentAsync(Primary, Segment, ct);
        AssertLookup(result, Primary, Segment, true, 4);
        Assert.DoesNotContain(SyntheticText, result.ToString(), StringComparison.Ordinal);
        AssertLookup(await reopened.LookupFinalizedSegmentAsync(OtherEpoch, Segment, ct), OtherEpoch, Segment, true, 4);
        AssertLookup(await reopened.LookupFinalizedSegmentAsync(OtherDevice, Segment, ct), OtherDevice, Segment, true, 4);
        AssertLookup(await reopened.LookupFinalizedSegmentAsync(OtherSession, Segment, ct), OtherSession, Segment, true, 1);
    }

    [SqlCipherFact]
    public async Task LegacySegmentIdFallbackWorksAndLookupUsesTheScopedIndex()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var fixture = new TestDatabase(ct);
        await using (SqliteSessionStore store = await fixture.OpenAsync(ct))
            await store.CommitTranscriptAsync(Write(Final(Primary, 50)), ct);

        Guid legacyId;
        using (SqliteConnection connection = fixture.Database.OpenExistingTranscriptStore(AppVersion, ct))
        {
            using SqliteCommand select = connection.CreateCommand();
            select.CommandText = "SELECT id FROM transcript_segments WHERE session_id = $session AND source_id = $source AND stream_epoch = $epoch AND coalesce(source_segment_id, id) = $segment;";
            BindLookup(select, Primary, Segment);
            legacyId = new Guid(Assert.IsType<byte[]>(select.ExecuteScalar()), bigEndian: true);

            using SqliteCommand update = connection.CreateCommand();
            update.CommandText = "UPDATE transcript_segments SET source_segment_id = NULL WHERE id = $id;";
            update.Parameters.AddWithValue("$id", legacyId.ToByteArray(bigEndian: true));
            Assert.Equal(1, update.ExecuteNonQuery());

            using SqliteCommand plan = connection.CreateCommand();
            plan.CommandText = "EXPLAIN QUERY PLAN " + TranscriptJournal.LookupFinalizedSegmentSql;
            BindLookup(plan, Primary, new SegmentId(legacyId));
            using SqliteDataReader reader = plan.ExecuteReader();
            var steps = new List<string>();
            while (reader.Read()) steps.Add(reader.GetString(3));
            Assert.Contains(steps, step => step.Contains("SEARCH", StringComparison.OrdinalIgnoreCase) &&
                step.Contains("transcript_segments_by_source_id", StringComparison.OrdinalIgnoreCase));
            reader.Close();

            using SqliteCommand versionPlan = connection.CreateCommand();
            versionPlan.CommandText = "EXPLAIN QUERY PLAN " + TranscriptJournal.LookupLatestCommitVersionSql;
            versionPlan.Parameters.AddWithValue("$session", Primary.SessionId.Value.ToByteArray(bigEndian: true));
            using SqliteDataReader versionReader = versionPlan.ExecuteReader();
            var versionSteps = new List<string>();
            while (versionReader.Read()) versionSteps.Add(versionReader.GetString(3));
            Assert.Contains(versionSteps, step => step.Contains("SEARCH transcript_events", StringComparison.OrdinalIgnoreCase) &&
                step.Contains("USING COVERING INDEX", StringComparison.OrdinalIgnoreCase) &&
                step.Contains("session_id", StringComparison.OrdinalIgnoreCase));
        }

        await using SqliteSessionStore reopened = await fixture.OpenAsync(ct);
        AssertLookup(await reopened.LookupFinalizedSegmentAsync(Primary, new SegmentId(legacyId), ct),
            Primary, new SegmentId(legacyId), true, 1);
        AssertLookup(await reopened.LookupFinalizedSegmentAsync(Primary, Segment, ct), Primary, Segment, false, 1);
    }

    [SqlCipherFact]
    public async Task CorruptSessionVersionFailsSafelyInsteadOfReportingAConfirmedLookup()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var fixture = new TestDatabase(ct);
        await using (SqliteSessionStore store = await fixture.OpenAsync(ct))
            await store.CommitTranscriptAsync(Write(Final(Primary, 60)), ct);

        using (SqliteConnection connection = fixture.Database.OpenExistingTranscriptStore(AppVersion, ct))
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE sessions SET transcript_version = 2 WHERE id = $session;";
            command.Parameters.AddWithValue("$session", FirstSession.Value.ToByteArray(bigEndian: true));
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        await using SqliteSessionStore reopened = await fixture.OpenAsync(ct);
        var error = await Assert.ThrowsAsync<EncryptedDatabaseException>(() =>
            reopened.LookupFinalizedSegmentAsync(Primary, Segment, ct));
        Assert.DoesNotContain(SyntheticText, error.ToString(), StringComparison.Ordinal);
        var readError = await Assert.ThrowsAsync<EncryptedDatabaseException>(() =>
            reopened.ReadExistingSessionAsync(FirstSession, ct));
        Assert.DoesNotContain(SyntheticText, readError.ToString(), StringComparison.Ordinal);
    }

    private static void AssertLookup(FinalizedSegmentLookup result, SourceIdentity source, SegmentId segment, bool found, long version)
    {
        Assert.Equal(ContractVersion.Current, result.Version);
        Assert.Equal(source, result.Source);
        Assert.Equal(segment, result.SegmentId);
        Assert.Equal(found, result.IsFinalized);
        Assert.Equal(version, result.CommitVersion.Value);
    }

    private static TranscriptWrite Write(TranscriptEvent value) => new(ContractVersion.Current, value);
    private static FinalSegment Final(SourceIdentity source, int eventId) =>
        new(Header(source, eventId), Segment, new SegmentRevision(0), [Interval()], TimingCertainty.Exact, SyntheticText);
    private static TranscriptEventHeader Header(SourceIdentity source, int eventId) =>
        new(ContractVersion.Current, source, new EventId(Id(eventId)), new EventSequence(eventId));
    private static TimelineInterval Interval() =>
        new(new TimelinePosition(Timeline, new SessionOffset(0)), new TimelinePosition(Timeline, new SessionOffset(100)));
    private static Guid Id(int value) => new(value, 0, 0, 0x80, 0, 0, 0, 0, 0, 0, 0);

    private static void BindLookup(SqliteCommand command, SourceIdentity source, SegmentId segment)
    {
        command.Parameters.AddWithValue("$session", source.SessionId.Value.ToByteArray(bigEndian: true));
        command.Parameters.AddWithValue("$source", source.SourceId.Value.ToByteArray(bigEndian: true));
        command.Parameters.AddWithValue("$epoch", source.StreamEpoch.Value);
        command.Parameters.AddWithValue("$segment", segment.Value.ToByteArray(bigEndian: true));
    }

    private sealed class TestDatabase : IDisposable
    {
        private readonly DirectoryInfo sandbox;
        private readonly SidecueDataPaths paths;
        public EncryptedDatabaseStore Database { get; }

        public TestDatabase(CancellationToken ct)
        {
            string nativePath = Environment.GetEnvironmentVariable(SqlCipherFactAttribute.NativePathVariable)
                ?? throw new InvalidOperationException("The reviewed SQLCipher test DLL must be configured.");
            sandbox = Directory.CreateTempSubdirectory("sidecue-final-lookup-");
            paths = SidecueDataPaths.ForRoot(Path.Combine(sandbox.FullName, "store"));
            Database = new EncryptedDatabaseStore(paths, nativePath);
            try
            {
                using SqliteConnection connection = Database.CreateNewTranscriptStore(AppVersion, ct);
                using SqliteCommand command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO sessions(id, state, started_utc, completeness)
                    VALUES ($first, 'starting', 639313344000000000, 'unknown'),
                           ($second, 'starting', 639313344000000000, 'unknown');
                    INSERT INTO timeline_epochs(session_id, id, anchor_utc, clock_kind, clock_frequency)
                    VALUES ($first, $timeline, 639313344000000000, 'stopwatch', 10000000),
                           ($second, $timeline, 639313344000000000, 'stopwatch', 10000000);
                    INSERT INTO audio_streams(session_id, source_id, stream_epoch, timeline_epoch_id, kind, started_offset)
                    VALUES ($first, $source, 0, $timeline, 'mic', 0),
                           ($first, $source, 1, $timeline, 'mic', 0),
                           ($first, $other, 0, $timeline, 'mic', 0),
                           ($second, $source, 0, $timeline, 'mic', 0);
                    """;
                command.Parameters.AddWithValue("$first", FirstSession.Value.ToByteArray(bigEndian: true));
                command.Parameters.AddWithValue("$second", SecondSession.Value.ToByteArray(bigEndian: true));
                command.Parameters.AddWithValue("$source", FirstSource.Value.ToByteArray(bigEndian: true));
                command.Parameters.AddWithValue("$other", OtherSource.Value.ToByteArray(bigEndian: true));
                command.Parameters.AddWithValue("$timeline", Timeline.Value.ToByteArray(bigEndian: true));
                command.ExecuteNonQuery();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public Task<SqliteSessionStore> OpenAsync(CancellationToken ct) =>
            SqliteSessionStore.OpenAsync(Database, AppVersion, createNew: false, ct);

        public void Dispose()
        {
            if (Directory.Exists(paths.RootDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(paths.RootDirectory)) File.Delete(file);
                Directory.Delete(paths.RootDirectory);
            }
            sandbox.Delete();
        }
    }
}
