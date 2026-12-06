using System.Collections.Immutable;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Context;

public sealed class TranscriptPageReducerTests
{
    private static readonly SessionId Session = new(Id(1));
    private static readonly TimelineEpochId Timeline = new(Id(2));
    private static readonly SourceIdentity Source = new(Session, new SourceId(Id(3)), new StreamEpoch(0));
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HandlesEmptyCutoffAndRejectsUnavailableSnapshot()
    {
        var snapshot = new FixtureSnapshot([]);
        var reducer = new TranscriptPageReducer(new FixtureReader(snapshot));
        var result = await reducer.ReduceAsync(Session, new TranscriptCommitVersion(0), Position(0), TestToken);
        Assert.Empty(result.EligibleRevisions);
        Assert.Empty(result.LatestSegmentIdentities);
        Assert.Empty(result.Gaps);
        Assert.Equal(0, result.GapCount);
        Assert.True(snapshot.Disposed);

        var missing = new FixtureReader(new FixtureSnapshot([])) { ReturnNull = true };
        reducer = new TranscriptPageReducer(missing);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reducer.ReduceAsync(Session, new TranscriptCommitVersion(1), Position(0), TestToken));
        Assert.Equal(1, missing.Opens);
    }

    [Fact]
    public async Task ReducesAmendmentsAcrossPagesBeforeClearAndRetainsGapProvenance()
    {
        var first = Final(1, 10, 15, 20, "first");
        var second = Final(2, 20, 12, 18, "second");
        var crossing = Amendment(3, 10, 2, 1, 5, 15, "crossing");
        var gap = new TranscriptGap(Header(4), Interval(5, 12), GapReason.QueueOverflow, TimingCertainty.Estimated);
        var newest = Amendment(5, 20, 2, 1, 20, 25, "newest");
        var point = new TranscriptGap(Header(6), Interval(10, 10), GapReason.QueueOverflow, TimingCertainty.Exact);
        var snapshot = new FixtureSnapshot([Entry(1, first), Entry(2, second), Entry(3, crossing), Entry(4, gap), Entry(5, newest), Entry(6, point)]);
        var reader = new FixtureReader(snapshot);
        var reducer = new TranscriptPageReducer(reader, new TranscriptCutoffReadLimits(2, 4096));

        var result = await reducer.ReduceAsync(Session, new TranscriptCommitVersion(6), Position(10), TestToken);
        Assert.Equal(Session, result.SessionId);
        Assert.Equal(6, result.Cutoff.Value);
        Assert.Equal(Position(10), result.ContextStart);
        Assert.Same(newest, Assert.Single(result.EligibleRevisions).Write.Event);
        Assert.Equal(1, result.BoundaryOmissionCount);
        Assert.Equal(2, result.LatestSegmentIdentities.Length);
        Assert.Contains(result.LatestSegmentIdentities, x => x.Source == Source && x.SegmentId == new SegmentId(Id(10)));
        Assert.Equal(2, result.GapCount);
        Assert.Equal(new long[] { 4, 6 }, result.Gaps.Select(x => x.CommitVersion.Value));
        Assert.Equal(10, result.Gaps[0].Interval.Start.Offset.Value);
        Assert.True(result.Gaps[0].IsStartClipped);
        Assert.False(result.Gaps[1].IsStartClipped);
        Assert.Equal(1, reader.Opens);
        Assert.Equal(new long[] { 0, 2, 4 }, snapshot.Cursors);
        Assert.True(snapshot.Disposed);
        Assert.DoesNotContain("newest", result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsForeignTimelineGapOrLatestRevisionButAllowsSupersededRevision()
    {
        var other = new TimelineEpochId(Id(99));
        var foreign = new TimelineInterval(new TimelinePosition(other, new SessionOffset(12)),
            new TimelinePosition(other, new SessionOffset(20)));
        var olderForeign = new FinalSegment(Header(1), new SegmentId(Id(10)), new SegmentRevision(1),
            [foreign], TimingCertainty.Exact, "old");
        var latestLocal = Amendment(2, 10, 2, 1, 12, 20, "local");
        var snapshot = new FixtureSnapshot([Entry(1, olderForeign), Entry(2, latestLocal)]);
        var reducer = new TranscriptPageReducer(new FixtureReader(snapshot), new TranscriptCutoffReadLimits(1, 4096));
        var result = await reducer.ReduceAsync(Session, new TranscriptCommitVersion(2), Position(0), TestToken);
        Assert.Same(latestLocal, Assert.Single(result.EligibleRevisions).Write.Event);
        Assert.True(snapshot.Disposed);

        var olderLocal = Final(1, 10, 12, 20, "old");
        var latestForeign = new FinalAmendment(Header(2), new SegmentId(Id(10)), new SegmentRevision(2),
            new SegmentRevision(1), [foreign], TimingCertainty.Exact, "foreign");
        snapshot = new FixtureSnapshot([Entry(1, olderLocal), Entry(2, latestForeign)]);
        reducer = new TranscriptPageReducer(new FixtureReader(snapshot), new TranscriptCutoffReadLimits(1, 4096));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reducer.ReduceAsync(Session, new TranscriptCommitVersion(2), Position(0), TestToken));
        Assert.True(snapshot.Disposed);

        var foreignGap = new TranscriptGap(Header(1), foreign, GapReason.QueueOverflow, TimingCertainty.Exact);
        snapshot = new FixtureSnapshot([Entry(1, foreignGap)]);
        reducer = new TranscriptPageReducer(new FixtureReader(snapshot));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reducer.ReduceAsync(Session, new TranscriptCommitVersion(1), Position(0), TestToken));
        Assert.True(snapshot.Disposed);
    }

    [Fact]
    public async Task KeepsOnlyLatestGapDetailsButCountsEveryEligibleGap()
    {
        var entries = Enumerable.Range(1, 260).Select(i => Entry(i,
            new TranscriptGap(Header(i), Interval(10 + i, 11 + i), GapReason.QueueOverflow, TimingCertainty.Exact))).ToArray();
        var snapshot = new FixtureSnapshot(entries);
        var reducer = new TranscriptPageReducer(new FixtureReader(snapshot), new TranscriptCutoffReadLimits(32, 4096));
        var result = await reducer.ReduceAsync(Session, new TranscriptCommitVersion(260), Position(10), TestToken);
        Assert.Equal(260, result.GapCount);
        Assert.Equal(256, result.Gaps.Length);
        Assert.Equal(5, result.Gaps[0].CommitVersion.Value);
        Assert.Equal(260, result.Gaps[^1].CommitVersion.Value);
        Assert.True(snapshot.Disposed);
    }

    [Fact]
    public async Task TraversesMoreThan4096CommitsWithoutKeepingSupersededRevisions()
    {
        var entries = new List<CommittedTranscriptEntry> { Entry(1, Final(1, 10, 12, 20, "first")) };
        for (int i = 2; i <= 4097; i++)
            entries.Add(Entry(i, Amendment(i, 10, i, i - 1, 12, 20, "latest")));
        var snapshot = new FixtureSnapshot(entries);
        var reducer = new TranscriptPageReducer(new FixtureReader(snapshot), new TranscriptCutoffReadLimits(32, 4096));

        var result = await reducer.ReduceAsync(Session, new TranscriptCommitVersion(4097), Position(0), TestToken);
        Assert.Equal(4097, Assert.Single(result.EligibleRevisions).CommitVersion.Value);
        Assert.Single(result.LatestSegmentIdentities);
        Assert.True(snapshot.Disposed);
    }

    [Fact]
    public async Task CapacityFailsExplicitlyWithoutDiscardingUniqueSegments()
    {
        var snapshot = new FixtureSnapshot([Entry(1, Final(1, 10, 12, 20, "one")), Entry(2, Final(2, 11, 20, 25, "two"))]);
        var limits = new TranscriptReductionLimits(1, 100, 100, 100, 100);
        var reducer = new TranscriptPageReducer(new FixtureReader(snapshot), new TranscriptCutoffReadLimits(1, 4096), limits);
        await Assert.ThrowsAsync<TranscriptReductionCapacityException>(() => reducer.ReduceAsync(Session, new TranscriptCommitVersion(2), Position(0), TestToken));
        Assert.True(snapshot.Disposed);
    }

    [Fact]
    public async Task OversizedRetainedTextFailsWithoutReturningPartialResult()
    {
        var snapshot = new FixtureSnapshot([Entry(1, Final(1, 10, 12, 20, "123456"))]);
        var limits = new TranscriptReductionLimits(1, 5, 100, 100, 100);
        var reducer = new TranscriptPageReducer(new FixtureReader(snapshot), limits: limits);
        await Assert.ThrowsAsync<TranscriptReductionCapacityException>(() => reducer.ReduceAsync(Session, new TranscriptCommitVersion(1), Position(0), TestToken));
        Assert.True(snapshot.Disposed);
    }

    [Fact]
    public async Task BoundsSpeakerLabelsIntervalsAndNestedSpeakerMetadata()
    {
        var speaker = new SpeakerKey(Source.SourceId, Source.StreamEpoch, "long-label");
        var labelled = new FinalSegment(Header(1), new SegmentId(Id(10)), new SegmentRevision(1),
            [Interval(12, 20)], TimingCertainty.Exact, "x", speaker);
        var multipleIntervals = new FinalSegment(Header(1), new SegmentId(Id(10)), new SegmentRevision(1),
            [Interval(12, 15), Interval(16, 20)], TimingCertainty.Exact, "x");
        var span = new WordSpeakerSpan(0, speaker, [Interval(12, 15)], TimingCertainty.Exact);
        var nested = new FinalSegment(Header(1), new SegmentId(Id(10)), new SegmentRevision(1),
            [Interval(12, 20)], TimingCertainty.Exact, "x", speaker, [span]);
        var scenarios = new[]
        {
            (Event: labelled, Limits: new TranscriptReductionLimits(2, 100, 3, 100, 100), Kind: TranscriptReductionLimitKind.SpeakerCharacters),
            (Event: multipleIntervals, Limits: new TranscriptReductionLimits(2, 100, 100, 1, 100), Kind: TranscriptReductionLimitKind.Intervals),
            (Event: nested, Limits: new TranscriptReductionLimits(2, 100, 100, 100, 1), Kind: TranscriptReductionLimitKind.SpeakerItems)
        };
        foreach (var scenario in scenarios)
        {
            var snapshot = new FixtureSnapshot([Entry(1, scenario.Event)]);
            var reducer = new TranscriptPageReducer(new FixtureReader(snapshot), limits: scenario.Limits);
            var error = await Assert.ThrowsAsync<TranscriptReductionCapacityException>(() =>
                reducer.ReduceAsync(Session, new TranscriptCommitVersion(1), Position(0), TestToken));
            Assert.Equal(scenario.Kind, error.Kind);
            Assert.True(snapshot.Disposed);
        }
    }

    [Fact]
    public async Task ReplacingRevisionReleasesItsRetainedBudget()
    {
        var snapshot = new FixtureSnapshot([Entry(1, Final(1, 10, 12, 20, "12345")), Entry(2, Amendment(2, 10, 2, 1, 12, 20, "abcde"))]);
        var limits = new TranscriptReductionLimits(1, 5, 100, 100, 100);
        var reducer = new TranscriptPageReducer(new FixtureReader(snapshot), new TranscriptCutoffReadLimits(1, 4096), limits);
        var result = await reducer.ReduceAsync(Session, new TranscriptCommitVersion(2), Position(0), TestToken);
        Assert.Equal(2, Assert.Single(result.EligibleRevisions).CommitVersion.Value);
    }

    [Fact]
    public async Task RejectsPageWhoseCursorOrCutoffDoesNotMatchTheRequest()
    {
        var entries = new[] { Entry(1, Final(1, 10, 12, 20, "one")), Entry(2, Final(2, 11, 20, 25, "two")) };
        var snapshot = new FixtureSnapshot(entries) { Page = (_, _, _) => Task.FromResult(new TranscriptJournalPage(Session, new TranscriptCommitVersion(2), new TranscriptCommitVersion(1), [entries[1]])) };
        var reducer = new TranscriptPageReducer(new FixtureReader(snapshot), new TranscriptCutoffReadLimits(1, 4096));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reducer.ReduceAsync(Session, new TranscriptCommitVersion(2), Position(0), TestToken));
        Assert.True(snapshot.Disposed);

        snapshot = new FixtureSnapshot(entries) { Page = (_, _, _) => Task.FromResult(new TranscriptJournalPage(Session, new TranscriptCommitVersion(1), new TranscriptCommitVersion(0), [entries[0]])) };
        reducer = new TranscriptPageReducer(new FixtureReader(snapshot));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reducer.ReduceAsync(Session, new TranscriptCommitVersion(2), Position(0), TestToken));
        Assert.True(snapshot.Disposed);
    }

    [Fact]
    public async Task CancellationDisposesViewAndKeepsAdmissionUntilWorkSettles()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<TranscriptJournalPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshot = new FixtureSnapshot([Entry(1, Final(1, 10, 12, 20, "one"))])
        {
            Page = (_, _, _) => { entered.TrySetResult(); return release.Task; }
        };
        var reducer = new TranscriptPageReducer(new FixtureReader(snapshot));
        using var cancellation = new CancellationTokenSource();
        var pending = reducer.ReduceAsync(Session, new TranscriptCommitVersion(1), Position(0), cancellation.Token);
        await entered.Task.WaitAsync(TestToken);
        cancellation.Cancel();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reducer.ReduceAsync(Session, new TranscriptCommitVersion(1), Position(0), TestToken));
        release.SetResult(new TranscriptJournalPage(Session, new TranscriptCommitVersion(1), new TranscriptCommitVersion(0), [snapshot.Entries[0]]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(snapshot.Disposed);
    }

    [Fact]
    public async Task CancellationDuringDisposalRejectsResultAndKeepsAdmissionUntilCleanup()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshot = new FixtureSnapshot([Entry(1, Final(1, 10, 12, 20, "one"))])
        {
            OnDispose = () => { entered.TrySetResult(); return new ValueTask(release.Task); }
        };
        var reducer = new TranscriptPageReducer(new FixtureReader(snapshot));
        using var cancellation = new CancellationTokenSource();
        var pending = reducer.ReduceAsync(Session, new TranscriptCommitVersion(1), Position(0), cancellation.Token);
        await entered.Task.WaitAsync(TestToken);
        cancellation.Cancel();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reducer.ReduceAsync(Session, new TranscriptCommitVersion(1), Position(0), TestToken));
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(snapshot.Disposed);
    }

    private static CommittedTranscriptEntry Entry(long version, TranscriptEvent item) => new(new TranscriptCommitVersion(version), new TranscriptWrite(ContractVersion.Current, item));
    private static FinalSegment Final(int id, int segment, long start, long end, string text) => new(Header(id), new SegmentId(Id(segment)), new SegmentRevision(1), [Interval(start, end)], TimingCertainty.Exact, text);
    private static FinalAmendment Amendment(int id, int segment, int revision, int previous, long start, long end, string text) => new(Header(id), new SegmentId(Id(segment)), new SegmentRevision(revision), new SegmentRevision(previous), [Interval(start, end)], TimingCertainty.Exact, text);
    private static TranscriptEventHeader Header(int id) => new(ContractVersion.Current, Source, new EventId(Id(10000 + id)), new EventSequence(id));
    private static TimelineInterval Interval(long start, long end) => new(Position(start), Position(end));
    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    private sealed class FixtureReader(FixtureSnapshot snapshot) : ITranscriptSnapshotReader
    {
        public int Opens { get; private set; }
        public bool ReturnNull { get; init; }
        public Task<ITranscriptReadSnapshot?> OpenTranscriptSnapshotAsync(SessionId session, TranscriptCommitVersion cutoff, TimeSpan lifetime, CancellationToken cancellationToken)
        {
            Opens++;
            return Task.FromResult<ITranscriptReadSnapshot?>(ReturnNull ? null : snapshot);
        }
    }

    private sealed class FixtureSnapshot(IReadOnlyList<CommittedTranscriptEntry> entries) : ITranscriptReadSnapshot
    {
        public IReadOnlyList<CommittedTranscriptEntry> Entries { get; } = entries;
        public List<long> Cursors { get; } = [];
        public bool Disposed { get; private set; }
        public Func<TranscriptCommitVersion, TranscriptCutoffReadLimits, CancellationToken, Task<TranscriptJournalPage>>? Page { get; init; }
        public Func<ValueTask>? OnDispose { get; init; }
        public Task<TranscriptJournalPage> ReadPageAsync(TranscriptCommitVersion after, TranscriptCutoffReadLimits limits, CancellationToken cancellationToken)
        {
            Cursors.Add(after.Value);
            if (Page is not null) return Page(after, limits, cancellationToken);
            var data = Entries.Skip((int)after.Value).Take(limits.MaxEntries).ToImmutableArray();
            return Task.FromResult(new TranscriptJournalPage(Session, new TranscriptCommitVersion(Entries.Count), after, data));
        }
        public async ValueTask DisposeAsync() { Disposed = true; if (OnDispose is not null) await OnDispose(); }
    }
}
