using System.Collections.Immutable;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Transcripts;

/// <summary>A bounded view of the session's latest display state.</summary>
/// <remarks>
/// Replace the previous provisional slice with this one. An omitted segment is no longer
/// available as provisional text. Retractions are revision markers without text.
/// </remarks>
public sealed record TranscriptPresentationSnapshot(
    TranscriptCommitVersion? ConfirmedVersion,
    ImmutableArray<TranscriptEvent> Provisionals,
    bool TransientStateIncomplete,
    ImmutableArray<StreamStatus> SpeechStatuses,
    TranscriptRecoverySnapshot? Recovery)
{
    public override string ToString() =>
        $"TranscriptPresentationSnapshot {{ ConfirmedVersion = {ConfirmedVersion}, ProvisionalCount = {Provisionals.Length}, TransientStateIncomplete = {TransientStateIncomplete} }}";
}

/// <summary>Session-owned presentation state that can be read without subscribing to the writer.</summary>
/// <remarks>
/// This feed accepts pipeline-validated provisional changes and does not retain the committed
/// history. The pipeline owns replay protection even after a presentation entry is evicted.
/// </remarks>
public sealed class TranscriptPresentationFeed
{
    private readonly object sync = new();
    private readonly int provisionalCapacity;
    private readonly Dictionary<(SourceIdentity Source, SegmentId Segment), ProvisionalChange> provisionals = [];
    private readonly Dictionary<SourceId, StreamStatus> speechStatuses = [];
    private TranscriptCommitVersion? confirmedVersion;
    private TranscriptRecoveryState? recovery;
    private long observationOrder;
    private bool transientStateIncomplete;

    public TranscriptPresentationFeed(SessionId sessionId, int provisionalCapacity = 32)
    {
        if (sessionId.Value == Guid.Empty) throw new ArgumentException("A session identity is required.", nameof(sessionId));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(provisionalCapacity);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(provisionalCapacity, 256);
        SessionId = sessionId;
        this.provisionalCapacity = provisionalCapacity;
    }

    public SessionId SessionId { get; }
    public TranscriptCommitVersion? ConfirmedVersion
    {
        get { lock (sync) return confirmedVersion; }
    }

    /// <summary>Reads current feed state and the independently retained recovery view.</summary>
    public TranscriptPresentationSnapshot Read()
    {
        // Read recovery first. If a receipt clears unsaved data while this read is in
        // flight, the matching progress can appear with that older recovery snapshot.
        var retained = Volatile.Read(ref recovery)?.Snapshot();
        lock (sync)
        {
            return new(confirmedVersion, provisionals.Values.Select(change => change.Event).ToImmutableArray(),
                transientStateIncomplete, speechStatuses.Values.ToImmutableArray(), retained);
        }
    }

    internal void BindRecovery(TranscriptRecoveryState state)
    {
        if (Interlocked.CompareExchange(ref recovery, state, null) is not null)
            throw new InvalidOperationException("The presentation feed already belongs to capture effects.");
    }

    internal void Initialize(SessionSnapshot history)
    {
        RequireSession(history.SessionId);
        lock (sync) confirmedVersion ??= history.CommitVersion;
    }

    internal void Confirm(TranscriptEvent item, CommitReceipt receipt)
    {
        RequireSession(receipt.Source.SessionId);
        lock (sync)
        {
            if (confirmedVersion is not { } previous)
                throw new InvalidOperationException("The presentation feed has no verified baseline.");
            if (receipt.CommitVersion.Value > previous.Value) confirmedVersion = receipt.CommitVersion;
            if (item is FinalSegment final) provisionals.Remove((final.Header.Source, final.SegmentId));
            if (item is FinalAmendment amendment) provisionals.Remove((amendment.Header.Source, amendment.SegmentId));
        }
    }

    internal void Observe(PartialSegment partial) => ObserveProvisional(partial, partial.SegmentId, partial.Revision);

    internal void Observe(PartialSegmentRetraction retraction) =>
        ObserveProvisional(retraction, retraction.SegmentId, retraction.Revision);

    internal void Observe(StreamStatus status)
    {
        SourceIdentity source = status.Header.Source;
        RequireSession(source.SessionId);
        lock (sync)
        {
            if (speechStatuses.TryGetValue(source.SourceId, out var current))
            {
                long epoch = source.StreamEpoch.Value;
                long previous = current.Header.Source.StreamEpoch.Value;
                if (epoch < previous || (epoch == previous && status.Header.Sequence.Value <= current.Header.Sequence.Value))
                    return;
            }
            // The capture effects verify a stable pair of logical source IDs.
            speechStatuses[source.SourceId] = status;
        }
    }

    private void ObserveProvisional(TranscriptEvent item, SegmentId segment, SegmentRevision revision)
    {
        RequireSession(item.Header.Source.SessionId);
        var key = (item.Header.Source, segment);
        lock (sync)
        {
            if (provisionals.TryGetValue(key, out var current))
            {
                if (revision.Value < current.Revision.Value ||
                    (revision == current.Revision &&
                        (item is PartialSegment || current.Event is PartialSegmentRetraction)))
                    return;
            }
            else if (provisionals.Count == provisionalCapacity)
            {
                var oldest = provisionals.MinBy(entry => entry.Value.Order);
                provisionals.Remove(oldest.Key);
                transientStateIncomplete = true;
            }
            provisionals[key] = new(item, revision, ++observationOrder);
        }
    }

    private void RequireSession(SessionId sessionId)
    {
        if (sessionId != SessionId) throw new ArgumentException("The update belongs to another session.", nameof(sessionId));
    }

    private readonly record struct ProvisionalChange(TranscriptEvent Event, SegmentRevision Revision, long Order);
}
