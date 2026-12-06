using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Context;

public sealed class FrozenTranscriptContextAssemblerTests
{
    private static readonly SessionId Session = new(Id(1));
    private static readonly TimelineEpochId Timeline = new(Id(2));
    private static readonly SourceIdentity Microphone = Source(1, 0);
    private static readonly SourceIdentity Playback = Source(2, 0);
    private static readonly SourceIdentity MicrophoneNextEpoch = Source(1, 1);
    private static readonly ProfileVersionId Version = new(Id(3));
    private static readonly GenerationConfiguration Generation = new(
        new ProviderConfigurationReference("fixture-provider", "configuration-1"), "fixture-model", "capability-1");

    [Fact]
    public async Task ExactCutoffSelectsLatestScopedRevisionsWithoutRevivingPreBoundaryText()
    {
        var first = Final(Microphone, 1, 1, 1, 0, 5, "old");
        var previous = Final(Microphone, 2, 2, 1, 15, 20, "old revision");
        var spanning = Amendment(Microphone, 3, 2, 2, 1, 5, 20, "spans boundary");
        var micFinal = Final(Microphone, 4, 3, 1, 25, 30, "mic");
        var remoteFinal = Final(Playback, 5, 3, 1, 31, 35, "remote");
        var newEpochFinal = Final(MicrophoneNextEpoch, 6, 3, 1, 36, 40, "new epoch");
        var gap = new TranscriptGap(Header(Playback, 7), Interval(41, 45), GapReason.QueueOverflow, TimingCertainty.Exact);
        var entries = new List<CommittedTranscriptEntry>
        {
            Entry(1, first), Entry(2, previous), Entry(3, spanning), Entry(4, micFinal),
            Entry(5, remoteFinal), Entry(6, newEpochFinal), Entry(7, gap)
        };
        var frozen = Snapshot(entries);
        var provisional = Partial(Playback, 8, 4, 45, 50, "provisional");
        var request = Request(cutoff: 7, contextStart: 10);
        var profile = Profile();
        var counter = new NonAdditiveCounter();
        var assembler = new FrozenTranscriptContextAssembler(frozen, profile, counter, provisional, includeProvisional: true);

        ContextSnapshot firstSnapshot = await assembler.BuildAsync(request, CancellationToken.None);
        ContextSnapshot repeated = await assembler.BuildAsync(request, CancellationToken.None);
        entries.Clear();

        Assert.Equal(new TranscriptEvent[] { micFinal, remoteFinal, newEpochFinal },
            firstSnapshot.Transcript.Select(item => item.FinalEvent));
        Assert.Equal(new long[] { 4, 5, 6 }, firstSnapshot.Transcript.Select(item => item.CommitVersion.Value));
        Assert.Equal(firstSnapshot.Transcript.Select(item => item.CitationId.Value),
            repeated.Transcript.Select(item => item.CitationId.Value));
        Assert.Equal(3, firstSnapshot.Transcript.Select(item => item.CitationId.Value).Distinct().Count());
        Assert.Equal(2, Omitted(firstSnapshot, ContextOmissionReason.BeforeContextBoundary));
        Assert.Equal(1, Omitted(firstSnapshot, ContextOmissionReason.TranscriptGap));
        Assert.True(counter.SawGapOmission);
        Assert.Same(provisional, firstSnapshot.Provisional);
        Assert.Equal(7, frozen.Entries.Length);
        Assert.Equal(Version, firstSnapshot.Request.ProfileVersionId);
        Assert.Same(Generation, firstSnapshot.Generation);
        Assert.True(counter.CountInputTokens(request, profile, Generation, firstSnapshot.Transcript,
            firstSnapshot.Provisional, firstSnapshot.Omissions, firstSnapshot.Gaps) <= request.Budget.InputTokens);
    }

    [Fact]
    public async Task GapOmissionsIncludeIntervalsSpanningOrTouchingTheClearBoundary()
    {
        var spanning = new TranscriptGap(Header(Microphone, 1), Interval(5, 15), GapReason.QueueOverflow, TimingCertainty.Unknown);
        var boundaryMarker = new TranscriptGap(Header(Playback, 2), Interval(10, 10), GapReason.DeviceUnavailable, TimingCertainty.Unknown);
        var before = new TranscriptGap(Header(Microphone, 3), Interval(1, 5), GapReason.CaptureFailure, TimingCertainty.Unknown);
        var frozen = Snapshot([Entry(1, spanning), Entry(2, boundaryMarker), Entry(3, before)]);
        var assembler = new FrozenTranscriptContextAssembler(frozen, Profile(), new NonAdditiveCounter());

        ContextSnapshot context = await assembler.BuildAsync(Request(cutoff: 3, contextStart: 10), CancellationToken.None);

        Assert.Empty(context.Transcript);
        Assert.Equal(2, Omitted(context, ContextOmissionReason.TranscriptGap));
        Assert.Equal(0, context.GapDetailsOmitted);
        Assert.Equal(2, context.Gaps.Length);
        var clipped = context.Gaps[0];
        Assert.Equal(1, clipped.CommitVersion.Value);
        Assert.Equal(Microphone, clipped.Source);
        Assert.Equal(10, clipped.Interval.Start.Offset.Value);
        Assert.Equal(15, clipped.Interval.End.Offset.Value);
        Assert.Equal(GapReason.QueueOverflow, clipped.Reason);
        Assert.Equal(TimingCertainty.Unknown, clipped.Certainty);
        Assert.True(clipped.IsStartClipped);
        var point = context.Gaps[1];
        Assert.Equal(Playback, point.Source);
        Assert.Equal(GapReason.DeviceUnavailable, point.Reason);
        Assert.Equal(10, point.Interval.Start.Offset.Value);
        Assert.Equal(10, point.Interval.End.Offset.Value);
        Assert.False(point.IsStartClipped);
        Assert.Equal(5, spanning.Interval.Start.Offset.Value);
        Assert.Equal(3, frozen.Entries.Length);
    }

    [Fact]
    public async Task GapDetailsAreBoundedWithoutLosingTheTotalCount()
    {
        var entries = Enumerable.Range(1, 260).Select(number => Entry(number,
            new TranscriptGap(Header(number % 2 == 0 ? Playback : Microphone, number),
                Interval(number, number + 1), GapReason.TransportDisconnected, TimingCertainty.Estimated))).ToArray();
        var frozen = Snapshot(entries);
        var assembler = new FrozenTranscriptContextAssembler(frozen, Profile(), new NonAdditiveCounter());

        var result = await assembler.BuildAsync(Request(cutoff: 260), CancellationToken.None);

        Assert.Equal(260, Omitted(result, ContextOmissionReason.TranscriptGap));
        Assert.Equal(256, result.Gaps.Length);
        Assert.Equal(4, result.GapDetailsOmitted);
        Assert.Equal(5, result.Gaps[0].CommitVersion.Value);
        Assert.Equal(260, result.Gaps[^1].CommitVersion.Value);
        Assert.All(result.Gaps, gap => Assert.Equal(TimingCertainty.Estimated, gap.Certainty));
        Assert.Equal(entries, frozen.Entries);
    }

    [Fact]
    public async Task GapDetailsAreCountedForCandidatesAndCannotBeSilentlyDroppedToFit()
    {
        var gap = new TranscriptGap(Header(Microphone, 1), Interval(5, 15), GapReason.QueueOverflow, TimingCertainty.Exact);
        var frozen = Snapshot([Entry(1, gap)]);
        var counter = new GapCostCounter();
        var assembler = new FrozenTranscriptContextAssembler(frozen, Profile(), counter);

        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.BuildAsync(
            Request(cutoff: 1, contextStart: 10, inputTokens: 40), CancellationToken.None));
        Assert.Contains(counter.GapCounts, count => count == 0);
        Assert.Contains(counter.GapCounts, count => count == 1);

        ContextSnapshot result = await assembler.BuildAsync(
            Request(cutoff: 1, contextStart: 10, inputTokens: 100), CancellationToken.None);
        Assert.Single(result.Gaps);
        Assert.Equal(1, counter.GapCounts[^1]);
        Assert.Equal(1, Omitted(result, ContextOmissionReason.TranscriptGap));
        Assert.True(result.Gaps[0].IsStartClipped);
    }

    [Fact]
    public async Task BudgetCountsFullRequestAndFavorsMostRecentSpeechOverLateAmendment()
    {
        var old = Final(Microphone, 1, 1, 1, 10, 20, "a");
        var recent = Final(Playback, 2, 2, 1, 50, 60, "b");
        var lateAmendment = Amendment(Microphone, 3, 1, 2, 1, 10, 20, "c");
        var frozen = Snapshot([Entry(1, old), Entry(2, recent), Entry(3, lateAmendment)]);
        var request = Request(cutoff: 3, inputTokens: 15, outputTokens: 10);
        var profile = Profile();
        var counter = new NonAdditiveCounter();
        var assembler = new FrozenTranscriptContextAssembler(frozen, profile, counter);

        ContextSnapshot context = await assembler.BuildAsync(request, CancellationToken.None);

        Assert.Same(recent, Assert.Single(context.Transcript).FinalEvent);
        Assert.Equal(1, Omitted(context, ContextOmissionReason.TokenBudget));
        Assert.Equal(3, frozen.Entries.Length);
        Assert.True(counter.CountInputTokens(request, profile, Generation, context.Transcript,
            context.Provisional, context.Omissions, context.Gaps) <= request.Budget.InputTokens);
        Assert.Equal(10, context.Request.Budget.OutputTokens);
    }

    [Fact]
    public async Task FullCandidateCanFitEvenWhenTheEmptyOmittedCandidateDoesNot()
    {
        var final = Final(Microphone, 1, 1, 1, 10, 20, "a");
        var assembler = new FrozenTranscriptContextAssembler(Snapshot([Entry(1, final)]),
            Profile(), new OmissionHeavyCounter());

        ContextSnapshot context = await assembler.BuildAsync(Request(cutoff: 1, inputTokens: 10), CancellationToken.None);

        Assert.Same(final, Assert.Single(context.Transcript).FinalEvent);
        Assert.Equal(0, Omitted(context, ContextOmissionReason.TokenBudget));
    }

    [Fact]
    public async Task FullCandidateCanFitWhenEverySingleCandidateWithOmissionsDoesNot()
    {
        var first = Final(Microphone, 1, 1, 1, 10, 20, "a");
        var second = Final(Playback, 2, 2, 1, 30, 40, "b");
        var assembler = new FrozenTranscriptContextAssembler(Snapshot([Entry(1, first), Entry(2, second)]),
            Profile(), new DisappearingOmissionCounter());

        ContextSnapshot context = await assembler.BuildAsync(Request(cutoff: 2, inputTokens: 55), CancellationToken.None);

        Assert.Equal(new TranscriptEvent[] { first, second }, context.Transcript.Select(item => item.FinalEvent));
        Assert.Equal(0, Omitted(context, ContextOmissionReason.TokenBudget));
    }

    [Fact]
    public async Task OverlappingSegmentsArePresentedInStartTimeOrder()
    {
        var longest = Final(Microphone, 1, 1, 1, 10, 100, "a");
        var second = Final(Playback, 2, 2, 1, 20, 40, "b");
        var third = Final(MicrophoneNextEpoch, 3, 3, 1, 30, 50, "c");
        var assembler = new FrozenTranscriptContextAssembler(Snapshot([Entry(1, longest), Entry(2, second), Entry(3, third)]),
            Profile(), new NonAdditiveCounter());

        ContextSnapshot context = await assembler.BuildAsync(Request(cutoff: 3), CancellationToken.None);

        Assert.Equal(new TranscriptEvent[] { longest, second, third }, context.Transcript.Select(item => item.FinalEvent));
    }

    [Fact]
    public async Task MostRecentProvisionalWinsWhenBudgetFitsOneItem()
    {
        var olderFinal = Final(Microphone, 1, 1, 1, 10, 20, "a");
        var newestDraft = Partial(Playback, 2, 2, 30, 40, "p");
        var assembler = new FrozenTranscriptContextAssembler(Snapshot([Entry(1, olderFinal)]),
            Profile(), new NonAdditiveCounter(), newestDraft, includeProvisional: true);

        ContextSnapshot context = await assembler.BuildAsync(Request(cutoff: 1, inputTokens: 15), CancellationToken.None);

        Assert.Empty(context.Transcript);
        Assert.Same(newestDraft, context.Provisional);
        Assert.Equal(1, Omitted(context, ContextOmissionReason.TokenBudget));
    }

    [Fact]
    public async Task LongTranscriptKeepsRecentEvidenceAndReportsTheOmittedSegments()
    {
        var entries = Enumerable.Range(1, 128)
            .Select(number => Entry(number, Final(Microphone, number, number, 1,
                number * 10L, number * 10L + 5, "a"))).ToArray();
        var frozen = Snapshot(entries);
        var profile = Profile();
        var request = Request(cutoff: entries.Length);
        var counter = new NonAdditiveCounter();
        var assembler = new FrozenTranscriptContextAssembler(frozen, profile, counter);

        ContextSnapshot context = await assembler.BuildAsync(request, CancellationToken.None);

        Assert.NotEmpty(context.Transcript);
        Assert.True(context.Transcript.Length < entries.Length);
        Assert.Equal(entries.Length, context.Transcript[^1].CommitVersion.Value);
        Assert.Equal(entries.Length - context.Transcript.Length, Omitted(context, ContextOmissionReason.TokenBudget));
        Assert.True(counter.CountInputTokens(request, profile, Generation, context.Transcript,
            context.Provisional, context.Omissions, context.Gaps) <= request.Budget.InputTokens);
        Assert.Equal(entries, frozen.Entries);
    }

    [Fact]
    public async Task ForeignTimelineGapFailsRatherThanHidingMissingCoverage()
    {
        var otherTimeline = new TimelineEpochId(Id(93));
        var interval = new TimelineInterval(new TimelinePosition(otherTimeline, new SessionOffset(1)),
            new TimelinePosition(otherTimeline, new SessionOffset(2)));
        var gap = new TranscriptGap(Header(Microphone, 1), interval, GapReason.CaptureFailure, TimingCertainty.Unknown);
        var assembler = new FrozenTranscriptContextAssembler(Snapshot([Entry(1, gap)]), Profile(), new NonAdditiveCounter());

        await Assert.ThrowsAsync<ArgumentException>(() => assembler.BuildAsync(Request(cutoff: 1), CancellationToken.None));
    }

    [Fact]
    public async Task EmptyTranscriptAndExplicitProvisionalPolicyRemainSeparate()
    {
        var frozen = Snapshot([]);
        var request = Request(cutoff: 0);
        var provisional = Partial(Microphone, 1, 1, 10, 20, "draft");
        var included = new FrozenTranscriptContextAssembler(frozen, Profile(), new NonAdditiveCounter(),
            provisional, includeProvisional: true);
        var excluded = new FrozenTranscriptContextAssembler(frozen, Profile(), new NonAdditiveCounter(),
            provisional, includeProvisional: false);

        ContextSnapshot withDraft = await included.BuildAsync(request, CancellationToken.None);
        ContextSnapshot withoutDraft = await excluded.BuildAsync(request, CancellationToken.None);
        ContextSnapshot constrained = await included.BuildAsync(Request(cutoff: 0, inputTokens: 10), CancellationToken.None);

        Assert.Empty(withDraft.Transcript);
        Assert.Same(provisional, withDraft.Provisional);
        Assert.Null(withoutDraft.Provisional);
        Assert.Equal(1, Omitted(withoutDraft, ContextOmissionReason.ProvisionalExcluded));
        Assert.Null(constrained.Provisional);
        Assert.Equal(1, Omitted(constrained, ContextOmissionReason.ProvisionalExcluded));
        Assert.Equal(0, frozen.CommitVersion.Value);
    }

    [Fact]
    public async Task ProvisionalForFinalizedSegmentCannotRestoreClearedContent()
    {
        var final = Final(Microphone, 1, 1, 2, 0, 5, "final");
        var oldDraft = Partial(Microphone, 2, 1, 12, 15, "old draft");
        var request = Request(cutoff: 1, contextStart: 10);
        var assembler = new FrozenTranscriptContextAssembler(Snapshot([Entry(1, final)]),
            Profile(), new NonAdditiveCounter(), oldDraft, includeProvisional: true);

        ContextSnapshot context = await assembler.BuildAsync(request, CancellationToken.None);

        Assert.Empty(context.Transcript);
        Assert.Null(context.Provisional);
        Assert.Equal(1, Omitted(context, ContextOmissionReason.BeforeContextBoundary));
        Assert.Equal(1, Omitted(context, ContextOmissionReason.ProvisionalExcluded));
    }

    [Fact]
    public async Task RejectsWrongCutoffSessionProfileBudgetAndTimeline()
    {
        var final = Final(Microphone, 1, 1, 1, 10, 20, "a");
        var frozen = Snapshot([Entry(1, final)]);
        var assembler = new FrozenTranscriptContextAssembler(frozen, Profile(), new NonAdditiveCounter());
        await Assert.ThrowsAsync<ArgumentException>(() => assembler.BuildAsync(Request(cutoff: 0), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => assembler.BuildAsync(Request(cutoff: 1, session: new SessionId(Id(90))), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => assembler.BuildAsync(Request(cutoff: 1, version: new ProfileVersionId(Id(91))), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => assembler.BuildAsync(Request(cutoff: 1, inputTokens: 101), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => assembler.BuildAsync(Request(cutoff: 1, outputTokens: 21), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => assembler.BuildAsync(Request(cutoff: 1, timeline: new TimelineEpochId(Id(92))), CancellationToken.None));
    }

    [Fact]
    public async Task RejectsFixedInputThatExhaustsBudgetAndHonorsCancellation()
    {
        var assembler = new FrozenTranscriptContextAssembler(Snapshot([]), Profile(), new NonAdditiveCounter());
        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.BuildAsync(Request(cutoff: 0, inputTokens: 1), CancellationToken.None));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => assembler.BuildAsync(Request(cutoff: 0), cancellation.Token));
    }

    [Fact]
    public async Task CountingRunsOffTheCallingThread()
    {
        var counter = new ThreadRecordingCounter();
        var assembler = new FrozenTranscriptContextAssembler(Snapshot([]), Profile(), counter);
        int callerThread = await Task.Factory.StartNew(async () =>
        {
            int thread = Environment.CurrentManagedThreadId;
            await assembler.BuildAsync(Request(cutoff: 0), CancellationToken.None);
            return thread;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        Assert.NotEqual(0, counter.ThreadId);
        Assert.NotEqual(callerThread, counter.ThreadId);
    }

    private static int Omitted(ContextSnapshot snapshot, ContextOmissionReason reason) =>
        snapshot.Omissions.Where(item => item.Reason == reason).Sum(item => item.Count);

    private static AssistanceProfileVersion Profile()
    {
        var mode = new AssistanceModelSettings(Generation, new TokenBudget(100, 20), contextLimit: 120, outputLimit: 20);
        var settings = new AssistanceProfileSettings("B", "", "", null, mode, mode);
        return new AssistanceProfileVersion(new AssistanceProfileId(Id(4)), Version, 1, settings, DateTimeOffset.UnixEpoch);
    }

    private static AssistRequest Request(long cutoff, long contextStart = 0, int inputTokens = 100, int outputTokens = 20,
        SessionId? session = null, ProfileVersionId? version = null, TimelineEpochId? timeline = null) =>
        new(ContractVersion.Current, new AnswerFence(session ?? Session, new ContextEpoch(0), new RequestId(Id(5))),
            AssistAction.AnswerQuestion, version ?? Version, new TranscriptCommitVersion(cutoff),
            new TimelinePosition(timeline ?? Timeline, new SessionOffset(contextStart)), AssistOutputProfile.Concise,
            new TokenBudget(inputTokens, outputTokens), "en", "Q");

    private static SessionSnapshot Snapshot(IEnumerable<CommittedTranscriptEntry> entries)
    {
        var copy = entries.ToArray();
        return new SessionSnapshot(ContractVersion.Current, Session,
            new TranscriptCommitVersion(copy.Length == 0 ? 0 : copy[^1].CommitVersion.Value), copy);
    }

    private static CommittedTranscriptEntry Entry(long version, TranscriptEvent item) =>
        new(new TranscriptCommitVersion(version), new TranscriptWrite(ContractVersion.Current, item));

    private static SourceIdentity Source(int source, int epoch) => new(Session, new SourceId(Id(100 + source)), new StreamEpoch(epoch));
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
    private static TimelineInterval Interval(long start, long end) => new(Position(start), Position(end));
    private static TranscriptEventHeader Header(SourceIdentity source, int id) =>
        new(ContractVersion.Current, source, new EventId(Id(200 + id)), new EventSequence(id));
    private static SegmentId Segment(int id) => new(Id(300 + id));
    private static FinalSegment Final(SourceIdentity source, int id, int segment, int revision, long start, long end, string text) =>
        new(Header(source, id), Segment(segment), new SegmentRevision(revision), [Interval(start, end)], TimingCertainty.Exact, text);
    private static FinalAmendment Amendment(SourceIdentity source, int id, int segment, int revision, int amends, long start, long end, string text) =>
        new(Header(source, id), Segment(segment), new SegmentRevision(revision), new SegmentRevision(amends), [Interval(start, end)], TimingCertainty.Exact, text);
    private static PartialSegment Partial(SourceIdentity source, int id, int segment, long start, long end, string text) =>
        new(Header(source, id), Segment(segment), new SegmentRevision(1), Interval(start, end), text);

    private sealed class NonAdditiveCounter : ITranscriptContextTokenCounter
    {
        public bool SawGapOmission { get; private set; }

        public int CountInputTokens(AssistRequest request, AssistanceProfileVersion profile, GenerationConfiguration generation,
            IReadOnlyList<TranscriptContextEntry> transcript, PartialSegment? provisional, IReadOnlyList<ContextOmission> omissions, IReadOnlyList<ContextGapEvidence> gaps)
        {
            SawGapOmission |= omissions.Any(item => item.Reason == ContextOmissionReason.TranscriptGap);
            int count = 5 + profile.Settings.Behavior.Length + (request.Question?.Length ?? 0);
            count += transcript.Sum(item => item.CitationId.Value.Length + 1 + Text(item.FinalEvent).Length);
            count += transcript.Count > 1 ? 7 : 0;
            count += provisional is null ? 0 : 4 + provisional.Text.Length;
            count += omissions.Count * 3;
            return count;
        }

        private static string Text(TranscriptEvent item) => item switch
        {
            FinalSegment final => final.Text,
            FinalAmendment amendment => amendment.Text,
            _ => throw new ArgumentException("Expected a finalized transcript revision.", nameof(item))
        };
    }

    private sealed class OmissionHeavyCounter : ITranscriptContextTokenCounter
    {
        public int CountInputTokens(AssistRequest request, AssistanceProfileVersion profile, GenerationConfiguration generation,
            IReadOnlyList<TranscriptContextEntry> transcript, PartialSegment? provisional, IReadOnlyList<ContextOmission> omissions, IReadOnlyList<ContextGapEvidence> gaps) =>
            2 + transcript.Count + (omissions.Any(item => item.Reason == ContextOmissionReason.TokenBudget) ? 100 : 0);
    }

    private sealed class DisappearingOmissionCounter : ITranscriptContextTokenCounter
    {
        public int CountInputTokens(AssistRequest request, AssistanceProfileVersion profile, GenerationConfiguration generation,
            IReadOnlyList<TranscriptContextEntry> transcript, PartialSegment? provisional, IReadOnlyList<ContextOmission> omissions, IReadOnlyList<ContextGapEvidence> gaps) =>
            2 + transcript.Count * 10 + (omissions.Any(item => item.Reason == ContextOmissionReason.TokenBudget) ? 50 : 0);
    }

    private sealed class GapCostCounter : ITranscriptContextTokenCounter
    {
        public List<int> GapCounts { get; } = [];
        public int CountInputTokens(AssistRequest request, AssistanceProfileVersion profile, GenerationConfiguration generation,
            IReadOnlyList<TranscriptContextEntry> transcript, PartialSegment? provisional, IReadOnlyList<ContextOmission> omissions,
            IReadOnlyList<ContextGapEvidence> gaps)
        {
            GapCounts.Add(gaps.Count);
            return 5 + gaps.Count * 50;
        }
    }

    private sealed class ThreadRecordingCounter : ITranscriptContextTokenCounter
    {
        public int ThreadId { get; private set; }

        public int CountInputTokens(AssistRequest request, AssistanceProfileVersion profile, GenerationConfiguration generation,
            IReadOnlyList<TranscriptContextEntry> transcript, PartialSegment? provisional, IReadOnlyList<ContextOmission> omissions, IReadOnlyList<ContextGapEvidence> gaps)
        {
            ThreadId = Environment.CurrentManagedThreadId;
            return 1;
        }
    }
}
