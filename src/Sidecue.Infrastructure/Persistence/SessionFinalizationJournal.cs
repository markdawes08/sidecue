using Microsoft.Data.Sqlite;
using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;

namespace Sidecue.Infrastructure.Persistence;

internal static class SessionFinalizationJournal
{
    internal static EndReceipt EndAndEnqueueSummary(SqliteConnection connection, EndSessionWrite write,
        SessionFinalizationFence fence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            // A fenced retry can still reconcile a durable result with a read transaction.
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: fence.IsFenced);
            EndReceipt? existing = ReadCore(transaction, write.SessionId);
            if (existing is not null)
            {
                if (existing.Write != write)
                    throw new InvalidOperationException("The session already has a different finalization.");
                ct.ThrowIfCancellationRequested();
                return existing;
            }

            if (fence.IsFenced) throw RecoveryFenced();
            EndReceipt receipt = WriteFinalization(transaction, write);
            ct.ThrowIfCancellationRequested();
            if (!fence.TryBeginCommit()) throw RecoveryFenced();
            try
            {
                transaction.Commit();
            }
            finally
            {
                fence.FinishCommit();
            }
            return receipt;
        }
        catch (SqliteException)
        {
            throw new EncryptedDatabaseException("The session finalization could not be committed. Recovery is required.");
        }
    }

    internal static EndReceipt? Read(SqliteConnection connection, SessionId session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
            EndReceipt? receipt = ReadCore(transaction, session);
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return receipt;
        }
        catch (SqliteException)
        {
            throw new EncryptedDatabaseException("The session finalization could not be read. Recovery is required.");
        }
    }

    private static EndReceipt WriteFinalization(SqliteTransaction transaction, EndSessionWrite write)
    {
        Guid jobId = Guid.NewGuid();
        using SqliteCommand command = Command(transaction, """
            INSERT INTO background_jobs
                (id, session_id, transcript_version, profile_version_id, template_version, kind, state)
            SELECT $job, s.id, s.transcript_version, s.profile_version_id, $template, 'summary', 'pending'
            FROM sessions s
            JOIN session_registrations r ON r.session_id = s.id
            WHERE s.id = $session AND s.profile_version_id = $profile AND s.transcript_version = $version
                AND s.ended_utc IS NULL AND s.summary_job_id IS NULL
                AND s.state IN ('starting', 'listening', 'paused', 'stopping');
            """);
        command.Parameters.AddWithValue("$session", Bytes(write.SessionId.Value));
        command.Parameters.AddWithValue("$job", Bytes(jobId));
        command.Parameters.AddWithValue("$version", write.TranscriptVersion.Value);
        command.Parameters.AddWithValue("$profile", Bytes(write.ProfileVersionId.Value));
        command.Parameters.AddWithValue("$template", write.TemplateVersion);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Finalization requires an active registered session with the matching profile and transcript version.");

        command.CommandText = """
            UPDATE sessions
            SET state = 'completed', ended_utc = $ended, completeness = $completeness, summary_job_id = $job
            WHERE id = $session;
            """;
        command.Parameters.AddWithValue("$ended", write.EndedUtc.Value.UtcTicks);
        command.Parameters.AddWithValue("$completeness", write.Complete ? "complete" : "incomplete");
        if (command.ExecuteNonQuery() != 1) throw InconsistentFinalization();
        return new EndReceipt(write, jobId);
    }

    private static EndReceipt? ReadCore(SqliteTransaction transaction, SessionId session)
    {
        using SqliteCommand command = Command(transaction, """
            SELECT s.summary_job_id, s.state, s.ended_utc, s.completeness, s.transcript_version,
                   j.transcript_version, j.profile_version_id, j.template_version, r.session_id
            FROM sessions s
            LEFT JOIN session_registrations r ON r.session_id = s.id
            LEFT JOIN background_jobs j ON j.id = s.summary_job_id AND j.session_id = s.id
                AND j.profile_version_id = s.profile_version_id AND j.kind = 'summary'
            WHERE s.id = $session;
            """);
        command.Parameters.AddWithValue("$session", Bytes(session.Value));
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        try
        {
            bool registered = !reader.IsDBNull(8);
            bool completed = reader.GetString(1) == "completed";
            if (reader.IsDBNull(0))
            {
                if (registered && completed) throw InconsistentFinalization();
                return null;
            }
            if (!registered || !completed || reader.IsDBNull(5)) throw InconsistentFinalization();

            Guid jobId = new(reader.GetFieldValue<byte[]>(0), bigEndian: true);
            long cutoff = reader.GetInt64(5);
            if (jobId == Guid.Empty || cutoff > reader.GetInt64(4)) throw InconsistentFinalization();
            bool complete = reader.GetString(3) switch
            {
                "complete" => true,
                "incomplete" => false,
                _ => throw InconsistentFinalization()
            };
            var endedUtc = new UtcTimestamp(new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero));
            var profile = new ProfileVersionId(new Guid(reader.GetFieldValue<byte[]>(6), bigEndian: true));
            var write = new EndSessionWrite(session, new TranscriptCommitVersion(cutoff), profile,
                checked((int)reader.GetInt64(7)), complete, endedUtc);
            return new EndReceipt(write, jobId);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidCastException or OverflowException)
        {
            throw InconsistentFinalization();
        }
    }

    private static InvalidOperationException RecoveryFenced() =>
        new("Recovery has fenced session finalization.");

    private static EncryptedDatabaseException InconsistentFinalization() =>
        new("The persisted session finalization is inconsistent. Recovery is required.");

    private static byte[] Bytes(Guid id) => id.ToByteArray(bigEndian: true);

    private static SqliteCommand Command(SqliteTransaction transaction, string sql)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }
}
