using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Profiles;

namespace Sidecue.Infrastructure.Persistence;

/// <summary>Serializes durable session, transcript and profile operations on a bounded background worker.</summary>
public sealed class SqliteSessionStore : ISessionStore, ITranscriptCutoffReader, ITranscriptPageReader, ITranscriptSnapshotReader,
    IAssistanceProfileStore, ISessionRegistrationStore, ISessionFinalizationStore, IAsyncDisposable
{
    private const int PendingCapacity = 32;
    private readonly Channel<WorkItem> queue = Channel.CreateBounded<WorkItem>(
        new BoundedChannelOptions(PendingCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Task worker;
    private readonly EncryptedDatabaseStore database;
    private readonly object snapshotLock = new();
    private TaskCompletionSource? snapshotSettled;
    private SqliteTranscriptReadSnapshot? activeSnapshot;
    private int disposed;

    private SqliteSessionStore(SqliteConnection connection, EncryptedDatabaseStore database)
    {
        this.database = database;
        worker = Task.Run(() => DrainAsync(connection));
    }

    /// <summary>Opens the encrypted store and applies pending migrations on a background thread.</summary>
    /// <remarks>Session, timeline and stream identities must be registered before transcript writes.</remarks>
    public static Task<SqliteSessionStore> OpenAsync(
        EncryptedDatabaseStore database, string appVersion, bool createNew, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(appVersion);
        return Task.Run(() =>
        {
            SqliteConnection connection = createNew
                ? database.CreateNewTranscriptStore(appVersion, cancellationToken)
                : database.OpenExistingTranscriptStore(appVersion, cancellationToken);
            connection.DefaultTimeout = 5;
            return new SqliteSessionStore(connection, database);
        }, cancellationToken);
    }

    public Task<CommitReceipt> CommitTranscriptAsync(TranscriptWrite write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        return Enqueue(connection => TranscriptJournal.Commit(connection, write, ct), ct);
    }

    public Task RegisterSessionAsync(SessionRegistration registration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registration);
        return Enqueue(connection => SessionRegistrationJournal.RegisterSession(connection, registration, ct), ct);
    }

    public Task RegisterStreamAsync(AudioStreamRegistration registration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registration);
        return Enqueue(connection => SessionRegistrationJournal.RegisterStream(connection, registration, ct), ct);
    }

    public Task<SessionRegistration?> ReadSessionRegistrationAsync(SessionId session, CancellationToken ct)
    {
        if (session.Value == Guid.Empty)
            throw new ArgumentException("A session identity is required.", nameof(session));
        return Enqueue(connection => SessionRegistrationJournal.Read(connection, session, ct), ct);
    }

    public Task<EndReceipt> EndAndEnqueueSummaryAsync(EndSessionWrite write, SessionFinalizationFence fence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(fence);
        if (fence.SessionId != write.SessionId)
            throw new ArgumentException("The recovery fence belongs to a different session.", nameof(fence));
        return Enqueue(connection => SessionFinalizationJournal.EndAndEnqueueSummary(connection, write, fence, ct), ct);
    }

    public Task<EndReceipt?> ReadFinalizationAsync(SessionId session, CancellationToken ct)
    {
        if (session.Value == Guid.Empty)
            throw new ArgumentException("A session identity is required.", nameof(session));
        return Enqueue(connection => SessionFinalizationJournal.Read(connection, session, ct), ct);
    }

    public Task<SessionSnapshot> ReadSessionAsync(SessionId id, CancellationToken ct)
    {
        if (id.Value == Guid.Empty)
        {
            throw new ArgumentException("A session identity is required.", nameof(id));
        }
        return Enqueue(connection => TranscriptJournal.Read(connection, id, ct), ct);
    }

    public Task<SessionSnapshot?> ReadExistingSessionAsync(SessionId id, CancellationToken ct)
    {
        if (id.Value == Guid.Empty)
        {
            throw new ArgumentException("A session identity is required.", nameof(id));
        }
        return Enqueue(connection => TranscriptJournal.ReadExisting(connection, id, ct), ct);
    }

    public Task<SessionSnapshot?> ReadThroughAsync(SessionId session, TranscriptCommitVersion cutoff,
        TranscriptCutoffReadLimits limits, CancellationToken cancellationToken)
    {
        if (session.Value == Guid.Empty)
        {
            throw new ArgumentException("A session identity is required.", nameof(session));
        }
        ArgumentNullException.ThrowIfNull(limits);
        return Enqueue(connection => TranscriptJournal.ReadThrough(connection, session, cutoff, limits, cancellationToken), cancellationToken);
    }

    public Task<TranscriptJournalPage?> ReadPageAsync(SessionId session, TranscriptCommitVersion cutoff,
        TranscriptCommitVersion after, TranscriptCutoffReadLimits limits, CancellationToken cancellationToken)
    {
        if (session.Value == Guid.Empty) throw new ArgumentException("A session identity is required.", nameof(session));
        if (after.Value > cutoff.Value) throw new ArgumentOutOfRangeException(nameof(after));
        ArgumentNullException.ThrowIfNull(limits);
        return Enqueue(connection => TranscriptJournal.ReadPage(connection, session, cutoff, after, limits, cancellationToken), cancellationToken);
    }

    /// <summary>Opens a bounded read view without occupying the serialized writer.</summary>
    /// <remarks>The lifetime token ends the view even after this method returns. Cleanup waits
    /// for native calls already in progress; a deadline is not a hard native execution bound.</remarks>
    public Task<ITranscriptReadSnapshot?> OpenTranscriptSnapshotAsync(SessionId session,
        TranscriptCommitVersion cutoff, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        if (session.Value == Guid.Empty) throw new ArgumentException("A session identity is required.", nameof(session));
        if (lifetime < TimeSpan.FromMilliseconds(50) || lifetime > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource admission;
        lock (snapshotLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (snapshotSettled is not null) throw new InvalidOperationException("A transcript snapshot is already open.");
            admission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            snapshotSettled = admission;
        }
        return Task.Run<ITranscriptReadSnapshot?>(() =>
        {
            SqliteConnection? connection = null;
            SqliteTransaction? transaction = null;
            bool transferred = false;
            bool cleaned = false;
            void CloseFailedOpen()
            {
                if (cleaned) return;
                cleaned = true;
                Exception? failure = null;
                try { transaction?.Dispose(); }
                catch (Exception) { failure = new EncryptedDatabaseException("The encrypted snapshot could not be closed. Recovery is required."); }
                try { connection?.Dispose(); }
                catch (Exception) { failure ??= new EncryptedDatabaseException("The encrypted snapshot could not be closed. Recovery is required."); }
                ReleaseSnapshot(admission, failure);
                if (failure is not null) throw failure;
            }
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The writer has already validated/migrated this database. Reopening uses the
                // same protected key but intentionally does not acquire a migration write lock.
                connection = database.OpenExisting();
                connection.DefaultTimeout = 5;
                using (SqliteCommand readOnly = connection.CreateCommand())
                {
                    readOnly.CommandText = "PRAGMA query_only=ON;";
                    readOnly.ExecuteNonQuery();
                }
                cancellationToken.ThrowIfCancellationRequested();
                transaction = connection.BeginTransaction(deferred: true);
                if (!TranscriptJournal.PageSnapshotAvailable(transaction, session, cutoff, cancellationToken))
                {
                    CloseFailedOpen();
                    return null;
                }
                cancellationToken.ThrowIfCancellationRequested();
                lock (snapshotLock)
                {
                    ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                    var snapshot = new SqliteTranscriptReadSnapshot(connection, transaction, session, cutoff,
                        lifetime, failure => ReleaseSnapshot(admission, failure), cancellationToken);
                    activeSnapshot = snapshot;
                    transferred = true;
                    if (cancellationToken.IsCancellationRequested)
                    {
                        snapshot.RequestClose();
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    return snapshot;
                }
            }
            catch
            {
                if (!transferred) CloseFailedOpen();
                throw;
            }
        }, CancellationToken.None);
    }

    private void ReleaseSnapshot(TaskCompletionSource admission, Exception? failure = null)
    {
        lock (snapshotLock)
        {
            if (ReferenceEquals(snapshotSettled, admission))
            {
                // A failed close may still pin resources. Keep admission poisoned until recovery.
                if (failure is null) snapshotSettled = null;
                activeSnapshot = null;
            }
        }
        if (failure is null) admission.TrySetResult();
        else admission.TrySetException(failure);
    }

    public Task<FinalizedSegmentLookup> LookupFinalizedSegmentAsync(SourceIdentity source, SegmentId segmentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (segmentId.Value == Guid.Empty)
        {
            throw new ArgumentException("A segment identity is required.", nameof(segmentId));
        }
        return Enqueue(connection => TranscriptJournal.LookupFinalizedSegment(connection, source, segmentId, ct), ct);
    }

    public Task<AssistanceProfileVersion> SaveVersionAsync(AssistanceProfileId profileId, ProfileVersionId versionId,
        AssistanceProfileSettings settings, CancellationToken ct)
    {
        ValidateProfileId(profileId);
        ValidateVersionId(versionId);
        ArgumentNullException.ThrowIfNull(settings);
        return Enqueue(connection => ProfileJournal.SaveVersion(connection, profileId, versionId, settings, ct), ct);
    }

    public Task SelectProfileAsync(AssistanceProfileId profileId, CancellationToken ct)
    {
        ValidateProfileId(profileId);
        return Enqueue(connection => ProfileJournal.SelectProfile(connection, profileId, ct), ct);
    }

    public Task<AssistanceProfileVersion?> ReadSelectedAsync(CancellationToken ct) =>
        Enqueue(connection => ProfileJournal.ReadSelected(connection, ct), ct);

    public Task<AssistanceProfileVersion?> ReadVersionAsync(ProfileVersionId versionId, CancellationToken ct)
    {
        ValidateVersionId(versionId);
        return Enqueue(connection => ProfileJournal.ReadVersion(connection, versionId, ct), ct);
    }

    private static void ValidateProfileId(AssistanceProfileId id)
    {
        if (id.Value == Guid.Empty) throw new ArgumentException("A profile identity is required.", nameof(id));
    }

    private static void ValidateVersionId(ProfileVersionId id)
    {
        if (id.Value == Guid.Empty) throw new ArgumentException("A profile version identity is required.", nameof(id));
    }

    private Task<T> Enqueue<T>(Func<SqliteConnection, T> action, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(ct);
        }
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var item = new WorkItem<T>(action, ct);
        if (queue.Writer.TryWrite(item))
        {
            return item.Completion;
        }
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        return Task.FromException<T>(new EncryptedDatabaseException("The encrypted store is busy and cannot accept another operation."));
    }

    private async Task DrainAsync(SqliteConnection connection)
    {
        using (connection)
        {
            await foreach (WorkItem item in queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                item.Execute(connection);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        Task? snapshotCompletion;
        lock (snapshotLock)
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) queue.Writer.TryComplete();
            activeSnapshot?.RequestClose();
            snapshotCompletion = snapshotSettled?.Task;
        }
        return new ValueTask(snapshotCompletion is null ? worker : Task.WhenAll(worker, snapshotCompletion));
    }

    private abstract class WorkItem
    {
        internal abstract void Execute(SqliteConnection connection);
    }

    private sealed class WorkItem<T>(Func<SqliteConnection, T> action, CancellationToken ct) : WorkItem
    {
        private readonly TaskCompletionSource<T> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task<T> Completion => completion.Task;

        internal override void Execute(SqliteConnection connection)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                completion.SetResult(action(connection));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                completion.SetCanceled(ct);
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        }
    }
}
