using System.Collections.Immutable;
using System.Globalization;
using Sidecue.Application.Abstractions;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Context;

/// <summary>Counts the complete provider input for one candidate transcript-only request.</summary>
/// <remarks>
/// Implementations must count the same serialized input the selected provider will receive,
/// including profile and versioned action instructions, question, language, evidence and citation labels,
/// omissions, retained gap details, provisional labels, separators, message framing and fixed overhead. Counts for
/// individual strings are not necessarily additive. This contract does not provide a tokenizer.
/// A counter shared across concurrent assemblies must support concurrent calls.
/// </remarks>
public interface ITranscriptContextTokenCounter
{
    int CountInputTokens(AssistRequest request, AssistanceProfileVersion profile,
        GenerationConfiguration generation, IReadOnlyList<TranscriptContextEntry> transcript,
        PartialSegment? provisional, IReadOnlyList<ContextOmission> omissions,
        IReadOnlyList<ContextGapEvidence> gaps);
}

/// <summary>Builds transcript-only request context from frozen, caller-supplied inputs.</summary>
/// <remarks>
/// The frozen transcript must be a consistent snapshot at exactly the requested cutoff.
/// The caller is responsible for obtaining it and the profile from trusted stores. This
/// assembler uses no database, network or provider and never changes the supplied history.
/// Selection is a deterministic recency heuristic. Since complete-input token counts are
/// not additive, a skipped combination may have fit even when the chosen candidate does not.
/// </remarks>
public sealed class FrozenTranscriptContextAssembler : IContextAssembler
{
    private readonly SessionSnapshot? transcript;
    private readonly ReducedTranscriptInput? reduced;
    private readonly AssistanceProfileVersion profile;
    private readonly ITranscriptContextTokenCounter counter;
    private readonly PartialSegment? provisional;
    private readonly bool includeProvisional;

    public FrozenTranscriptContextAssembler(SessionSnapshot transcript, AssistanceProfileVersion profile,
        ITranscriptContextTokenCounter counter, PartialSegment? provisional = null, bool includeProvisional = false)
    {
        this.transcript = transcript ?? throw new ArgumentNullException(nameof(transcript));
        this.profile = profile ?? throw new ArgumentNullException(nameof(profile));
        this.counter = counter ?? throw new ArgumentNullException(nameof(counter));
        this.provisional = provisional;
        this.includeProvisional = includeProvisional;
    }

    /// <summary>Uses a bounded reduced input without treating it as full transcript history.</summary>
    public FrozenTranscriptContextAssembler(ReducedTranscriptInput transcript, AssistanceProfileVersion profile,
        ITranscriptContextTokenCounter counter, PartialSegment? provisional = null, bool includeProvisional = false)
    {
        reduced = transcript ?? throw new ArgumentNullException(nameof(transcript));
        this.profile = profile ?? throw new ArgumentNullException(nameof(profile));
        this.counter = counter ?? throw new ArgumentNullException(nameof(counter));
        this.provisional = provisional;
        this.includeProvisional = includeProvisional;
    }

    public Task<ContextSnapshot> BuildAsync(AssistRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => Build(request, cancellationToken), cancellationToken);
    }

    private ContextSnapshot Build(AssistRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (transcript is not null && (request.Fence.SessionId != transcript.SessionId ||
            request.TranscriptCutoff != transcript.CommitVersion))
            throw new ArgumentException("The frozen transcript must match the request session and exact cutoff.", nameof(request));
        if (reduced is not null && (request.Fence.SessionId != reduced.SessionId ||
            request.TranscriptCutoff != reduced.Cutoff || request.ContextStart != reduced.ContextStart))
            throw new ArgumentException("The reduced transcript must match the request session, exact cutoff and boundary.", nameof(request));
        if (request.ProfileVersionId != profile.Id)
            throw new ArgumentException("The frozen profile must match the requested version.", nameof(request));

        AssistanceModelSettings settings = request.OutputProfile switch
        {
            AssistOutputProfile.Concise => profile.Settings.Live,
            AssistOutputProfile.Detailed => profile.Settings.Detailed,
            _ => throw new ArgumentException("The request output profile is unsupported.", nameof(request))
        };
        if (request.Budget.InputTokens > settings.Budget.InputTokens ||
            request.Budget.OutputTokens > settings.Budget.OutputTokens ||
            request.Budget.OutputTokens > settings.OutputLimit ||
            (long)request.Budget.InputTokens + request.Budget.OutputTokens > settings.ContextLimit)
            throw new ArgumentException("The requested budget exceeds the pinned profile limits.", nameof(request));

        int knownGaps;
        int boundaryOmissions;
        ImmutableArray<ContextGapEvidence> boundedGaps;
        List<CommittedTranscriptEntry> eligible;
        HashSet<TranscriptSegmentIdentity> latestIdentities;
        if (reduced is not null)
        {
            // The reducer has resolved revisions and Clear against this exact boundary.
            knownGaps = reduced.GapCount;
            boundaryOmissions = reduced.BoundaryOmissionCount;
            boundedGaps = reduced.Gaps;
            eligible = reduced.EligibleRevisions.ToList();
            latestIdentities = reduced.LatestSegmentIdentities.ToHashSet();
        }
        else
        {
            // Resolve the newest revision before applying the clear boundary. An older
            // revision must not reappear when its latest amendment crosses the boundary.
            var latest = new Dictionary<(SourceIdentity Source, SegmentId Segment), CommittedTranscriptEntry>();
            knownGaps = 0;
            // SessionSnapshot is ordered by commit version. Keep only its most recently
            // committed eligible gaps; the omission count still accounts for every gap.
            var gapDetails = new Queue<ContextGapEvidence>(ContextSnapshot.MaximumGapDetails);
            foreach (CommittedTranscriptEntry entry in transcript!.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Write.Event is TranscriptGap gap)
                {
                    if (gap.Interval.TimelineEpoch != request.ContextStart.TimelineEpoch)
                        throw new ArgumentException("The frozen transcript contains a gap on another timeline.", nameof(request));
                    if (gap.Interval.End.Offset.Value > request.ContextStart.Offset.Value ||
                        (gap.Interval.Start.Offset.Value == request.ContextStart.Offset.Value &&
                         gap.Interval.End.Offset.Value == request.ContextStart.Offset.Value))
                    {
                        checked { knownGaps++; }
                        bool clipped = gap.Interval.Start.Offset.Value < request.ContextStart.Offset.Value;
                        var scopedInterval = clipped
                            ? new TimelineInterval(request.ContextStart, gap.Interval.End)
                            : gap.Interval;
                        if (gapDetails.Count == ContextSnapshot.MaximumGapDetails) gapDetails.Dequeue();
                        gapDetails.Enqueue(new ContextGapEvidence(entry.CommitVersion, gap.Header.Source,
                            scopedInterval, gap.Reason, gap.Certainty, clipped));
                    }
                    continue;
                }
                var key = entry.Write.Event switch
                {
                    FinalSegment final => (final.Header.Source, final.SegmentId),
                    FinalAmendment amendment => (amendment.Header.Source, amendment.SegmentId),
                    _ => ((SourceIdentity Source, SegmentId Segment)?)null
                };
                if (key is null) continue;
                long revision = Revision(entry.Write.Event);
                if (latest.TryGetValue(key.Value, out CommittedTranscriptEntry? previous))
                {
                    long previousRevision = Revision(previous.Write.Event);
                    if (revision == previousRevision)
                        throw new ArgumentException("The frozen transcript contains conflicting revision identities.", nameof(request));
                    if (revision < previousRevision) continue;
                }
                latest[key.Value] = entry;
            }

            // Each whole-request count sees the same immutable details as the resulting snapshot.
            boundedGaps = gapDetails.ToImmutableArray();
            eligible = new List<CommittedTranscriptEntry>();
            boundaryOmissions = 0;
            foreach (CommittedTranscriptEntry entry in latest.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ImmutableArray<TimelineInterval> intervals = Intervals(entry.Write.Event);
                if (intervals.Any(interval => interval.TimelineEpoch != request.ContextStart.TimelineEpoch))
                    throw new ArgumentException("The frozen transcript contains evidence on another timeline.", nameof(request));
                if (intervals.Any(interval => interval.Start.Offset.Value < request.ContextStart.Offset.Value))
                {
                    boundaryOmissions++;
                    continue;
                }
                eligible.Add(entry);
            }

            latestIdentities = latest.Keys.Select(key => new TranscriptSegmentIdentity(key.Source, key.Segment)).ToHashSet();
        }

        var selected = new List<TranscriptContextEntry>();
        int budgetOmissions = eligible.Count;
        int provisionalOmissions = provisional is null ? 0 : 1;
        PartialSegment? selectedProvisional = null;
        if (provisional is not null &&
            (provisional.Header.Source.SessionId != request.Fence.SessionId ||
             provisional.Interval.TimelineEpoch != request.ContextStart.TimelineEpoch))
            throw new ArgumentException("The provisional evidence must match the request session and timeline.", nameof(request));
        var candidates = eligible.Select(entry => new ContextCandidate(entry, null)).ToList();
        if (includeProvisional && provisional is not null &&
            provisional.Interval.Start.Offset.Value >= request.ContextStart.Offset.Value &&
            !latestIdentities.Contains(new TranscriptSegmentIdentity(provisional.Header.Source, provisional.SegmentId)))
        {
            candidates.Add(new ContextCandidate(null, provisional));
        }
        candidates.Sort(CompareRecency);

        if (!Fits([], null, [], includeGapDetails: false))
            throw new InvalidOperationException("The fixed request exceeds the input budget.");

        var fullCandidate = eligible.Select(ContextEntry).ToList();
        fullCandidate.Sort(CompareChronology);
        PartialSegment? fullProvisional = candidates.Any(candidate => candidate.Partial is not null)
            ? provisional : null;
        budgetOmissions = 0;
        if (fullProvisional is not null) provisionalOmissions = 0;
        bool fullFits = Fits(fullCandidate, fullProvisional, CreateOmissions());
        budgetOmissions = eligible.Count;
        provisionalOmissions = provisional is null ? 0 : 1;

        if (fullFits)
        {
            selected = fullCandidate;
            selectedProvisional = fullProvisional;
            budgetOmissions = 0;
            if (fullProvisional is not null) provisionalOmissions = 0;
        }
        else if (Fits(selected, null, CreateOmissions()))
        {
            // Keep each candidate only if the entire chronologically ordered request
            // fits. This avoids repeatedly tokenizing all of a long meeting.
            foreach (ContextCandidate candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (candidate.Committed is { } committed)
                {
                    var entry = ContextEntry(committed);
                    selected.Add(entry);
                    selected.Sort(CompareChronology);
                    budgetOmissions--;
                    if (!Fits(selected, selectedProvisional, CreateOmissions()))
                    {
                        selected.Remove(entry);
                        budgetOmissions++;
                    }
                }
                else
                {
                    selectedProvisional = candidate.Partial;
                    provisionalOmissions = 0;
                    if (!Fits(selected, selectedProvisional, CreateOmissions()))
                    {
                        selectedProvisional = null;
                        provisionalOmissions = 1;
                    }
                }
            }
        }
        else
        {
            // Omitting evidence can itself cost more tokens than including it.
            // When the all-omitted candidate does not fit, try successively
            // smaller newest-first prefixes. This bounds repeated tokenization
            // while preserving a deterministic, fully counted result.
            selected = fullCandidate;
            budgetOmissions = 0;
            if (fullProvisional is not null)
            {
                selectedProvisional = fullProvisional;
                provisionalOmissions = 0;
            }
            int retained = candidates.Count;
            while (retained > 0 && !Fits(selected, selectedProvisional, CreateOmissions()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                retained /= 2;
                var prefix = candidates.Take(retained).ToArray();
                selected = prefix.Where(candidate => candidate.Committed is not null)
                    .Select(candidate => ContextEntry(candidate.Committed!)).ToList();
                selected.Sort(CompareChronology);
                budgetOmissions = eligible.Count - selected.Count;
                selectedProvisional = prefix.Any(candidate => candidate.Partial is not null)
                    ? provisional : null;
                provisionalOmissions = provisional is not null && selectedProvisional is null ? 1 : 0;
            }
        }

        List<ContextOmission> omissions = CreateOmissions();
        if (!Fits(selected, selectedProvisional, omissions))
            throw new InvalidOperationException("No candidate produced by bounded context selection fits the input budget.");

        cancellationToken.ThrowIfCancellationRequested();
        return new ContextSnapshot(request, settings.Generation, selected, selectedProvisional, omissions, boundedGaps);

        List<ContextOmission> CreateOmissions()
        {
            var result = new List<ContextOmission>();
            if (boundaryOmissions > 0) result.Add(new ContextOmission(ContextOmissionReason.BeforeContextBoundary, boundaryOmissions));
            if (budgetOmissions > 0) result.Add(new ContextOmission(ContextOmissionReason.TokenBudget, budgetOmissions));
            if (provisionalOmissions > 0) result.Add(new ContextOmission(ContextOmissionReason.ProvisionalExcluded, provisionalOmissions));
            if (knownGaps > 0) result.Add(new ContextOmission(ContextOmissionReason.TranscriptGap, knownGaps));
            return result;
        }

        bool Fits(IReadOnlyList<TranscriptContextEntry> entries, PartialSegment? partial,
            IReadOnlyList<ContextOmission> omitted, bool includeGapDetails = true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<ContextGapEvidence> gaps = includeGapDetails ? boundedGaps : [];
            int count = counter.CountInputTokens(request, profile, settings.Generation, entries, partial, omitted, gaps);
            if (count < 0) throw new InvalidOperationException("The token counter returned an invalid count.");
            return count <= request.Budget.InputTokens;
        }
    }

    private static long Revision(TranscriptEvent item) => item switch
    {
        FinalSegment final => final.Revision.Value,
        FinalAmendment amendment => amendment.Revision.Value,
        _ => throw new ArgumentException("A finalized revision is required.", nameof(item))
    };

    private static ImmutableArray<TimelineInterval> Intervals(TranscriptEvent item) => item switch
    {
        FinalSegment final => final.Intervals,
        FinalAmendment amendment => amendment.Intervals,
        _ => throw new ArgumentException("A finalized revision is required.", nameof(item))
    };

    private static TranscriptContextEntry ContextEntry(CommittedTranscriptEntry entry) =>
        new(new CitationId(string.Create(CultureInfo.InvariantCulture, $"t-{entry.CommitVersion.Value}")),
            entry.CommitVersion, entry.Write.Event);

    private static int CompareRecency(ContextCandidate left, ContextCandidate right)
    {
        int result = right.EndOffset.CompareTo(left.EndOffset);
        if (result != 0) return result;
        result = left.Source.SourceId.Value.CompareTo(right.Source.SourceId.Value);
        if (result != 0) return result;
        result = left.Segment.Value.CompareTo(right.Segment.Value);
        if (result != 0) return result;
        return left.Source.StreamEpoch.Value.CompareTo(right.Source.StreamEpoch.Value);
    }

    private static int CompareChronology(TranscriptContextEntry left, TranscriptContextEntry right)
    {
        int result = Intervals(left.FinalEvent)[0].Start.Offset.Value.CompareTo(
            Intervals(right.FinalEvent)[0].Start.Offset.Value);
        if (result != 0) return result;
        result = left.FinalEvent.Header.Source.SourceId.Value.CompareTo(right.FinalEvent.Header.Source.SourceId.Value);
        if (result != 0) return result;
        var leftSegment = left.FinalEvent is FinalSegment leftFinal ? leftFinal.SegmentId : ((FinalAmendment)left.FinalEvent).SegmentId;
        var rightSegment = right.FinalEvent is FinalSegment rightFinal ? rightFinal.SegmentId : ((FinalAmendment)right.FinalEvent).SegmentId;
        result = leftSegment.Value.CompareTo(rightSegment.Value);
        if (result != 0) return result;
        return left.FinalEvent.Header.Source.StreamEpoch.Value.CompareTo(right.FinalEvent.Header.Source.StreamEpoch.Value);
    }

    private sealed record ContextCandidate(CommittedTranscriptEntry? Committed, PartialSegment? Partial)
    {
        public SourceIdentity Source => Committed?.Write.Event.Header.Source ?? Partial!.Header.Source;
        public SegmentId Segment => Committed?.Write.Event switch
        {
            FinalSegment final => final.SegmentId,
            FinalAmendment amendment => amendment.SegmentId,
            _ => Partial!.SegmentId
        };
        public long EndOffset => Committed is { } entry
            ? Intervals(entry.Write.Event)[^1].End.Offset.Value
            : Partial!.Interval.End.Offset.Value;
    }
}
