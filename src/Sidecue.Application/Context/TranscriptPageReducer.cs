using System.Collections.Immutable;
using Sidecue.Application.Abstractions;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Context;

/// <summary>The scoped identity of a finalized segment, independent of a speaker label.</summary>
public readonly record struct TranscriptSegmentIdentity(SourceIdentity Source, SegmentId SegmentId);

/// <summary>A derived input to future context assembly, not a complete transcript snapshot.</summary>
public sealed class ReducedTranscriptInput
{
    internal ReducedTranscriptInput(SessionId sessionId, TranscriptCommitVersion cutoff, TimelinePosition contextStart,
        ImmutableArray<CommittedTranscriptEntry> eligibleRevisions, ImmutableArray<TranscriptSegmentIdentity> identities,
        int boundaryOmissionCount, int gapCount, ImmutableArray<ContextGapEvidence> gaps)
    {
        SessionId = sessionId;
        Cutoff = cutoff;
        ContextStart = contextStart;
        EligibleRevisions = eligibleRevisions;
        LatestSegmentIdentities = identities;
        BoundaryOmissionCount = boundaryOmissionCount;
        GapCount = gapCount;
        Gaps = gaps;
    }

    public SessionId SessionId { get; }
    public TranscriptCommitVersion Cutoff { get; }
    public TimelinePosition ContextStart { get; }
    public ImmutableArray<CommittedTranscriptEntry> EligibleRevisions { get; }
    public ImmutableArray<TranscriptSegmentIdentity> LatestSegmentIdentities { get; }
    public int BoundaryOmissionCount { get; }
    public int GapCount { get; }
    public ImmutableArray<ContextGapEvidence> Gaps { get; }
    public override string ToString() => nameof(ReducedTranscriptInput);
}

/// <summary>Reduces a single consistent page traversal to bounded latest transcript evidence.</summary>
/// <remarks>
/// This does not establish lifecycle authority, provider consent or token-budget compliance.
/// The reader must enforce its page input limits and consistent snapshot. This instance admits
/// one operation until it and snapshot cleanup settle, including after cancellation. Limits
/// bound retained input dimensions, not exact managed/native memory or total scan time.
/// </remarks>
public sealed class TranscriptPageReducer
{
    private readonly ITranscriptSnapshotReader reader;
    private readonly TranscriptCutoffReadLimits pageLimits;
    private readonly TranscriptReductionLimits limits;
    private readonly TimeSpan snapshotLifetime;
    private int busy;

    public TranscriptPageReducer(ITranscriptSnapshotReader reader, TranscriptCutoffReadLimits? pageLimits = null,
        TranscriptReductionLimits? limits = null, TimeSpan? snapshotLifetime = null)
    {
        this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
        this.pageLimits = pageLimits ?? TranscriptCutoffReadLimits.Default;
        this.limits = limits ?? TranscriptReductionLimits.Default;
        this.snapshotLifetime = snapshotLifetime ?? TimeSpan.FromSeconds(30);
        if (this.snapshotLifetime < TimeSpan.FromMilliseconds(50) || this.snapshotLifetime > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(snapshotLifetime));
    }

    public Task<ReducedTranscriptInput> ReduceAsync(SessionId session, TranscriptCommitVersion cutoff,
        TimelinePosition contextStart, CancellationToken ct)
    {
        if (session.Value == Guid.Empty) throw new ArgumentException("A session identity is required.", nameof(session));
        ArgumentNullException.ThrowIfNull(contextStart);
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            throw new InvalidOperationException("A transcript reduction is already in progress.");
        try
        {
            // Snapshot implementations can synchronously enter storage or disposal before their
            // task is returned. Keep all of it off the caller, including arbitrary fake readers.
            return Task.Run(async () =>
            {
                try { return await ReduceCoreAsync(session, cutoff, contextStart, ct).ConfigureAwait(false); }
                finally { Interlocked.Exchange(ref busy, 0); }
            }, CancellationToken.None);
        }
        catch
        {
            Interlocked.Exchange(ref busy, 0);
            throw;
        }
    }

    private async Task<ReducedTranscriptInput> ReduceCoreAsync(SessionId session, TranscriptCommitVersion cutoff,
        TimelinePosition contextStart, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ITranscriptReadSnapshot? opened = await reader.OpenTranscriptSnapshotAsync(session, cutoff, snapshotLifetime, ct)
            .ConfigureAwait(false);
        if (opened is null) throw new InvalidOperationException("The requested transcript cutoff is unavailable.");
        ReducedTranscriptInput result;
        await using (ITranscriptReadSnapshot snapshot = opened)
        {
            result = await ReduceSnapshotAsync(snapshot, session, cutoff, contextStart, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private async Task<ReducedTranscriptInput> ReduceSnapshotAsync(ITranscriptReadSnapshot snapshot, SessionId session,
        TranscriptCommitVersion cutoff, TimelinePosition contextStart, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var latest = new Dictionary<TranscriptSegmentIdentity, RetainedRevision>();
        var gaps = new Queue<ContextGapEvidence>(ContextSnapshot.MaximumGapDetails);
        var totals = new RetainedCost();
        int gapCount = 0;
        var cursor = new TranscriptCommitVersion(0);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            TranscriptJournalPage? page = await snapshot.ReadPageAsync(cursor, pageLimits, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (page is null || page.SessionId != session || page.Cutoff != cutoff || page.After != cursor ||
                page.Entries.Length > pageLimits.MaxEntries)
                throw new InvalidOperationException("The transcript page is inconsistent with the requested snapshot.");

            long expected = cursor.Value;
            foreach (CommittedTranscriptEntry entry in page.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (expected >= cutoff.Value || entry.CommitVersion.Value != ++expected ||
                    entry.Write.Event.Header.Source.SessionId != session)
                    throw new InvalidOperationException("The transcript page is inconsistent with the requested snapshot.");

                if (entry.Write.Event is TranscriptGap gap)
                {
                    if (gap.Interval.TimelineEpoch != contextStart.TimelineEpoch)
                        throw new InvalidOperationException("The transcript contains a gap on another timeline.");
                    if (gap.Interval.End.Offset.Value > contextStart.Offset.Value ||
                        (gap.Interval.Start.Offset.Value == contextStart.Offset.Value &&
                         gap.Interval.End.Offset.Value == contextStart.Offset.Value))
                    {
                        if (gapCount == int.MaxValue) throw new TranscriptReductionCapacityException(TranscriptReductionLimitKind.GapCount);
                        gapCount++;
                        bool clipped = gap.Interval.Start.Offset.Value < contextStart.Offset.Value;
                        TimelineInterval interval = clipped ? new TimelineInterval(contextStart, gap.Interval.End) : gap.Interval;
                        if (gaps.Count == ContextSnapshot.MaximumGapDetails) gaps.Dequeue();
                        gaps.Enqueue(new ContextGapEvidence(entry.CommitVersion, gap.Header.Source,
                            interval, gap.Reason, gap.Certainty, clipped));
                    }
                    continue;
                }

                (TranscriptSegmentIdentity key, long revision) = IdentityAndRevision(entry.Write.Event);
                bool existed = latest.TryGetValue(key, out RetainedRevision? old);
                if (existed)
                {
                    if (revision == old!.Revision)
                        throw new InvalidOperationException("The transcript contains conflicting revision identities.");
                    if (revision < old.Revision) continue;
                }
                else if (latest.Count == limits.MaxSegments)
                    throw new TranscriptReductionCapacityException(TranscriptReductionLimitKind.SegmentCount);

                RetainedCost next = Cost(entry.Write.Event, ct);
                RetainedCost withoutOld = existed ? totals.Subtract(old!.Cost) : totals;
                totals = withoutOld.Add(next, limits);
                latest[key] = new RetainedRevision(entry, revision, next);
            }

            if (page.NextAfter.Value != expected || (expected < cutoff.Value && expected == cursor.Value))
                throw new InvalidOperationException("The transcript page did not advance through the requested cutoff.");
            cursor = page.NextAfter;
            if (cursor == cutoff) break;
        }

        // Resolve revisions before Clear: an amendment crossing the boundary must not
        // allow an earlier, superseded revision to reappear. Keep its identity for
        // future provisional deduplication without retaining excluded text in the result.
        var ordered = latest.OrderBy(pair => pair.Value.Entry.CommitVersion.Value).ToArray();
        var eligible = ImmutableArray.CreateBuilder<CommittedTranscriptEntry>();
        var identities = ImmutableArray.CreateBuilder<TranscriptSegmentIdentity>(ordered.Length);
        int boundaryOmissions = 0;
        foreach (var pair in ordered)
        {
            ct.ThrowIfCancellationRequested();
            identities.Add(pair.Key);
            ImmutableArray<TimelineInterval> intervals = Intervals(pair.Value.Entry.Write.Event);
            if (intervals.Any(interval => interval.TimelineEpoch != contextStart.TimelineEpoch))
                throw new InvalidOperationException("The transcript contains evidence on another timeline.");
            if (intervals.Any(interval => interval.Start.Offset.Value < contextStart.Offset.Value))
                boundaryOmissions++;
            else
                eligible.Add(pair.Value.Entry);
        }
        ct.ThrowIfCancellationRequested();
        return new ReducedTranscriptInput(session, cutoff, contextStart, eligible.ToImmutable(), identities.MoveToImmutable(),
            boundaryOmissions, gapCount, gaps.ToImmutableArray());
    }

    private static (TranscriptSegmentIdentity Identity, long Revision) IdentityAndRevision(TranscriptEvent item) => item switch
    {
        FinalSegment final => (new(final.Header.Source, final.SegmentId), final.Revision.Value),
        FinalAmendment amendment => (new(amendment.Header.Source, amendment.SegmentId), amendment.Revision.Value),
        _ => throw new InvalidOperationException("The transcript contains an unsupported committed event.")
    };

    private static ImmutableArray<TimelineInterval> Intervals(TranscriptEvent item) => item switch
    {
        FinalSegment final => final.Intervals,
        FinalAmendment amendment => amendment.Intervals,
        _ => throw new InvalidOperationException("A finalized transcript revision is required.")
    };

    private RetainedCost Cost(TranscriptEvent item, CancellationToken ct)
    {
        (string text, SpeakerKey? speaker, ImmutableArray<WordSpeakerSpan> spans) = item switch
        {
            FinalSegment final => (final.Text, final.Speaker, final.SpeakerSpans),
            FinalAmendment amendment => (amendment.Text, amendment.Speaker, amendment.SpeakerSpans),
            _ => throw new InvalidOperationException("A finalized transcript revision is required.")
        };
        int intervals = Intervals(item).Length;
        if (text.Length > limits.MaxTextCharacters)
            throw new TranscriptReductionCapacityException(TranscriptReductionLimitKind.TextCharacters);
        if (intervals > limits.MaxIntervals)
            throw new TranscriptReductionCapacityException(TranscriptReductionLimitKind.Intervals);
        long labels = speaker?.ProviderSpeakerId.Length ?? 0;
        if (labels > limits.MaxSpeakerCharacters)
            throw new TranscriptReductionCapacityException(TranscriptReductionLimitKind.SpeakerCharacters);
        long speakerItems = spans.Length;
        if (speakerItems > limits.MaxSpeakerItems)
            throw new TranscriptReductionCapacityException(TranscriptReductionLimitKind.SpeakerItems);
        foreach (WordSpeakerSpan span in spans)
        {
            ct.ThrowIfCancellationRequested();
            labels += span.Speaker.ProviderSpeakerId.Length;
            speakerItems += span.Intervals.Length;
            if (labels > limits.MaxSpeakerCharacters)
                throw new TranscriptReductionCapacityException(TranscriptReductionLimitKind.SpeakerCharacters);
            if (speakerItems > limits.MaxSpeakerItems)
                throw new TranscriptReductionCapacityException(TranscriptReductionLimitKind.SpeakerItems);
        }
        return new RetainedCost(text.Length, labels, intervals, speakerItems);
    }

    private sealed record RetainedRevision(CommittedTranscriptEntry Entry, long Revision, RetainedCost Cost);

    private readonly record struct RetainedCost(long Text = 0, long Speakers = 0, long Intervals = 0, long SpeakerItems = 0)
    {
        public RetainedCost Subtract(RetainedCost old) =>
            new(Text - old.Text, Speakers - old.Speakers, Intervals - old.Intervals, SpeakerItems - old.SpeakerItems);

        public RetainedCost Add(RetainedCost value, TranscriptReductionLimits limits)
        {
            Check(Text, value.Text, limits.MaxTextCharacters, TranscriptReductionLimitKind.TextCharacters);
            Check(Speakers, value.Speakers, limits.MaxSpeakerCharacters, TranscriptReductionLimitKind.SpeakerCharacters);
            Check(Intervals, value.Intervals, limits.MaxIntervals, TranscriptReductionLimitKind.Intervals);
            Check(SpeakerItems, value.SpeakerItems, limits.MaxSpeakerItems, TranscriptReductionLimitKind.SpeakerItems);
            return new(Text + value.Text, Speakers + value.Speakers, Intervals + value.Intervals, SpeakerItems + value.SpeakerItems);
        }

        private static void Check(long current, long added, long maximum, TranscriptReductionLimitKind kind)
        {
            if (added > maximum - current) throw new TranscriptReductionCapacityException(kind);
        }
    }
}
