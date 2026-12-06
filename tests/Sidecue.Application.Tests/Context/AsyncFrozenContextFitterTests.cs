using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Context;

public sealed class AsyncFrozenContextFitterTests
{
    private static readonly SessionId Session = new(Id(1));
    private static readonly TimelineEpochId Timeline = new(Id(2));
    private static readonly SourceIdentity Source = new(Session, new SourceId(Id(3)), new StreamEpoch(0));
    private static readonly ProfileVersionId ProfileId = new(Id(4));
    private static readonly GenerationConfiguration Generation = new(
        new ProviderConfigurationReference("synthetic", "fixture-v1"), "fixture-model", "fixture-capability");
    private static readonly string[] RetainedCitations = ["t-4", "t-3"];

    [Fact]
    public async Task ExactBudgetReturnsOnlyAnActuallyCountedFrozenCandidate()
    {
        var input = Snapshot([Entry(1, 10), Entry(2, 20)], budget: 40);
        var profile = Profile();
        var seen = new List<ContextSnapshot>();
        var counter = new Counter((snapshot, actualProfile, _) =>
        {
            Assert.Same(profile, actualProfile);
            seen.Add(snapshot);
            return Task.FromResult(40);
        });
        var fitter = new AsyncFrozenContextFitter(counter);

        ContextFitResult result = await fitter.FitAsync(input, profile, TestContext.Current.CancellationToken);

        Assert.Equal(ContextFitOutcome.Fitted, result.Outcome);
        Assert.NotNull(result.Snapshot);
        Assert.Single(seen);
        Assert.Same(seen[0], result.Snapshot);
        Assert.Same(input.Request, result.Snapshot.Request);
        Assert.Same(input.Generation, result.Snapshot.Generation);
        Assert.Equal(input.Transcript, result.Snapshot.Transcript);
        Assert.Equal(20, result.Snapshot.Request.Budget.OutputTokens);
        Assert.DoesNotContain("Synthetic transcript", result.ToString());
    }

    [Fact]
    public async Task TrimmingUsesTimestampsAndPreservesIdentityAndOmissions()
    {
        var input = Snapshot([Entry(4, 400), Entry(1, 100), Entry(3, 300), Entry(2, 200)], budget: 40,
            omissions: [new(ContextOmissionReason.TokenBudget, 2), new(ContextOmissionReason.TranscriptGap, 3)]);
        var counter = new Counter((snapshot, _, _) => Task.FromResult(snapshot.Transcript.Length * 20));
        var fitter = new AsyncFrozenContextFitter(counter);

        ContextFitResult result = await fitter.FitAsync(input, Profile(), TestContext.Current.CancellationToken);

        Assert.Equal(ContextFitOutcome.Fitted, result.Outcome);
        ContextSnapshot fitted = Assert.IsType<ContextSnapshot>(result.Snapshot);
        Assert.Equal(new long[] { 4, 3 }, fitted.Transcript.Select(entry => entry.CommitVersion.Value));
        Assert.Equal(RetainedCitations, fitted.Transcript.Select(entry => entry.CitationId.Value));
        Assert.Equal(4, Omitted(fitted, ContextOmissionReason.TokenBudget));
        Assert.Equal(3, Omitted(fitted, ContextOmissionReason.TranscriptGap));
        Assert.Equal(input.Fence, fitted.Fence);
        Assert.Equal(input.TranscriptVersion, fitted.TranscriptVersion);
        Assert.Equal(input.Request.ProfileVersionId, fitted.Request.ProfileVersionId);
        Assert.Equal(4, input.Transcript.Length);
        Assert.Equal(2, Omitted(input, ContextOmissionReason.TokenBudget));
    }

    [Fact]
    public async Task TrimmedCandidatesRetainLocalGapDetailsAndCountOnlySnapshotsRemainCompatible()
    {
        var old = Snapshot([Entry(1, 100), Entry(2, 200), Entry(3, 300), Entry(4, 400)], 40,
            omissions: [new(ContextOmissionReason.TranscriptGap, 3)]);
        var gap = new ContextGapEvidence(new TranscriptCommitVersion(5), Source, Interval(30, 40),
            GapReason.DeviceUnavailable, TimingCertainty.Estimated, false);
        var input = new ContextSnapshot(old.Request, old.Generation, old.Transcript, old.Provisional, old.Omissions, [gap]);
        var seen = new List<ContextSnapshot>();
        var counter = new Counter((snapshot, _, _) =>
        {
            seen.Add(snapshot);
            return Task.FromResult(snapshot.Transcript.Length * 20);
        });
        var result = await new AsyncFrozenContextFitter(counter).FitAsync(input, Profile(), TestContext.Current.CancellationToken);

        var fitted = Assert.IsType<ContextSnapshot>(result.Snapshot);
        Assert.Equal(ContextFitOutcome.Fitted, result.Outcome);
        Assert.True(seen.Count > 1);
        Assert.All(seen, item => Assert.Equal(gap, Assert.Single(item.Gaps)));
        Assert.Equal(gap, Assert.Single(fitted.Gaps));
        Assert.Equal(2, fitted.GapDetailsOmitted);
        Assert.Empty(old.Gaps);
        Assert.Equal(3, old.GapDetailsOmitted);
    }

    [Fact]
    public async Task ProvisionalRemovalIsReportedAndCountIncludesOmissionOverhead()
    {
        var input = Snapshot([Entry(1, 100)], budget: 40, provisional: Partial(200),
            omissions: [new(ContextOmissionReason.BeforeContextBoundary, 2)]);
        var seen = new List<ContextSnapshot>();
        var counter = new Counter((snapshot, _, _) =>
        {
            seen.Add(snapshot);
            // Omissions add overhead, so a partial candidate is counted in its complete form.
            int count = 10 + snapshot.Transcript.Length * 10 + (snapshot.Provisional is null ? 0 : 30) + snapshot.Omissions.Length * 3;
            return Task.FromResult(count);
        });

        ContextFitResult result = await new AsyncFrozenContextFitter(counter).FitAsync(input, Profile(), TestContext.Current.CancellationToken);

        Assert.Equal(ContextFitOutcome.Fitted, result.Outcome);
        ContextSnapshot fitted = Assert.IsType<ContextSnapshot>(result.Snapshot);
        Assert.Contains(seen, snapshot => ReferenceEquals(snapshot, fitted));
        Assert.Null(fitted.Provisional);
        Assert.Equal(1, Omitted(fitted, ContextOmissionReason.ProvisionalExcluded));
        Assert.Equal(2, Omitted(fitted, ContextOmissionReason.BeforeContextBoundary));
        Assert.NotNull(input.Provisional);
    }

    [Fact]
    public async Task NonadditiveCountsExhaustOnlyTheBoundedSearch()
    {
        var input = Snapshot([Entry(1, 100), Entry(2, 200), Entry(3, 300), Entry(4, 400)], budget: 40);
        var seen = new List<ContextSnapshot>();
        var counter = new Counter((snapshot, _, _) =>
        {
            seen.Add(snapshot);
            // One possible combination would fit, but shrinking is a bounded heuristic.
            return Task.FromResult(snapshot.Transcript.Length == 3 ? 1 : 100);
        });

        ContextFitResult result = await new AsyncFrozenContextFitter(counter, maxAttempts: 2)
            .FitAsync(input, Profile(), TestContext.Current.CancellationToken);

        Assert.Equal(ContextFitOutcome.Exhausted, result.Outcome);
        Assert.Null(result.Snapshot);
        Assert.InRange(seen.Count, 1, 2);
        Assert.All(seen, snapshot => Assert.NotEqual(3, snapshot.Transcript.Length));
    }

    [Fact]
    public async Task EmptyContextAndCounterFailureAreExplicit()
    {
        var input = Snapshot([], budget: 40);
        var profile = Profile();
        var ok = await new AsyncFrozenContextFitter(new Counter((_, _, _) => Task.FromResult(40)))
            .FitAsync(input, profile, TestContext.Current.CancellationToken);
        Assert.Equal(ContextFitOutcome.Fitted, ok.Outcome);
        Assert.Null(ok.Error);
        Assert.Empty(Assert.IsType<ContextSnapshot>(ok.Snapshot).Transcript);

        var negative = await new AsyncFrozenContextFitter(new Counter((_, _, _) => Task.FromResult(-1)))
            .FitAsync(input, profile, TestContext.Current.CancellationToken);
        Assert.Equal(ContextFitOutcome.CounterFailed, negative.Outcome);
        Assert.Equal(EventErrorCategory.ProtocolConflict, negative.Error);
        Assert.Null(negative.Snapshot);

        var failed = await new AsyncFrozenContextFitter(new Counter((_, _, _) =>
                Task.FromException<int>(new InvalidOperationException("Synthetic private content"))))
            .FitAsync(input, profile, TestContext.Current.CancellationToken);
        Assert.Equal(ContextFitOutcome.CounterFailed, failed.Outcome);
        Assert.Equal(EventErrorCategory.ProviderUnavailable, failed.Error);
        Assert.Null(failed.Snapshot);
        Assert.DoesNotContain("Synthetic private content", failed.ToString());
    }

    [Theory]
    [InlineData(EventErrorCategory.StorageUnavailable)]
    [InlineData((EventErrorCategory)999)]
    public async Task UnrelatedOrInvalidTypedCounterCategoriesBecomeUnknown(EventErrorCategory category)
    {
        var error = new ContextTokenCountException(category);
        Assert.Equal(EventErrorCategory.Unknown, error.Category);
        Assert.Null(error.InnerException);
        var result = await new AsyncFrozenContextFitter(new Counter((_, _, _) => Task.FromException<int>(error)))
            .FitAsync(Snapshot([], budget: 40), Profile(), TestContext.Current.CancellationToken);
        Assert.Equal(ContextFitOutcome.CounterFailed, result.Outcome);
        Assert.Equal(EventErrorCategory.Unknown, result.Error);
        Assert.Null(result.Snapshot);
    }

    [Fact]
    public async Task UnsolicitedCounterCancellationIsASafeFailure()
    {
        var result = await new AsyncFrozenContextFitter(new Counter((_, _, _) =>
                Task.FromException<int>(new OperationCanceledException("Synthetic private content"))))
            .FitAsync(Snapshot([], budget: 40), Profile(), TestContext.Current.CancellationToken);
        Assert.Equal(ContextFitOutcome.CounterFailed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProviderUnavailable, result.Error);
        Assert.Null(result.Snapshot);
        Assert.DoesNotContain("Synthetic private content", result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CounterEntryRunsOffTheCallingThread()
    {
        int counterThread = 0;
        var fitter = new AsyncFrozenContextFitter(new Counter((_, _, _) =>
        {
            counterThread = Environment.CurrentManagedThreadId;
            return Task.FromResult(1);
        }));
        int callerThread = await Task.Factory.StartNew(async () =>
        {
            int thread = Environment.CurrentManagedThreadId;
            ContextFitResult result = await fitter.FitAsync(Snapshot([], budget: 40), Profile(), TestContext.Current.CancellationToken);
            Assert.Equal(ContextFitOutcome.Fitted, result.Outcome);
            return thread;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        Assert.NotEqual(0, counterThread);
        Assert.NotEqual(callerThread, counterThread);
    }

    [Fact]
    public async Task MismatchedProfileOrConfigurationCannotReachCounter()
    {
        var input = Snapshot([], budget: 40);
        int calls = 0;
        var counter = new Counter((_, _, _) => { calls++; return Task.FromResult(1); });
        var fitter = new AsyncFrozenContextFitter(counter);

        await Assert.ThrowsAsync<ArgumentException>(() => fitter.FitAsync(input, Profile(version: new ProfileVersionId(Id(90))), TestContext.Current.CancellationToken));
        var wrongGeneration = new GenerationConfiguration(new ProviderConfigurationReference("other", "1"), "other", "1");
        await Assert.ThrowsAsync<ArgumentException>(() => fitter.FitAsync(input, Profile(generation: wrongGeneration), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => fitter.FitAsync(Snapshot([], budget: 101), Profile(), TestContext.Current.CancellationToken));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fitter.FitAsync(input, Profile(), cancellation.Token));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task OversizedInputAndOmissionOverflowFailExplicitly()
    {
        int calls = 0;
        var counter = new Counter((_, _, _) => { calls++; return Task.FromResult(100); });
        Assert.Throws<ArgumentOutOfRangeException>(() => new AsyncFrozenContextFitter(counter, maxAttempts: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AsyncFrozenContextFitter(counter, maxAttempts: 9));
        var fitter = new AsyncFrozenContextFitter(counter);
        var many = Snapshot(Enumerable.Range(1, 4097).Select(i => Entry(i, i * 10L)), budget: 40);
        var omissions = Snapshot([], budget: 40,
            omissions: Enumerable.Range(0, 257).Select(_ => new ContextOmission(ContextOmissionReason.TranscriptGap, 1)));
        var longCitation = Snapshot([new TranscriptContextEntry(new CitationId(new string('c', 257)),
            new TranscriptCommitVersion(1), Entry(1, 10).FinalEvent)], budget: 40);
        var manyIntervals = new FinalSegment(Header(8), new SegmentId(Id(108)), new SegmentRevision(1),
            Enumerable.Range(0, 16_385).Select(i => Interval(i, i + 1)), TimingCertainty.Exact, "Synthetic transcript");
        var oversizedIntervals = Snapshot([new TranscriptContextEntry(new CitationId("t-8"),
            new TranscriptCommitVersion(8), manyIntervals)], budget: 40);

        await Assert.ThrowsAsync<ArgumentException>(() => fitter.FitAsync(many, Profile(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => fitter.FitAsync(omissions, Profile(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => fitter.FitAsync(longCitation, Profile(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => fitter.FitAsync(oversizedIntervals, Profile(), TestContext.Current.CancellationToken));
        Assert.Equal(0, calls);

        var overflowing = Snapshot([Entry(1, 10)], budget: 40,
            omissions: [new(ContextOmissionReason.TokenBudget, int.MaxValue)]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fitter.FitAsync(overflowing, Profile(), TestContext.Current.CancellationToken));
        Assert.DoesNotContain("Synthetic transcript", error.Message);
    }

    [Fact]
    public async Task OversizedRetainedTranscriptAndProfileTextAreRejectedBeforeCounting()
    {
        int calls = 0;
        var fitter = new AsyncFrozenContextFitter(new Counter((_, _, _) => { calls++; return Task.FromResult(1); }));
        string oversized = new('x', 1_048_577);
        var final = new FinalSegment(Header(1), new SegmentId(Id(101)), new SegmentRevision(1),
            [Interval(10, 15)], TimingCertainty.Exact, oversized);
        var input = Snapshot([new TranscriptContextEntry(new CitationId("t-1"), new TranscriptCommitVersion(1), final)], budget: 40);

        var transcriptError = await Assert.ThrowsAsync<ArgumentException>(() => fitter.FitAsync(input, Profile(), TestContext.Current.CancellationToken));
        var profileError = await Assert.ThrowsAsync<ArgumentException>(() => fitter.FitAsync(Snapshot([], 40), Profile(behavior: oversized), TestContext.Current.CancellationToken));
        Assert.DoesNotContain(oversized, transcriptError.Message);
        Assert.DoesNotContain(oversized, profileError.Message);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task CancellationReturnsPromptlyButAdmissionWaitsForWorkerAndCallbacks()
    {
        var input = Snapshot([], budget: 40);
        var profile = Profile();
        var counter = new BlockingCounter();
        var fitter = new AsyncFrozenContextFitter(counter);
        using var cancellation = new CancellationTokenSource();
        Task<ContextFitResult> first = fitter.FitAsync(input, profile, cancellation.Token);
        await counter.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        try
        {
            Task signalCancellation = Task.Run(cancellation.Cancel, TestContext.Current.CancellationToken);
            await signalCancellation.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            await counter.CancelEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(ContextFitOutcome.Busy, (await fitter.FitAsync(input, profile, TestContext.Current.CancellationToken)).Outcome);

            counter.ReleaseWorker.TrySetResult();
            await counter.WorkerExited.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(ContextFitOutcome.Busy, (await fitter.FitAsync(input, profile, TestContext.Current.CancellationToken)).Outcome);
        }
        finally
        {
            counter.ReleaseWorker.TrySetResult();
            counter.ReleaseCallback.TrySetResult();
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        ContextFitResult retry;
        do
        {
            timeout.Token.ThrowIfCancellationRequested();
            retry = await fitter.FitAsync(input, profile, timeout.Token);
            if (retry.Outcome == ContextFitOutcome.Busy) await Task.Yield();
        }
        while (retry.Outcome == ContextFitOutcome.Busy);
        Assert.Equal(ContextFitOutcome.Fitted, retry.Outcome);
    }

    private static ContextSnapshot Snapshot(IEnumerable<TranscriptContextEntry> entries, int budget,
        PartialSegment? provisional = null, IEnumerable<ContextOmission>? omissions = null)
    {
        var request = new AssistRequest(ContractVersion.Current, new AnswerFence(Session, new ContextEpoch(0), new RequestId(Id(5))),
            AssistAction.AnswerQuestion, ProfileId, new TranscriptCommitVersion(10_000), Position(0), AssistOutputProfile.Concise,
            new TokenBudget(budget, 20), "en", "Synthetic question");
        return new ContextSnapshot(request, Generation, entries, provisional, omissions);
    }

    private static AssistanceProfileVersion Profile(ProfileVersionId? version = null, GenerationConfiguration? generation = null,
        string behavior = "Synthetic behavior")
    {
        var model = new AssistanceModelSettings(generation ?? Generation, new TokenBudget(100, 20), 120, 20);
        return new AssistanceProfileVersion(new AssistanceProfileId(Id(6)), version ?? ProfileId, 1,
            new AssistanceProfileSettings(behavior, "", "", null, model, model), DateTimeOffset.UnixEpoch);
    }

    private static TranscriptContextEntry Entry(int id, long timestamp)
    {
        var final = new FinalSegment(Header(id), new SegmentId(Id(100 + id)), new SegmentRevision(1),
            [Interval(timestamp, timestamp + 5)], TimingCertainty.Exact, "Synthetic transcript");
        return new TranscriptContextEntry(new CitationId($"t-{id}"), new TranscriptCommitVersion(id), final);
    }

    private static PartialSegment Partial(long timestamp) => new(Header(9), new SegmentId(Id(109)),
        new SegmentRevision(1), Interval(timestamp, timestamp + 5), "Synthetic partial");
    private static TranscriptEventHeader Header(int id) => new(ContractVersion.Current, Source, new EventId(Id(200 + id)), new EventSequence(id));
    private static TimelineInterval Interval(long start, long end) => new(Position(start), Position(end));
    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
    private static int Omitted(ContextSnapshot snapshot, ContextOmissionReason reason) => snapshot.Omissions.Where(item => item.Reason == reason).Sum(item => item.Count);
    private static Guid Id(int id) => new(id, 0, 0, new byte[8]);

    private sealed class Counter(Func<ContextSnapshot, AssistanceProfileVersion, CancellationToken, Task<int>> count) : IAsyncTranscriptContextTokenCounter
    {
        public Task<int> CountInputTokensAsync(ContextSnapshot snapshot, AssistanceProfileVersion profile, CancellationToken cancellationToken) =>
            count(snapshot, profile, cancellationToken);
    }

    private sealed class BlockingCounter : IAsyncTranscriptContextTokenCounter
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancelEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseWorker { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WorkerExited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCallback { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<int> CountInputTokensAsync(ContextSnapshot snapshot, AssistanceProfileVersion profile, CancellationToken cancellationToken)
        {
            _ = cancellationToken.Register(() =>
            {
                CancelEntered.TrySetResult();
                ReleaseCallback.Task.GetAwaiter().GetResult();
            });
            Entered.TrySetResult();
            await ReleaseWorker.Task.ConfigureAwait(false); // Deliberately ignores cancellation.
            WorkerExited.TrySetResult();
            return 1;
        }
    }
}
