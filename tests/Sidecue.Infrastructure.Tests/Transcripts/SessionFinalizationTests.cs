using Microsoft.Data.Sqlite;
using Sidecue.Application.Context;
using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Transcripts;

public sealed class SessionFinalizationTests
{
    private const string AppVersion = "0.1.0-session-finalization-test";
    private static readonly SessionId Session = new(Id(1));
    private static readonly TimelineEpochId Timeline = new(Id(2));
    private static readonly ProfileVersionId ProfileVersion = new(Id(3));
    private static readonly UtcTimestamp StartedUtc = new(new DateTimeOffset(2026, 11, 6, 17, 0, 0, TimeSpan.Zero));
    private static readonly UtcTimestamp EndedUtc = new(StartedUtc.Value.AddMinutes(1));

    [SqlCipherFact]
    public async Task IncompleteEndKeepsOnePinnedSummaryAcrossReopenAndRetries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        EndSessionWrite end;
        EndReceipt first;

        await using (SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: true, ct))
        {
            TranscriptCommitVersion version = await CreateSessionWithFinalAsync(store, ct);
            end = End(version);
            var fence = new SessionFinalizationFence(Session);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.EndAndEnqueueSummaryAsync(End(new TranscriptCommitVersion(0)), fence, ct));
            Assert.Null(await store.ReadFinalizationAsync(Session, ct));

            first = await store.EndAndEnqueueSummaryAsync(end, fence, ct);
            Assert.Equal(end, first.Write);
            Assert.NotEqual(Guid.Empty, first.SummaryJobId);
            Assert.Equal(first, await store.EndAndEnqueueSummaryAsync(End(version), fence, ct));
        }

        await using (SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct))
        {
            Assert.Equal(first, await store.ReadFinalizationAsync(Session, ct));
            var fence = new SessionFinalizationFence(Session);
            var conflictingTemplate = new EndSessionWrite(Session, end.TranscriptVersion, ProfileVersion,
                end.TemplateVersion + 1, complete: false, endedUtc: EndedUtc);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.EndAndEnqueueSummaryAsync(conflictingTemplate, fence, ct));
            Assert.Equal(first, await store.EndAndEnqueueSummaryAsync(end, fence, ct));
            SessionSnapshot snapshot = Assert.IsType<SessionSnapshot>(await store.ReadExistingSessionAsync(Session, ct));
            Assert.Equal(end.TranscriptVersion, snapshot.CommitVersion);
            Assert.IsType<FinalSegment>(Assert.Single(snapshot.Entries).Write.Event);
        }

        using SqliteConnection connection = database.Store.OpenExisting();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.state, s.completeness, s.ended_utc, j.id, j.session_id, j.transcript_version,
                   j.profile_version_id, j.template_version, j.kind, j.state, (SELECT count(*) FROM background_jobs)
            FROM sessions s JOIN background_jobs j ON j.id = s.summary_job_id WHERE s.id = $session;
            """;
        command.Parameters.AddWithValue("$session", Bytes(Session.Value));
        using (SqliteDataReader row = command.ExecuteReader())
        {
            Assert.True(row.Read());
            Assert.Equal("completed", row.GetString(0));
            Assert.Equal("incomplete", row.GetString(1));
            Assert.Equal(EndedUtc.Value.UtcTicks, row.GetInt64(2));
            Assert.Equal(Bytes(first.SummaryJobId), row.GetFieldValue<byte[]>(3));
            Assert.Equal(Bytes(Session.Value), row.GetFieldValue<byte[]>(4));
            Assert.Equal(end.TranscriptVersion.Value, row.GetInt64(5));
            Assert.Equal(Bytes(ProfileVersion.Value), row.GetFieldValue<byte[]>(6));
            Assert.Equal(end.TemplateVersion, row.GetInt32(7));
            Assert.Equal("summary", row.GetString(8));
            Assert.Equal("pending", row.GetString(9));
            Assert.Equal(1L, row.GetInt64(10));
            Assert.False(row.Read());
        }

        command.CommandText = "UPDATE background_jobs SET template_version = template_version + 1 WHERE session_id = $session;";
        Assert.Throws<SqliteException>(() => command.ExecuteNonQuery());
    }

    [SqlCipherFact]
    public async Task FailedTerminalUpdateRollsBackSummaryJobAndAllowsRetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: true, ct);
        EndSessionWrite end = End(await CreateSessionWithFinalAsync(store, ct));
        var fence = new SessionFinalizationFence(Session);
        using SqliteConnection inspector = database.Store.OpenExisting();
        using SqliteCommand command = inspector.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_fixture_end
            BEFORE UPDATE OF summary_job_id ON sessions
            WHEN NEW.summary_job_id IS NOT NULL
            BEGIN
                SELECT RAISE(ABORT, 'Synthetic terminal update failure.');
            END;
            """;
        command.ExecuteNonQuery();

        await Assert.ThrowsAsync<EncryptedDatabaseException>(() => store.EndAndEnqueueSummaryAsync(end, fence, ct));
        Assert.Null(await store.ReadFinalizationAsync(Session, ct));
        command.CommandText = """
            SELECT state, completeness, ended_utc, summary_job_id, (SELECT count(*) FROM background_jobs)
            FROM sessions WHERE id = $session;
            """;
        command.Parameters.AddWithValue("$session", Bytes(Session.Value));
        using (SqliteDataReader row = command.ExecuteReader())
        {
            Assert.True(row.Read());
            Assert.Equal("starting", row.GetString(0));
            Assert.Equal("unknown", row.GetString(1));
            Assert.True(row.IsDBNull(2));
            Assert.True(row.IsDBNull(3));
            Assert.Equal(0L, row.GetInt64(4));
        }

        command.CommandText = "DROP TRIGGER reject_fixture_end;";
        command.Parameters.Clear();
        command.ExecuteNonQuery();
        EndReceipt retry = await store.EndAndEnqueueSummaryAsync(end, fence, ct);
        Assert.Equal(end, retry.Write);
        Assert.Equal(retry, await store.ReadFinalizationAsync(Session, ct));
    }

    private static async Task<TranscriptCommitVersion> CreateSessionWithFinalAsync(SqliteSessionStore store, CancellationToken ct)
    {
        var model = new AssistanceModelSettings(
            new GenerationConfiguration(new ProviderConfigurationReference("synthetic-generation", "v1"), "synthetic", "v1"),
            new TokenBudget(80, 20), 100, 20);
        var settings = new AssistanceProfileSettings("Synthetic notes", "Synthetic template", string.Empty, null, model, model);
        await store.SaveVersionAsync(new AssistanceProfileId(Id(4)), ProfileVersion, settings, ct);
        var anchor = new SessionClockAnchor(Session, Position(0), StartedUtc);
        var registration = new SessionRegistration(anchor, "stopwatch", 10_000_000, ProfileVersion, "en",
            new ProviderConfigurationReference("synthetic-speech", "v1"));
        await store.RegisterSessionAsync(registration, ct);

        var source = new SourceIdentity(Session, new SourceId(Id(5)), new StreamEpoch(0));
        await store.RegisterStreamAsync(new AudioStreamRegistration(source, CaptureSourceKind.Microphone, Position(0)), ct);
        var header = new TranscriptEventHeader(ContractVersion.Current, source, new EventId(Id(6)), new EventSequence(0));
        var final = new FinalSegment(header, new SegmentId(Id(7)), new SegmentRevision(0),
            [new TimelineInterval(Position(0), Position(100))], TimingCertainty.Exact, "Synthetic transcript.");
        CommitReceipt commit = await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, final), ct);
        return commit.CommitVersion;
    }

    private static EndSessionWrite End(TranscriptCommitVersion version) =>
        new(Session, version, ProfileVersion, templateVersion: 1, complete: false, endedUtc: EndedUtc);

    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
    private static byte[] Bytes(Guid id) => id.ToByteArray(bigEndian: true);
    private static Guid Id(int value) => new(value, 0, 0, 0x80, 0, 0, 0, 0, 0, 0, 0);
}
