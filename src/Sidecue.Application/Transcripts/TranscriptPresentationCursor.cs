using Sidecue.Application.Abstractions;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Transcripts;

/// <summary>Replays the confirmed journal for one display from its last applied commit.</summary>
public sealed class TranscriptPresentationCursor
{
    private readonly TranscriptPresentationFeed feed;
    private readonly ITranscriptPageReader reader;
    private long lastApplied;
    private TranscriptCommitVersion? activeCutoff;
    private int catchingUp;

    public TranscriptPresentationCursor(TranscriptPresentationFeed feed, ITranscriptPageReader reader,
        TranscriptCommitVersion lastApplied = default)
    {
        this.feed = feed ?? throw new ArgumentNullException(nameof(feed));
        this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
        this.lastApplied = lastApplied.Value;
    }

    /// <summary>The last successfully applied commit, which a replacement display can resume from.</summary>
    public TranscriptCommitVersion LastApplied => new(Volatile.Read(ref lastApplied));

    /// <summary>Whether a known confirmed commit is still ahead of the display.</summary>
    public bool CatchUpPending => feed.ConfirmedVersion is { } confirmed && confirmed.Value > LastApplied.Value;

    /// <summary>Apply entries in commit order through the confirmed cutoff captured for this pass.</summary>
    /// <remarks>
    /// A failed or cancelled pass resumes at the last successful entry with the same cutoff.
    /// The caller must apply each entry atomically and return successfully once it is visible
    /// to its projection. The callback can await dispatcher work after the page read is closed.
    /// A cursor accepts one catch-up call at a time. Before a verified baseline is available,
    /// catch-up has no confirmed target.
    /// </remarks>
    public async Task CatchUpAsync(TranscriptCutoffReadLimits limits,
        Func<CommittedTranscriptEntry, CancellationToken, ValueTask> apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(apply);
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref catchingUp, 1) != 0)
            throw new InvalidOperationException("This display cursor is already catching up.");

        try
        {
            if ((activeCutoff ?? feed.ConfirmedVersion) is not { } cutoff) return;
            TranscriptCommitVersion after = LastApplied;
            if (after.Value > cutoff.Value)
                throw new InvalidOperationException("The display cursor is ahead of the confirmed transcript.");
            activeCutoff = cutoff;

            while (after != cutoff)
            {
                ct.ThrowIfCancellationRequested();
                TranscriptJournalPage? page = await reader.ReadPageAsync(feed.SessionId, cutoff, after, limits, ct)
                    .ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (page is null || page.SessionId != feed.SessionId || page.Cutoff != cutoff || page.After != after ||
                    page.Entries.Length > limits.MaxEntries)
                    throw new InvalidOperationException("The requested transcript page is unavailable or inconsistent.");

                foreach (CommittedTranscriptEntry entry in page.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    await apply(entry, ct).ConfigureAwait(false);
                    after = entry.CommitVersion;
                    Volatile.Write(ref lastApplied, after.Value);
                }
            }
            activeCutoff = null;
        }
        finally
        {
            Volatile.Write(ref catchingUp, 0);
        }
    }
}
