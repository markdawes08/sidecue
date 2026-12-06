using System.Collections.Immutable;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Context;

public sealed class PagedTranscriptContextAssemblerTests
{
    private static readonly SessionId Session = new(Id(1));
    private static readonly TimelineEpochId Timeline = new(Id(2));
    private static readonly SourceIdentity Source = new(Session, new SourceId(Id(3)), new StreamEpoch(0));
    private static readonly ProfileVersionId ProfileId = new(Id(4));
    private static readonly GenerationConfiguration Generation = new(new ProviderConfigurationReference("fixture", "config"), "model", "capability");
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(100)]
    [InlineData(12)]
    public async Task ReducedAndFullHistoryProduceIdenticalContext(int inputBudget)
    {
        var first = Final(1, 1, 12, 20, "superseded");
        var gap = new TranscriptGap(Header(2), Interval(5, 15), GapReason.QueueOverflow, TimingCertainty.Estimated);
        var cleared = Amendment(3, 1, 2, 1, 5, 20, "crosses clear");
        var retained = Final(4, 2, 25, 30, "retained");
        var latest = Amendment(5, 2, 2, 1, 25, 30, "latest");
        var other = Final(6, 3, 35, 40, "other");
        CommittedTranscriptEntry[] entries = [Entry(1, first), Entry(2, gap), Entry(3, cleared), Entry(4, retained), Entry(5, latest), Entry(6, other)];
        var request = Request(6, start: 10, budget: inputBudget);
        var provisional = new PartialSegment(Header(7), Segment(1), new SegmentRevision(1), Interval(45, 50), "cannot restore cleared text");
        var full = new FrozenTranscriptContextAssembler(History(entries), Profile(), new Counter(), provisional, true);
        var snapshot = new FixtureSnapshot(entries, 6);
        var reduction = await new TranscriptPageReducer(new FixtureReader(() => snapshot), new TranscriptCutoffReadLimits(2, 4096))
            .ReduceAsync(Session, new TranscriptCommitVersion(6), Position(10), TestToken);
        Assert.True(snapshot.Disposed);
        var reduced = new FrozenTranscriptContextAssembler(reduction, Profile(), new Counter(), provisional, true);

        ContextSnapshot expected = await full.BuildAsync(request, TestToken);
        ContextSnapshot actual = await reduced.BuildAsync(request, TestToken);

        Assert.Equal(expected.Transcript.Select(e => (e.CommitVersion, e.CitationId, e.FinalEvent)), actual.Transcript.Select(e => (e.CommitVersion, e.CitationId, e.FinalEvent)));
        Assert.Equal(expected.Omissions, actual.Omissions);
        Assert.Equal(expected.Gaps, actual.Gaps);
        Assert.Equal(expected.GapDetailsOmitted, actual.GapDetailsOmitted);
        Assert.Null(expected.Provisional);
        Assert.Null(actual.Provisional);
        Assert.Equal(request.Budget.OutputTokens, actual.Request.Budget.OutputTokens);
        Assert.Equal(request.Fence, actual.Fence);
    }

    [Fact]
    public async Task EmptyAndManyGapsMatchFullHistory()
    {
        await AssertParity([], 0);
        var entries = Enumerable.Range(1, 260).Select(n => Entry(n,
            new TranscriptGap(Header(n), Interval(n, n + 1), GapReason.CaptureFailure, TimingCertainty.Unknown))).ToArray();
        await AssertParity(entries, 260);
    }

    private static async Task AssertParity(CommittedTranscriptEntry[] entries, int expectedGapCount)
    {
        var request = Request(entries.Length);
        var full = await new FrozenTranscriptContextAssembler(History(entries), Profile(), new Counter()).BuildAsync(request, TestToken);
        var snapshot = new FixtureSnapshot(entries, entries.Length);
        var reducedInput = await new TranscriptPageReducer(new FixtureReader(() => snapshot), new TranscriptCutoffReadLimits(17, 4096))
            .ReduceAsync(Session, new TranscriptCommitVersion(entries.Length), Position(0), TestToken);
        var actual = await new FrozenTranscriptContextAssembler(reducedInput, Profile(), new Counter()).BuildAsync(request, TestToken);
        Assert.Equal(full.Transcript, actual.Transcript);
        Assert.Equal(full.Omissions, actual.Omissions);
        Assert.Equal(full.Gaps, actual.Gaps);
        Assert.Equal(full.GapDetailsOmitted, actual.GapDetailsOmitted);
        Assert.Equal(expectedGapCount, actual.Omissions.Where(o => o.Reason == ContextOmissionReason.TranscriptGap).Sum(o => o.Count));
    }

    [Fact]
    public async Task PagedAssemblerBuildsContextAfterSnapshotDisposalBeyondOldPrefixLimit()
    {
        var entries = new List<CommittedTranscriptEntry> { Entry(1, Final(1, 1, 10, 20, "original")) };
        for (int n = 2; n <= 4097; n++) entries.Add(Entry(n, Amendment(n, 1, n, n - 1, 10, 20, "latest")));
        var snapshot = new FixtureSnapshot(entries, entries.Count);
        var counter = new Counter(() => Assert.True(snapshot.Disposed));
        var reducer = new TranscriptPageReducer(new FixtureReader(() => snapshot), new TranscriptCutoffReadLimits(100, 4096));
        var assembler = new PagedTranscriptContextAssembler(reducer, new ProfileStore(Profile()), counter);
        var request = Request(entries.Count);

        var result = await assembler.BuildAsync(request, TestToken);
        Assert.Equal(4097, Assert.Single(result.Transcript).CommitVersion.Value);
        Assert.Equal(new CitationId("t-4097"), result.Transcript[0].CitationId);
        Assert.Same(entries[^1].Write.Event, result.Transcript[0].FinalEvent);
        Assert.Equal(request.Fence, result.Fence);
        Assert.True(counter.Calls > 0);
        Assert.True(snapshot.Disposed);
    }

    [Fact]
    public async Task ReducedAssemblyRejectsDifferentSessionCutoffBoundaryAndProfile()
    {
        var entry = Entry(1, Final(1, 1, 10, 20, "x"));
        var reduced = await new TranscriptPageReducer(new FixtureReader(() => new FixtureSnapshot([entry], 1)))
            .ReduceAsync(Session, new TranscriptCommitVersion(1), Position(0), TestToken);
        var assembler = new FrozenTranscriptContextAssembler(reduced, Profile(), new Counter());
        await Assert.ThrowsAsync<ArgumentException>(() => assembler.BuildAsync(Request(1, session: new SessionId(Id(90))), TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() => assembler.BuildAsync(Request(0), TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() => assembler.BuildAsync(Request(1, start: 1), TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() => assembler.BuildAsync(Request(1, timeline: new TimelineEpochId(Id(91))), TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() => assembler.BuildAsync(Request(1, profile: new ProfileVersionId(Id(92))), TestToken));
    }

    [Fact]
    public async Task PagedAssemblerPropagatesProfileAndCapacityFailuresWithoutCounting()
    {
        var entries = new[] { Entry(1, Final(1, 1, 10, 20, "a")), Entry(2, Final(2, 2, 20, 30, "b")) };
        var snapshot = new FixtureSnapshot(entries, 2);
        var counter = new Counter();
        var reducer = new TranscriptPageReducer(new FixtureReader(() => snapshot), limits: new TranscriptReductionLimits(1, 100, 100, 100, 100));
        var assembler = new PagedTranscriptContextAssembler(reducer, new ProfileStore(Profile()), counter);
        await Assert.ThrowsAsync<TranscriptReductionCapacityException>(() => assembler.BuildAsync(Request(2), TestToken));
        Assert.True(snapshot.Disposed);
        Assert.Equal(0, counter.Calls);
        assembler = new PagedTranscriptContextAssembler(reducer, new ProfileStore(null), counter);
        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.BuildAsync(Request(2), TestToken));
        Assert.Equal(0, counter.Calls);
    }

    [Fact]
    public async Task CancellationWhileReadIsPendingRejectsConcurrentAssemblyAndDisposesView()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<TranscriptJournalPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshot = new FixtureSnapshot([], 0) { Page = (_, _, _) => { entered.TrySetResult(); return release.Task; } };
        var assembler = new PagedTranscriptContextAssembler(new TranscriptPageReducer(new FixtureReader(() => snapshot)), new ProfileStore(Profile()), new Counter());
        using var cts = new CancellationTokenSource();
        Task<ContextSnapshot> pending = assembler.BuildAsync(Request(0), cts.Token);
        await entered.Task.WaitAsync(TestToken);
        cts.Cancel();
        await Assert.ThrowsAsync<InvalidOperationException>(() => assembler.BuildAsync(Request(0), TestToken));
        release.SetResult(new TranscriptJournalPage(Session, new TranscriptCommitVersion(0), new TranscriptCommitVersion(0), []));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(snapshot.Disposed);
    }

    private static AssistRequest Request(long cutoff, long start = 0, int budget = 100, SessionId? session = null,
        TimelineEpochId? timeline = null, ProfileVersionId? profile = null) => new(ContractVersion.Current,
        new AnswerFence(session ?? Session, new ContextEpoch(7), new RequestId(Id(5))), AssistAction.AnswerQuestion,
        profile ?? ProfileId, new TranscriptCommitVersion(cutoff), new TimelinePosition(timeline ?? Timeline, new SessionOffset(start)),
        AssistOutputProfile.Concise, new TokenBudget(budget, 20), "en", "Q");
    private static AssistanceProfileVersion Profile()
    {
        var settings = new AssistanceModelSettings(Generation, new TokenBudget(100, 20), 120, 20);
        return new AssistanceProfileVersion(new AssistanceProfileId(Id(6)), ProfileId, 1,
            new AssistanceProfileSettings("Synthetic", "", "", null, settings, settings), DateTimeOffset.UnixEpoch);
    }
    private static SessionSnapshot History(CommittedTranscriptEntry[] entries) => new(ContractVersion.Current, Session,
        new TranscriptCommitVersion(entries.Length == 0 ? 0 : entries[^1].CommitVersion.Value), entries);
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

    private sealed class Counter(Action? onCount = null) : ITranscriptContextTokenCounter
    {
        public int Calls { get; private set; }
        public int CountInputTokens(AssistRequest request, AssistanceProfileVersion profile, GenerationConfiguration generation,
            IReadOnlyList<TranscriptContextEntry> transcript, PartialSegment? provisional, IReadOnlyList<ContextOmission> omissions,
            IReadOnlyList<ContextGapEvidence> gaps)
        { Calls++; onCount?.Invoke(); return 1 + transcript.Count * 10 + (provisional is null ? 0 : 8); }
    }
    private sealed class ProfileStore(AssistanceProfileVersion? profile) : IAssistanceProfileStore
    {
        public Task<AssistanceProfileVersion?> ReadVersionAsync(ProfileVersionId versionId, CancellationToken ct) => Task.FromResult(profile);
        public Task<AssistanceProfileVersion?> ReadSelectedAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<AssistanceProfileVersion> SaveVersionAsync(AssistanceProfileId id, ProfileVersionId version, AssistanceProfileSettings settings, CancellationToken ct) => throw new NotSupportedException();
        public Task SelectProfileAsync(AssistanceProfileId id, CancellationToken ct) => throw new NotSupportedException();
    }
    private sealed class FixtureReader(Func<FixtureSnapshot> create) : ITranscriptSnapshotReader
    {
        public Task<ITranscriptReadSnapshot?> OpenTranscriptSnapshotAsync(SessionId session, TranscriptCommitVersion cutoff, TimeSpan lifetime, CancellationToken ct) => Task.FromResult<ITranscriptReadSnapshot?>(create());
    }
    private sealed class FixtureSnapshot(IReadOnlyList<CommittedTranscriptEntry> entries, int cutoff) : ITranscriptReadSnapshot
    {
        public bool Disposed { get; private set; }
        public Func<TranscriptCommitVersion, TranscriptCutoffReadLimits, CancellationToken, Task<TranscriptJournalPage>>? Page { get; init; }
        public Task<TranscriptJournalPage> ReadPageAsync(TranscriptCommitVersion after, TranscriptCutoffReadLimits limits, CancellationToken ct)
        {
            if (Page is not null) return Page(after, limits, ct);
            var data = entries.Skip((int)after.Value).Take(limits.MaxEntries).ToImmutableArray();
            return Task.FromResult(new TranscriptJournalPage(Session, new TranscriptCommitVersion(cutoff), after, data));
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
