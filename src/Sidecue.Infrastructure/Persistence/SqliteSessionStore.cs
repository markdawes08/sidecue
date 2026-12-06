using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Profiles;

namespace Sidecue.Infrastructure.Persistence;

/// <summary>Serializes durable transcript and profile operations on a bounded background worker.</summary>
public sealed class SqliteSessionStore : ISessionStore, ITranscriptCutoffReader, ITranscriptPageReader, IAssistanceProfileStore, IAsyncDisposable
{
    private const int PendingCapacity = 32;
    private readonly Channel<WorkItem> queue = Channel.CreateBounded<WorkItem>(
        new BoundedChannelOptions(PendingCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Task worker;
    private int disposed;

    private SqliteSessionStore(SqliteConnection connection) =>
        worker = Task.Run(() => DrainAsync(connection));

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
            return new SqliteSessionStore(connection);
        }, cancellationToken);
    }

    public Task<CommitReceipt> CommitTranscriptAsync(TranscriptWrite write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        return Enqueue(connection => TranscriptJournal.Commit(connection, write, ct), ct);
    }

    public Task<SessionSnapshot> ReadSessionAsync(SessionId id, CancellationToken ct)
    {
        if (id.Value == Guid.Empty)
        {
            throw new ArgumentException("A session identity is required.", nameof(id));
        }
        return Enqueue(connection => TranscriptJournal.Read(connection, id, ct), ct);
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
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            queue.Writer.TryComplete();
        }
        return new ValueTask(worker);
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
