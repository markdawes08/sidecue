using Microsoft.Data.Sqlite;
using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;

namespace Sidecue.Infrastructure.Persistence;

internal static class SessionRegistrationJournal
{
    internal static bool RegisterSession(SqliteConnection connection, SessionRegistration registration, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            SessionClockAnchor anchor = registration.Anchor;
            SessionRegistration? existing = ReadCore(transaction, anchor.SessionId);
            if (existing is not null)
            {
                if (existing != registration)
                    throw new InvalidOperationException("The session identity is already registered with different settings.");
                ct.ThrowIfCancellationRequested();
                return true;
            }

            using SqliteCommand command = Command(transaction, """
                SELECT 1 FROM prompt_profile_versions WHERE id = $profile;
                """);
            command.Parameters.AddWithValue("$profile", Bytes(registration.ProfileVersionId.Value));
            if (command.ExecuteScalar() is null)
                throw new InvalidOperationException("The session references an unknown profile version.");

            command.CommandText = """
                INSERT INTO sessions (id, state, started_utc, completeness, profile_version_id, language)
                VALUES ($session, 'starting', $utc, 'unknown', $profile, $language)
                ON CONFLICT (id) DO NOTHING;
                """;
            command.Parameters.AddWithValue("$session", Bytes(anchor.SessionId.Value));
            command.Parameters.AddWithValue("$utc", anchor.UtcAtOrigin.Value.UtcTicks);
            command.Parameters.AddWithValue("$language", registration.Language);
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("The session identity already belongs to an existing session.");

            command.CommandText = """
                INSERT INTO timeline_epochs (session_id, id, anchor_utc, clock_kind, clock_frequency)
                VALUES ($session, $timeline, $utc, $clock_kind, $clock_frequency);

                INSERT INTO session_registrations
                    (session_id, timeline_epoch_id, origin_offset, speech_provider_id, speech_configuration_version)
                VALUES ($session, $timeline, $origin, $provider, $configuration);

                UPDATE sessions
                SET context_timeline_epoch_id = $timeline, context_start_offset = $origin
                WHERE id = $session;
                """;
            command.Parameters.AddWithValue("$timeline", Bytes(anchor.Origin.TimelineEpoch.Value));
            command.Parameters.AddWithValue("$clock_kind", registration.ClockKind);
            command.Parameters.AddWithValue("$clock_frequency", registration.ClockFrequency);
            command.Parameters.AddWithValue("$origin", anchor.Origin.Offset.Value);
            command.Parameters.AddWithValue("$provider", registration.SpeechConfiguration.ProviderId);
            command.Parameters.AddWithValue("$configuration", registration.SpeechConfiguration.ConfigurationVersion);
            command.ExecuteNonQuery();
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return true;
        }
        catch (SqliteException)
        {
            throw new EncryptedDatabaseException("The session registration could not be committed. Recovery is required.");
        }
    }

    internal static bool RegisterStream(SqliteConnection connection, AudioStreamRegistration registration, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            SourceIdentity source = registration.Source;
            TimelinePosition start = registration.Start;
            SessionRegistration? session = ReadCore(transaction, source.SessionId);
            if (session is null)
                throw new InvalidOperationException("The stream requires a registered session.");
            if (start.TimelineEpoch != session.Anchor.Origin.TimelineEpoch || start.Offset.Value < session.Anchor.Origin.Offset.Value)
                throw new InvalidOperationException("The stream start is outside the registered session timeline.");

            string kind = registration.Kind switch
            {
                CaptureSourceKind.Microphone => "mic",
                CaptureSourceKind.RemotePlayback => "playback",
                _ => throw new ArgumentOutOfRangeException(nameof(registration))
            };
            byte[] timeline = Bytes(start.TimelineEpoch.Value);
            using SqliteCommand command = Command(transaction, """
                SELECT timeline_epoch_id, kind, started_offset
                FROM audio_streams
                WHERE session_id = $session AND source_id = $source AND stream_epoch = $epoch;
                """);
            command.Parameters.AddWithValue("$session", Bytes(source.SessionId.Value));
            command.Parameters.AddWithValue("$source", Bytes(source.SourceId.Value));
            command.Parameters.AddWithValue("$epoch", source.StreamEpoch.Value);
            using (SqliteDataReader existing = command.ExecuteReader())
            {
                if (existing.Read())
                {
                    if (!existing.GetFieldValue<byte[]>(0).AsSpan().SequenceEqual(timeline) ||
                        !string.Equals(existing.GetString(1), kind, StringComparison.Ordinal) ||
                        existing.GetInt64(2) != start.Offset.Value)
                    {
                        throw new InvalidOperationException("The source epoch identity is already registered with different settings.");
                    }
                    ct.ThrowIfCancellationRequested();
                    return true;
                }
            }

            command.CommandText = """
                SELECT stream_epoch, kind
                FROM audio_streams
                WHERE session_id = $session AND source_id = $source
                ORDER BY stream_epoch DESC LIMIT 1;
                """;
            using (SqliteDataReader latest = command.ExecuteReader())
            {
                if (latest.Read() &&
                    (latest.GetInt64(0) >= source.StreamEpoch.Value ||
                     !string.Equals(latest.GetString(1), kind, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException("A new stream requires a higher epoch and the same logical source kind.");
                }
            }

            command.CommandText = """
                INSERT INTO audio_streams (session_id, source_id, stream_epoch, timeline_epoch_id, kind, started_offset)
                SELECT $session, $source, $epoch, $timeline, $kind, $start
                WHERE EXISTS (
                    SELECT 1 FROM sessions
                    WHERE id = $session AND ended_utc IS NULL AND state NOT IN ('completed', 'interrupted')
                );
                """;
            command.Parameters.AddWithValue("$timeline", timeline);
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$start", start.Offset.Value);
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("A terminal session cannot register a new stream.");
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return true;
        }
        catch (SqliteException)
        {
            throw new EncryptedDatabaseException("The stream registration could not be committed. Recovery is required.");
        }
    }

    internal static SessionRegistration? Read(SqliteConnection connection, SessionId session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
            SessionRegistration? registration = ReadCore(transaction, session);
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return registration;
        }
        catch (SqliteException)
        {
            throw new EncryptedDatabaseException("The session registration could not be read. Recovery is required.");
        }
    }

    private static SessionRegistration? ReadCore(SqliteTransaction transaction, SessionId session)
    {
        using SqliteCommand command = Command(transaction, """
            SELECT r.timeline_epoch_id, r.origin_offset, t.anchor_utc, t.clock_kind, t.clock_frequency,
                   p.id, s.language, r.speech_provider_id, r.speech_configuration_version, s.started_utc
            FROM session_registrations r
            LEFT JOIN timeline_epochs t ON t.session_id = r.session_id AND t.id = r.timeline_epoch_id
            LEFT JOIN sessions s ON s.id = r.session_id
            LEFT JOIN prompt_profile_versions p ON p.id = s.profile_version_id
            WHERE r.session_id = $session;
            """);
        command.Parameters.AddWithValue("$session", Bytes(session.Value));
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        try
        {
            long anchorTicks = reader.GetInt64(2);
            if (reader.GetInt64(9) != anchorTicks)
                throw new InvalidOperationException("The session and initial timeline anchors differ.");
            var origin = new TimelinePosition(new TimelineEpochId(new Guid(reader.GetFieldValue<byte[]>(0), bigEndian: true)),
                new SessionOffset(reader.GetInt64(1)));
            var anchor = new SessionClockAnchor(session, origin, new UtcTimestamp(new DateTimeOffset(anchorTicks, TimeSpan.Zero)));
            var profile = new ProfileVersionId(new Guid(reader.GetFieldValue<byte[]>(5), bigEndian: true));
            var speech = new ProviderConfigurationReference(reader.GetString(7), reader.GetString(8));
            return new SessionRegistration(anchor, reader.GetString(3), reader.GetInt64(4), profile, reader.GetString(6), speech);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidCastException)
        {
            throw new EncryptedDatabaseException("The persisted session registration is inconsistent. Recovery is required.");
        }
    }

    private static byte[] Bytes(Guid id) => id.ToByteArray(bigEndian: true);

    private static SqliteCommand Command(SqliteTransaction transaction, string sql)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }
}
