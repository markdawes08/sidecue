using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Sidecue.Application.Abstractions;
using Sidecue.Core.Contracts;

namespace Sidecue.Infrastructure.Persistence;

/// <summary>Owns one isolated SQLite snapshot and releases it even if abandoned.</summary>
internal sealed class SqliteTranscriptReadSnapshot : ITranscriptReadSnapshot
{
    private readonly SqliteConnection connection;
    private readonly SqliteTransaction transaction;
    private readonly SessionId session;
    private readonly TranscriptCommitVersion cutoff;
    private readonly Action<Exception?> settled;
    private readonly SemaphoreSlim gate = new(0, 1);
    private readonly CancellationTokenSource closing = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Timer timer;
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly TimeSpan lifetime;
    private readonly CancellationTokenRegistration lifetimeRegistration;
    private int closed;
    private int reading;

    internal SqliteTranscriptReadSnapshot(SqliteConnection connection, SqliteTransaction transaction,
        SessionId session, TranscriptCommitVersion cutoff, TimeSpan lifetime, Action<Exception?> settled, CancellationToken lifetimeToken)
    {
        this.connection = connection;
        this.transaction = transaction;
        this.session = session;
        this.cutoff = cutoff;
        this.settled = settled;
        this.lifetime = lifetime;
        timer = new Timer(static state => ((SqliteTranscriptReadSnapshot)state!).RequestClose(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        lifetimeRegistration = lifetimeToken.Register(static state => ((SqliteTranscriptReadSnapshot)state!).RequestClose(), this);
        timer.Change(lifetime, Timeout.InfiniteTimeSpan);
        gate.Release();
    }

    public Task<TranscriptJournalPage> ReadPageAsync(TranscriptCommitVersion after,
        TranscriptCutoffReadLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (after.Value > cutoff.Value) throw new ArgumentOutOfRangeException(nameof(after));
        if (cancellationToken.IsCancellationRequested)
        {
            RequestClose();
            cancellationToken.ThrowIfCancellationRequested();
        }
        ThrowIfClosedOrExpired();
        if (Interlocked.CompareExchange(ref reading, 1, 0) != 0)
            throw new InvalidOperationException("A transcript snapshot page read is already in progress.");
        try
        {
            return Task.Run(async () =>
            {
                try
                {
                    using CancellationTokenRegistration registration = cancellationToken.Register(
                        static state => ((SqliteTranscriptReadSnapshot)state!).RequestClose(), this);
                    await gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ThrowIfClosedOrExpired();
                        TranscriptJournalPage page = TranscriptJournal.ReadPage(transaction, session, cutoff, after, limits, closing.Token);
                        cancellationToken.ThrowIfCancellationRequested();
                        ThrowIfClosedOrExpired();
                        return page;
                    }
                    finally { gate.Release(); }
                }
                finally { Interlocked.Exchange(ref reading, 0); }
            }, CancellationToken.None);
        }
        catch
        {
            Interlocked.Exchange(ref reading, 0);
            throw;
        }
    }

    private void ThrowIfClosedOrExpired()
    {
        if (Stopwatch.GetElapsedTime(started) >= lifetime) RequestClose();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
    }

    internal void RequestClose()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        closing.Cancel();
        _ = Task.Run(CloseCoreAsync);
    }

    private async Task CloseCoreAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        Exception? failure = null;
        try
        {
            try { timer.Dispose(); } catch (Exception) { failure = CleanupFailure(); }
            try { lifetimeRegistration.Dispose(); } catch (Exception) { failure ??= CleanupFailure(); }
            try { transaction.Dispose(); } catch (Exception) { failure ??= CleanupFailure(); }
            try { connection.Dispose(); } catch (Exception) { failure ??= CleanupFailure(); }
            try { closing.Dispose(); } catch (Exception) { failure ??= CleanupFailure(); }
        }
        finally
        {
            gate.Release();
            settled(failure);
            if (failure is null) completion.TrySetResult();
            else completion.TrySetException(failure);
        }
    }

    private static EncryptedDatabaseException CleanupFailure() =>
        new("The encrypted snapshot could not be closed. Recovery is required.");

    public ValueTask DisposeAsync()
    {
        RequestClose();
        return new ValueTask(completion.Task);
    }
}
