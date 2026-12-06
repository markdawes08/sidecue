using System.Collections.Immutable;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Abstractions;

/// <summary>One contiguous page of a committed transcript at a requested cutoff.</summary>
public sealed record TranscriptJournalPage
{
    public TranscriptJournalPage(SessionId sessionId, TranscriptCommitVersion cutoff, TranscriptCommitVersion after,
        ImmutableArray<CommittedTranscriptEntry> entries)
    {
        if (sessionId.Value == Guid.Empty) throw new ArgumentException("A session identity is required.", nameof(sessionId));
        if (after.Value > cutoff.Value) throw new ArgumentOutOfRangeException(nameof(after));
        if (entries.IsDefault || entries.Length > TranscriptCutoffReadLimits.MaximumEntries ||
            (entries.IsEmpty && after.Value < cutoff.Value))
            throw new ArgumentException("The transcript page must contain bounded progress through the cutoff.", nameof(entries));

        long expected = after.Value;
        foreach (CommittedTranscriptEntry entry in entries)
        {
            if (entry is null || expected >= cutoff.Value || entry.CommitVersion.Value != ++expected ||
                entry.Write.Event.Header.Source.SessionId != sessionId)
                throw new ArgumentException("The transcript page contains inconsistent entries.", nameof(entries));
        }
        SessionId = sessionId;
        Cutoff = cutoff;
        After = after;
        Entries = entries;
    }

    public SessionId SessionId { get; }
    public TranscriptCommitVersion Cutoff { get; }
    public TranscriptCommitVersion After { get; }
    public ImmutableArray<CommittedTranscriptEntry> Entries { get; }
    public TranscriptCommitVersion NextAfter => Entries.IsEmpty ? After : Entries[^1].CommitVersion;
    public bool HasMore => NextAfter.Value < Cutoff.Value;

    public override string ToString() => $"TranscriptJournalPage {{ SessionId = {SessionId}, Cutoff = {Cutoff}, After = {After}, EntryCount = {Entries.Length} }}";
}

/// <summary>Reads bounded, ascending pages of committed journal entries.</summary>
/// <remarks>
/// Each page is read in one consistent transaction; multiple calls do not share a snapshot.
/// Missing sessions and future cutoffs return null. A cursor beyond the cutoff is invalid.
/// A page ends before a later entry would exceed its encoded-byte limit. If the first entry
/// cannot fit, a capacity error is returned; no entry is skipped. Page reads do not audit
/// other payloads or replace full recovery checks.
/// The limits do not bound exact heap, SQLite native memory, or metadata-audit time.
/// </remarks>
public interface ITranscriptPageReader
{
    Task<TranscriptJournalPage?> ReadPageAsync(SessionId session, TranscriptCommitVersion cutoff,
        TranscriptCommitVersion after, TranscriptCutoffReadLimits limits, CancellationToken cancellationToken);
}
