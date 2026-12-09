using Microsoft.Data.Sqlite;
using Sidecue.Application.Context;
using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Transcripts;

public sealed class SessionRegistrationTests
{
    private const string AppVersion = "0.1.0-session-registration-test";
    private static readonly SessionId Session = new(Id(1));
    private static readonly TimelineEpochId Timeline = new(Id(2));
    private static readonly SourceId Mic = new(Id(3));
    private static readonly SourceId Playback = new(Id(4));
    private static readonly AssistanceProfileId Profile = new(Id(5));
    private static readonly ProfileVersionId InitialProfileVersion = new(Id(6));
    private static readonly ProviderConfigurationReference Speech = new("synthetic-speech", "synthetic-speech-v1");
    private static readonly UtcTimestamp AnchorUtc = new(new DateTimeOffset(2026, 11, 6, 17, 0, 0, TimeSpan.Zero));

    [SqlCipherFact]
    public async Task RegistrationAndTranscriptSurviveReopenWithPinnedSettings()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        var registration = Registration(InitialProfileVersion);
        var mic = Stream(Mic, 2, CaptureSourceKind.Microphone, 100);
        var playback = Stream(Playback, 1, CaptureSourceKind.RemotePlayback, 150);
        var resumedMic = Stream(Mic, 4, CaptureSourceKind.Microphone, 1_000);
        var final = new FinalSegment(
            new TranscriptEventHeader(ContractVersion.Current, resumedMic.Source, new EventId(Id(7)), new EventSequence(0)),
            new SegmentId(Id(8)), new SegmentRevision(0), [new TimelineInterval(resumedMic.Start, Position(1_100))],
            TimingCertainty.Exact, "Synthetic transcript for the registered epoch.");
        var write = new TranscriptWrite(ContractVersion.Current, final);
        var editedProfileVersion = new ProfileVersionId(Id(9));

        await using (SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: true, ct))
        {
            await store.SaveVersionAsync(Profile, InitialProfileVersion, ProfileSettings(), ct);
            await store.SelectProfileAsync(Profile, ct);
            await store.RegisterSessionAsync(registration, ct);
            await store.RegisterStreamAsync(mic, ct);
            await store.RegisterStreamAsync(playback, ct);

            await Assert.ThrowsAsync<EncryptedDatabaseException>(() => store.CommitTranscriptAsync(write, ct));
            SessionSnapshot empty = Assert.IsType<SessionSnapshot>(await store.ReadExistingSessionAsync(Session, ct));
            Assert.Equal(new TranscriptCommitVersion(0), empty.CommitVersion);

            await store.RegisterStreamAsync(resumedMic, ct);
            CommitReceipt committed = await store.CommitTranscriptAsync(write, ct);
            Assert.Equal(TranscriptCommitDisposition.Applied, committed.Disposition);
            Assert.Equal(new TranscriptCommitVersion(1), committed.CommitVersion);
            await store.SaveVersionAsync(Profile, editedProfileVersion, ProfileSettings(), ct);
            Assert.Equal(editedProfileVersion, (await store.ReadSelectedAsync(ct))?.Id);
        }

        await using (SqliteSessionStore reopened = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct))
        {
            Assert.Equal(registration, await reopened.ReadSessionRegistrationAsync(Session, ct));
            await reopened.RegisterSessionAsync(registration, ct);
            await reopened.RegisterStreamAsync(mic, ct);
            await reopened.RegisterStreamAsync(playback, ct);
            await reopened.RegisterStreamAsync(resumedMic, ct);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                reopened.RegisterSessionAsync(Registration(editedProfileVersion), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                reopened.RegisterStreamAsync(Stream(Mic, 4, CaptureSourceKind.Microphone, 1_100), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                reopened.RegisterStreamAsync(Stream(Mic, 3, CaptureSourceKind.Microphone, 950), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                reopened.RegisterStreamAsync(Stream(Mic, 5, CaptureSourceKind.RemotePlayback, 1_200), ct));

            SessionSnapshot history = Assert.IsType<SessionSnapshot>(await reopened.ReadExistingSessionAsync(Session, ct));
            Assert.Equal(registration, await reopened.ReadSessionRegistrationAsync(Session, ct));
            Assert.Equal(new TranscriptCommitVersion(1), history.CommitVersion);
            var restored = Assert.IsType<FinalSegment>(Assert.Single(history.Entries).Write.Event);
            Assert.Equal(final.Header, restored.Header);
            Assert.Equal(final.SegmentId, restored.SegmentId);
            Assert.Equal(final.Intervals[0], Assert.Single(restored.Intervals));
            Assert.Equal(final.Text, restored.Text);
        }

        using SqliteConnection connection = database.Store.OpenExisting();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT source_id, stream_epoch, timeline_epoch_id, kind, started_offset
            FROM audio_streams WHERE session_id = $session ORDER BY source_id, stream_epoch;
            """;
        command.Parameters.AddWithValue("$session", Session.Value.ToByteArray(bigEndian: true));
        using SqliteDataReader streams = command.ExecuteReader();
        AssertStream(streams, mic, "mic");
        AssertStream(streams, resumedMic, "mic");
        AssertStream(streams, playback, "playback");
        Assert.False(streams.Read());
    }

    [SqlCipherFact]
    public async Task StartRequiresAStoredProfileAndStreamsRequireTheRegisteredTimeline()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: true, ct);
        var registration = Registration(InitialProfileVersion);
        var mic = Stream(Mic, 2, CaptureSourceKind.Microphone, 100);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RegisterSessionAsync(registration, ct));
        Assert.Null(await store.ReadExistingSessionAsync(Session, ct));
        Assert.Null(await store.ReadSessionRegistrationAsync(Session, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RegisterStreamAsync(mic, ct));

        await store.SaveVersionAsync(Profile, InitialProfileVersion, ProfileSettings(), ct);
        await store.RegisterSessionAsync(registration, ct);
        var wrongTimeline = new AudioStreamRegistration(mic.Source, mic.Kind,
            new TimelinePosition(new TimelineEpochId(Id(10)), mic.Start.Offset));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RegisterStreamAsync(wrongTimeline, ct));
        await store.RegisterStreamAsync(mic, ct);
        Assert.Equal(registration, await store.ReadSessionRegistrationAsync(Session, ct));
    }

    private static SessionRegistration Registration(ProfileVersionId profileVersion) =>
        new(new SessionClockAnchor(Session, Position(25), AnchorUtc), "stopwatch", 10_000_000, profileVersion, "en", Speech);

    private static AudioStreamRegistration Stream(SourceId source, long epoch, CaptureSourceKind kind, long offset) =>
        new(new SourceIdentity(Session, source, new StreamEpoch(epoch)), kind, Position(offset));

    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));

    private static AssistanceProfileSettings ProfileSettings()
    {
        var settings = new AssistanceModelSettings(
            new GenerationConfiguration(new ProviderConfigurationReference("synthetic-generation", "v1"), "synthetic", "v1"),
            new TokenBudget(80, 20), 100, 20);
        return new AssistanceProfileSettings("Synthetic notes", "Synthetic template", string.Empty, null, settings, settings);
    }

    private static void AssertStream(SqliteDataReader reader, AudioStreamRegistration expected, string expectedKind)
    {
        Assert.True(reader.Read());
        Assert.Equal(expected.Source.SourceId.Value.ToByteArray(bigEndian: true), reader.GetFieldValue<byte[]>(0));
        Assert.Equal(expected.Source.StreamEpoch.Value, reader.GetInt64(1));
        Assert.Equal(expected.Start.TimelineEpoch.Value.ToByteArray(bigEndian: true), reader.GetFieldValue<byte[]>(2));
        Assert.Equal(expectedKind, reader.GetString(3));
        Assert.Equal(expected.Start.Offset.Value, reader.GetInt64(4));
    }

    private static Guid Id(int value) => new(value, 0, 0, 0x80, 0, 0, 0, 0, 0, 0, 0);
}
