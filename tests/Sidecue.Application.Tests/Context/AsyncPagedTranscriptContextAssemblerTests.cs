using System.Collections.Immutable;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Context;

public sealed class AsyncPagedTranscriptContextAssemblerTests
{
    private static readonly SessionId Session = new(Id(1));
    private static readonly TimelineEpochId Timeline = new(Id(2));
    private static readonly SourceIdentity Source = new(Session, new SourceId(Id(3)), new StreamEpoch(0));
    private static readonly ProfileVersionId ProfileId = new(Id(4));
    private static readonly GenerationConfiguration Generation = new(new ProviderConfigurationReference("synthetic", "fixture"), "model", "capability");
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ExactFitPublishesOnlyCountedCandidateAfterSnapshotDisposal()
    {
        var entries = new[] { Entry(1, Final(1, 1, 12, 20, "first")), Entry(2, new TranscriptGap(Header(2), Interval(5, 15), GapReason.QueueOverflow, TimingCertainty.Estimated)), Entry(3, Amendment(3, 1, 2, 1, 12, 20, "amended")) };
        var snapshot = new FixtureSnapshot(entries, 3);
        var profile = Profile();
        var seen = new List<ContextSnapshot>();
        var counter = new Counter((candidate, actualProfile, _) =>
        {
            Assert.True(snapshot.Disposed);
            Assert.Same(profile, actualProfile);
            seen.Add(candidate);
            return Task.FromResult(40);
        });
        var request = Request(3, start: 10, budget: 40);
        var assembler = Assembler(() => snapshot, profile, counter);

        ContextFitResult result = await assembler.BuildAsync(request, TestToken);

        Assert.Equal(ContextFitOutcome.Fitted, result.Outcome);
        Assert.Null(result.Error);
        Assert.Single(seen);
        Assert.Same(seen[0], result.Snapshot);
        var fitted = Assert.IsType<ContextSnapshot>(result.Snapshot);
        Assert.Equal(3, Assert.Single(fitted.Transcript).CommitVersion.Value);
        Assert.Equal("t-3", fitted.Transcript[0].CitationId.Value);
        Assert.Equal(request.Fence, fitted.Fence);
        Assert.Equal(3, fitted.TranscriptVersion.Value);
        Assert.Equal(20, fitted.Request.Budget.OutputTokens);
        Assert.True(Assert.Single(fitted.Gaps).IsStartClipped);
        Assert.Equal(1, fitted.Omissions.Single(o => o.Reason == ContextOmissionReason.TranscriptGap).Count);
        Assert.DoesNotContain("amended", result.ToString());
    }

    [Fact]
    public async Task TrimsOnlyAfterCountingTheCompleteUnmeasuredCandidate()
    {
        var entries = new[] { Entry(1, Final(1, 1, 1, 3, "one")), Entry(2, Final(2, 2, 4, 6, "two")), Entry(3, Final(3, 3, 7, 9, "three")), Entry(4, Final(4, 4, 10, 12, "four")) };
        var seen = new List<ContextSnapshot>();
        var counter = new Counter((candidate, _, _) => { seen.Add(candidate); return Task.FromResult(candidate.Transcript.Length * 20); });
        var result = await Assembler(() => new FixtureSnapshot(entries, 4), Profile(), counter).BuildAsync(Request(4, budget: 40), TestToken);
        Assert.Equal(ContextFitOutcome.Fitted, result.Outcome);
        var actual = Assert.IsType<ContextSnapshot>(result.Snapshot);
        Assert.Equal(4, seen[0].Transcript.Length);
        Assert.Contains(seen, s => ReferenceEquals(s, actual));
        Assert.Equal(new long[] { 3, 4 }, actual.Transcript.Select(e => e.CommitVersion.Value));
        Assert.Equal(2, actual.Omissions.Single(o => o.Reason == ContextOmissionReason.TokenBudget).Count);
        Assert.InRange(seen.Count, 2, 8);
    }

    [Fact]
    public async Task ExhaustionAndTypedCounterFailureDoNotPublishDraft()
    {
        var entries = new[] { Entry(1, Final(1, 1, 1, 3, "private")) };
        var exhausted = await Assembler(() => new FixtureSnapshot(entries, 1), Profile(), new Counter((_, _, _) => Task.FromResult(101)))
            .BuildAsync(Request(1), TestToken);
        Assert.Equal(ContextFitOutcome.Exhausted, exhausted.Outcome);
        Assert.Null(exhausted.Snapshot);
        var failed = await Assembler(() => new FixtureSnapshot(entries, 1), Profile(),
            new Counter((_, _, _) => Task.FromException<int>(new ContextTokenCountException(EventErrorCategory.ProviderRateLimit))))
            .BuildAsync(Request(1), TestToken);
        Assert.Equal(ContextFitOutcome.CounterFailed, failed.Outcome);
        Assert.Equal(EventErrorCategory.ProviderRateLimit, failed.Error);
        Assert.Null(failed.Snapshot);
        Assert.DoesNotContain("private", failed.ToString());
    }

    [Fact]
    public async Task EmptyAndUnavailableOrWrongProfileAreExplicit()
    {
        var empty = await Assembler(() => new FixtureSnapshot([], 0), Profile(), new Counter((_, _, _) => Task.FromResult(1)))
            .BuildAsync(Request(0), TestToken);
        Assert.Equal(ContextFitOutcome.Fitted, empty.Outcome);
        Assert.Empty(Assert.IsType<ContextSnapshot>(empty.Snapshot).Transcript);
        int calls = 0;
        var counter = new Counter((_, _, _) => { calls++; return Task.FromResult(1); });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Assembler(() => new FixtureSnapshot([], 0), null, counter).BuildAsync(Request(0), TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Assembler(() => new FixtureSnapshot([], 0), Profile(new ProfileVersionId(Id(90))), counter).BuildAsync(Request(0), TestToken));
        var absent = new TranscriptPageReducer(new FixtureReader(() => null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AsyncPagedTranscriptContextAssembler(absent, new ProfileStore(Profile()), counter).BuildAsync(Request(1), TestToken));
        var inconsistent = Assembler(() => new FixtureSnapshot([], 0), Profile(), counter);
        await Assert.ThrowsAsync<InvalidOperationException>(() => inconsistent.BuildAsync(Request(0, session: new SessionId(Id(91))), TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => inconsistent.BuildAsync(Request(1), TestToken));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task MoreThan4096AmendmentsPreserveCutoffAndCitation()
    {
        var entries = new List<CommittedTranscriptEntry> { Entry(1, Final(1, 1, 10, 20, "original")) };
        for (int n = 2; n <= 4097; n++) entries.Add(Entry(n, Amendment(n, 1, n, n - 1, 10, 20, "revision")));
        var counter = new Counter((snapshot, _, _) => Task.FromResult(snapshot.Transcript.Length));
        var request = Request(4097);
        var result = await Assembler(() => new FixtureSnapshot(entries.ToArray(), 4097), Profile(), counter).BuildAsync(request, TestToken);
        var fitted = Assert.IsType<ContextSnapshot>(result.Snapshot);
        Assert.Equal(ContextFitOutcome.Fitted, result.Outcome);
        Assert.Equal(4097, Assert.Single(fitted.Transcript).CommitVersion.Value);
        Assert.Equal("t-4097", fitted.Transcript[0].CitationId.Value);
        Assert.Equal(request.Fence, fitted.Fence);
    }

    [Fact]
    public async Task CancellationKeepsCounterAdmissionUntilUncooperativeWorkSettles()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        int opens = 0;
        var counter = new Counter((_, _, _) => { Interlocked.Increment(ref calls); entered.TrySetResult(); return release.Task; });
        var assembler = Assembler(() => { Interlocked.Increment(ref opens); return new FixtureSnapshot([], 0); }, Profile(), counter);
        using var cancellation = new CancellationTokenSource();
        try
        {
            Task<ContextFitResult> pending = assembler.BuildAsync(Request(0), cancellation.Token);
            await entered.Task.WaitAsync(TestToken);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), TestToken));
            var busy = await assembler.BuildAsync(Request(0), TestToken);
            Assert.Equal(ContextFitOutcome.Busy, busy.Outcome);
            Assert.Null(busy.Snapshot);
            Assert.Equal(1, calls);
            Assert.Equal(1, opens);
        }
        finally { release.TrySetResult(1); }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        ContextFitResult recovered;
        do
        {
            recovered = await assembler.BuildAsync(Request(0), deadline.Token);
            if (recovered.Outcome == ContextFitOutcome.Busy) await Task.Delay(10, deadline.Token);
        }
        while (recovered.Outcome == ContextFitOutcome.Busy);
        Assert.Equal(ContextFitOutcome.Fitted, recovered.Outcome);
        Assert.NotNull(recovered.Snapshot);
        Assert.Equal(2, opens);
    }

    [Fact]
    public async Task ProvisionalRequiresExplicitPermissionAndCapturesTheSuppliedRevision()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Partial(1, 8, 3, 11, 20, "synthetic revision three");
        PartialSegment current = first;
        var snapshot = new FixtureSnapshot([], 0);
        var assembler = Assembler(() => snapshot, Profile(), new Counter((candidate, _, _) =>
        {
            Assert.True(snapshot.Disposed);
            Assert.Same(first, candidate.Provisional);
            entered.TrySetResult();
            return release.Task;
        }));
        Task<ContextFitResult> pending = assembler.BuildAsync(Request(0, start: 10), current, true, TestToken);
        await entered.Task.WaitAsync(TestToken);
        current = Partial(2, 8, 4, 11, 21, "synthetic revision four");
        release.TrySetResult(1);
        var fitted = Assert.IsType<ContextSnapshot>((await pending).Snapshot);
        Assert.Same(first, fitted.Provisional);
        Assert.Equal(3, fitted.Provisional!.Revision.Value);
        Assert.NotEqual(current.Revision, fitted.Provisional.Revision);
        Assert.Empty(fitted.Transcript);

        var immediate = new Counter((_, _, _) => Task.FromResult(1));
        var noPartial = await Assembler(() => new FixtureSnapshot([], 0), Profile(), immediate)
            .BuildAsync(Request(0), TestToken);
        Assert.Null(Assert.IsType<ContextSnapshot>(noPartial.Snapshot).Provisional);
        var declined = await Assembler(() => new FixtureSnapshot([], 0), Profile(), immediate)
            .BuildAsync(Request(0), first, false, TestToken);
        var excluded = Assert.IsType<ContextSnapshot>(declined.Snapshot);
        Assert.Null(excluded.Provisional);
        Assert.Equal(1, Assert.Single(excluded.Omissions, o => o.Reason == ContextOmissionReason.ProvisionalExcluded).Count);
    }

    [Fact]
    public async Task ProvisionalHonorsClearAndNeverRevivesAFinalizedSegment()
    {
        var counter = new Counter((_, _, _) => Task.FromResult(1));
        foreach ((long start, long end) in new[] { (1L, 9L), (5L, 11L) })
        {
            var result = await Assembler(() => new FixtureSnapshot([], 0), Profile(), counter)
                .BuildAsync(Request(0, start: 10), Partial(1, 8, 1, start, end, "excluded"), true, TestToken);
            var context = Assert.IsType<ContextSnapshot>(result.Snapshot);
            Assert.Null(context.Provisional);
            Assert.Equal(1, Assert.Single(context.Omissions, o => o.Reason == ContextOmissionReason.ProvisionalExcluded).Count);
        }
        var atBoundary = Partial(1, 8, 2, 10, 15, "boundary");
        var allowed = await Assembler(() => new FixtureSnapshot([], 0), Profile(), counter)
            .BuildAsync(Request(0, start: 10), atBoundary, true, TestToken);
        Assert.Same(atBoundary, Assert.IsType<ContextSnapshot>(allowed.Snapshot).Provisional);

        var final = Final(1, 8, 12, 20, "old final");
        var crossing = Amendment(2, 8, 2, 1, 5, 20, "crosses clear");
        var entries = new[] { Entry(1, final), Entry(2, crossing) };
        var conflict = await Assembler(() => new FixtureSnapshot(entries, 2), Profile(), counter)
            .BuildAsync(Request(2, start: 10), Partial(3, 8, 3, 21, 25, "late provisional"), true, TestToken);
        var excludedConflict = Assert.IsType<ContextSnapshot>(conflict.Snapshot);
        Assert.Null(excludedConflict.Provisional);
        Assert.Empty(excludedConflict.Transcript);
        Assert.Equal(1, Assert.Single(excludedConflict.Omissions, o => o.Reason == ContextOmissionReason.BeforeContextBoundary).Count);
        Assert.Equal(1, Assert.Single(excludedConflict.Omissions, o => o.Reason == ContextOmissionReason.ProvisionalExcluded).Count);
    }

    [Fact]
    public async Task ProvisionalRejectsForeignSessionAndTimelineBeforeCounting()
    {
        int calls = 0;
        var counter = new Counter((_, _, _) => { calls++; return Task.FromResult(1); });
        var foreignSource = new SourceIdentity(new SessionId(Id(90)), Source.SourceId, Source.StreamEpoch);
        var foreignHeader = new TranscriptEventHeader(ContractVersion.Current, foreignSource, new EventId(Id(91)), new EventSequence(1));
        var foreignSession = new PartialSegment(foreignHeader, Segment(8), new SegmentRevision(1), Interval(10, 20), "foreign");
        var otherTimeline = new TimelineEpochId(Id(92));
        var foreignInterval = new TimelineInterval(new TimelinePosition(otherTimeline, new SessionOffset(10)), new TimelinePosition(otherTimeline, new SessionOffset(20)));
        var foreignTimeline = new PartialSegment(Header(2), Segment(8), new SegmentRevision(1), foreignInterval, "foreign");
        await Assert.ThrowsAsync<ArgumentException>(() => Assembler(() => new FixtureSnapshot([], 0), Profile(), counter)
            .BuildAsync(Request(0), foreignSession, true, TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() => Assembler(() => new FixtureSnapshot([], 0), Profile(), counter)
            .BuildAsync(Request(0), foreignTimeline, true, TestToken));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ProvisionalIsDroppedBeforeFinalEvidenceWhenMeasuredBudgetRequiresIt()
    {
        var entries = new[] { Entry(1, Final(1, 1, 10, 15, "retained final")) };
        var partial = Partial(2, 8, 5, 20, 25, "provisional");
        var measured = new List<ContextSnapshot>();
        var counter = new Counter((candidate, _, _) =>
        {
            measured.Add(candidate);
            return Task.FromResult(candidate.Provisional is null ? 10 : 101);
        });
        var result = await Assembler(() => new FixtureSnapshot(entries, 1), Profile(), counter)
            .BuildAsync(Request(1), partial, true, TestToken);
        Assert.Equal(ContextFitOutcome.Fitted, result.Outcome);
        var fitted = Assert.IsType<ContextSnapshot>(result.Snapshot);
        Assert.Same(partial, measured[0].Provisional);
        Assert.Null(fitted.Provisional);
        Assert.Single(fitted.Transcript);
        Assert.Equal(1, Assert.Single(fitted.Omissions, o => o.Reason == ContextOmissionReason.ProvisionalExcluded).Count);
        Assert.Same(measured[^1], fitted);
    }

    [Fact]
    public async Task CancellationDuringProvisionalCountingDoesNotPublishThePartial()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var partial = Partial(1, 8, 1, 10, 20, "provisional");
        var counter = new Counter((candidate, _, _) => { Assert.Same(partial, candidate.Provisional); entered.TrySetResult(); return release.Task; });
        var assembler = Assembler(() => new FixtureSnapshot([], 0), Profile(), counter);
        using var cancellation = new CancellationTokenSource();
        try
        {
            Task<ContextFitResult> pending = assembler.BuildAsync(Request(0), partial, true, cancellation.Token);
            await entered.Task.WaitAsync(TestToken);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), TestToken));
            var busy = await assembler.BuildAsync(Request(0), partial, true, TestToken);
            Assert.Equal(ContextFitOutcome.Busy, busy.Outcome);
            Assert.Null(busy.Snapshot);
        }
        finally { release.TrySetResult(1); }
    }

    private static PartialSegment Partial(int n, int segment, int revision, long start, long end, string text) =>
        new(Header(n), Segment(segment), new SegmentRevision(revision), Interval(start, end), text);

    private static AsyncPagedTranscriptContextAssembler Assembler(Func<FixtureSnapshot?> create, AssistanceProfileVersion? profile, Counter counter)
    {
        var reducer = new TranscriptPageReducer(new FixtureReader(create), new TranscriptCutoffReadLimits(100, 4096));
        return new AsyncPagedTranscriptContextAssembler(reducer, new ProfileStore(profile), counter);
    }
    private static AssistRequest Request(long cutoff, long start = 0, int budget = 100, SessionId? session = null) => new(ContractVersion.Current,
        new AnswerFence(session ?? Session, new ContextEpoch(7), new RequestId(Id(5))), AssistAction.AnswerQuestion, ProfileId,
        new TranscriptCommitVersion(cutoff), Position(start), AssistOutputProfile.Concise, new TokenBudget(budget, 20), "en", "Q");
    private static AssistanceProfileVersion Profile(ProfileVersionId? id = null)
    {
        var settings = new AssistanceModelSettings(Generation, new TokenBudget(100, 20), 120, 20);
        return new AssistanceProfileVersion(new AssistanceProfileId(Id(6)), id ?? ProfileId, 1,
            new AssistanceProfileSettings("Synthetic", "", "", null, settings, settings), DateTimeOffset.UnixEpoch);
    }
    private static CommittedTranscriptEntry Entry(long n, TranscriptEvent value) => new(new TranscriptCommitVersion(n), new TranscriptWrite(ContractVersion.Current, value));
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static SegmentId Segment(int value) => new(Id(50000 + value));
    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
    private static TimelineInterval Interval(long start, long end) => new(Position(start), Position(end));
    private static TranscriptEventHeader Header(int n) => new(ContractVersion.Current, Source, new EventId(Id(10000 + n)), new EventSequence(n));
    private static FinalSegment Final(int n, int segment, long start, long end, string text) =>
        new(Header(n), Segment(segment), new SegmentRevision(1), [Interval(start, end)], TimingCertainty.Exact, text);
    private static FinalAmendment Amendment(int n, int segment, int revision, int previous, long start, long end, string text) =>
        new(Header(n), Segment(segment), new SegmentRevision(revision), new SegmentRevision(previous), [Interval(start, end)], TimingCertainty.Exact, text);

    private sealed class Counter(Func<ContextSnapshot, AssistanceProfileVersion, CancellationToken, Task<int>> count) : IAsyncTranscriptContextTokenCounter
    {
        public Task<int> CountInputTokensAsync(ContextSnapshot snapshot, AssistanceProfileVersion profile, CancellationToken ct) => count(snapshot, profile, ct);
    }
    private sealed class ProfileStore(AssistanceProfileVersion? profile) : IAssistanceProfileStore
    {
        public Task<AssistanceProfileVersion?> ReadVersionAsync(ProfileVersionId versionId, CancellationToken ct) => Task.FromResult(profile);
        public Task<AssistanceProfileVersion?> ReadSelectedAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<AssistanceProfileVersion> SaveVersionAsync(AssistanceProfileId id, ProfileVersionId version, AssistanceProfileSettings settings, CancellationToken ct) => throw new NotSupportedException();
        public Task SelectProfileAsync(AssistanceProfileId id, CancellationToken ct) => throw new NotSupportedException();
    }
    private sealed class FixtureReader(Func<FixtureSnapshot?> create) : ITranscriptSnapshotReader
    {
        public Task<ITranscriptReadSnapshot?> OpenTranscriptSnapshotAsync(SessionId session, TranscriptCommitVersion cutoff, TimeSpan lifetime, CancellationToken ct) => Task.FromResult<ITranscriptReadSnapshot?>(create());
    }
    private sealed class FixtureSnapshot(CommittedTranscriptEntry[] entries, int cutoff) : ITranscriptReadSnapshot
    {
        public bool Disposed { get; private set; }
        public Task<TranscriptJournalPage> ReadPageAsync(TranscriptCommitVersion after, TranscriptCutoffReadLimits limits, CancellationToken ct)
        {
            var data = entries.Skip((int)after.Value).Take(limits.MaxEntries).ToImmutableArray();
            return Task.FromResult(new TranscriptJournalPage(Session, new TranscriptCommitVersion(cutoff), after, data));
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}

