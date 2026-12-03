using System.Runtime.CompilerServices;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Assistance;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Assistance;

public sealed class AnswerCitationValidationTests
{
    private const string Supplied = "synthetic-supplied";
    private const string OtherSupplied = "synthetic-second";
    private const string Omitted = "synthetic-token-omitted-private";
    private const string PriorContext = "synthetic-prior-context-private";
    private const string Unknown = "synthetic-unknown-private";
    private static readonly SessionId Session = new(Id(1));
    private static readonly TimelineEpochId Timeline = new(Id(2));
    private static readonly SourceIdentity Source = new(Session, new SourceId(Id(3)), new StreamEpoch(0));
    private static readonly GenerationConfiguration Generation = new(
        new ProviderConfigurationReference("synthetic-provider", "fixture-v1"), "fixture-model", "fixture-capability");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuppliedEmptyAndRepeatedReferencesAreAccepted(bool updateFirst)
    {
        var snapshot = Snapshot(1, Supplied, OtherSupplied);
        var projection = Active(snapshot);
        var refs = Citations(Supplied, Supplied, OtherSupplied);
        AnswerEvent[] events = updateFirst
            ? [Started(snapshot, 0), Evidence(snapshot, 1, []), Evidence(snapshot, 2, refs), Completed(snapshot, 3, refs)]
            : [Started(snapshot, 0), Completed(snapshot, 1, refs)];
        var provider = new SyntheticProvider(_ => Emit(events));

        var result = await new AnswerStreamPump(provider, projection).RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Completed, result.Outcome);
        Assert.Equal(AnswerProjectionState.Completed, projection.Snapshot.State);
        Assert.Equal(new[] { Supplied, Supplied, OtherSupplied },
            projection.Snapshot.ReportedVerifiedCitationIds.Select(c => c.Value));
        if (updateFirst) Assert.Equal(new[] { Supplied, Supplied, OtherSupplied }, projection.Snapshot.CitationIds.Select(c => c.Value));
        else Assert.Empty(projection.Snapshot.CitationIds);
    }

    [Fact]
    public async Task EmptyCitationListsAreValidWithNoTranscriptAndInlineTextIsNotParsed()
    {
        var snapshot = Snapshot(1);
        var projection = Active(snapshot);
        var events = new AnswerEvent[] { Started(snapshot, 0), Evidence(snapshot, 1, []), Completed(snapshot, 2, [], "Mention synthetic-inline-only") };
        var result = await new AnswerStreamPump(new SyntheticProvider(_ => Emit(events)), projection)
            .RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Completed, result.Outcome);
        Assert.Equal("Mention synthetic-inline-only", projection.Snapshot.Text);
        Assert.Empty(projection.Snapshot.CitationIds);
        Assert.Empty(projection.Snapshot.ReportedVerifiedCitationIds);
    }

    [Theory]
    [InlineData(true, Unknown)]
    [InlineData(false, Unknown)]
    [InlineData(true, Omitted)]
    [InlineData(false, Omitted)]
    [InlineData(true, PriorContext)]
    [InlineData(false, PriorContext)]
    [InlineData(true, "SYNTHETIC-SUPPLIED")]
    [InlineData(false, "SYNTHETIC-SUPPLIED")]
    public async Task UnsuppliedReferencesFailWithoutLeakingTheirValues(bool evidenceEvent, string id)
    {
        // These represent an otherwise valid item excluded by the budget and an item before
        // the clear boundary. Neither is supplied in this frozen request.
        var budgetOmitted = Entry(Omitted, 2, 120);
        var beforeClear = Entry(PriorContext, 3, 20);
        var snapshot = Snapshot(1, Supplied);
        Assert.DoesNotContain(snapshot.Transcript, entry => entry.CitationId == budgetOmitted.CitationId || entry.CitationId == beforeClear.CitationId);
        var projection = Active(snapshot);
        AnswerEvent[] events = evidenceEvent
            ? [Started(snapshot, 0), Evidence(snapshot, 1, Citations(id)), Completed(snapshot, 2, [])]
            : [Started(snapshot, 0), Completed(snapshot, 1, Citations(id))];

        var result = await new AnswerStreamPump(new SyntheticProvider(_ => Emit(events)), projection)
            .RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProtocolConflict, result.Error);
        Assert.Equal(AnswerProjectionState.Failed, projection.Snapshot.State);
        Assert.Empty(projection.Snapshot.CitationIds);
        Assert.Empty(projection.Snapshot.ReportedVerifiedCitationIds);
        Assert.DoesNotContain(id, result.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(id, projection.Snapshot.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfiguredCitationCountLimitRejectsEvenSuppliedRepeatedIds(bool evidenceEvent)
    {
        var snapshot = Snapshot(1, Supplied);
        var projection = Active(snapshot, maxCitations: 1);
        var refs = Citations(Supplied, Supplied);
        AnswerEvent[] events = evidenceEvent
            ? [Started(snapshot, 0), Evidence(snapshot, 1, refs)]
            : [Started(snapshot, 0), Completed(snapshot, 1, refs)];

        var result = await new AnswerStreamPump(new SyntheticProvider(_ => Emit(events)), projection)
            .RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProtocolConflict, result.Error);
        Assert.Equal(AnswerProjectionState.Failed, projection.Snapshot.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LongSuppliedCitationExceedingProjectionLimitFailsSafely(bool evidenceEvent)
    {
        string longId = new('x', 257);
        var snapshot = Snapshot(1, longId);
        var projection = Active(snapshot);
        AnswerEvent[] events = evidenceEvent
            ? [Started(snapshot, 0), Evidence(snapshot, 1, Citations(longId))]
            : [Started(snapshot, 0), Completed(snapshot, 1, Citations(longId))];

        var result = await new AnswerStreamPump(new SyntheticProvider(_ => Emit(events)), projection)
            .RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProtocolConflict, result.Error);
        Assert.DoesNotContain(longId, result.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(longId, projection.Snapshot.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AggregateCitationLimitAppliesBeforeAcceptingARepeatedSuppliedId()
    {
        string longId = new('v', 256);
        var snapshot = Snapshot(1, longId);
        var projection = Active(snapshot);
        CitationId[] references = Enumerable.Range(0, 129).Select(_ => new CitationId(longId)).ToArray();
        var events = new AnswerEvent[] { Started(snapshot, 0), Evidence(snapshot, 1, references) };

        var result = await new AnswerStreamPump(new SyntheticProvider(_ => Emit(events)), projection)
            .RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProtocolConflict, result.Error);
        Assert.Empty(projection.Snapshot.CitationIds);
    }

    [Fact]
    public async Task TerminalOnlyUnknownReferenceFailsWithoutCompletion()
    {
        var snapshot = Snapshot(1, Supplied);
        var projection = Active(snapshot);
        var events = new AnswerEvent[] { Completed(snapshot, 0, Citations(Unknown)) };

        var result = await new AnswerStreamPump(new SyntheticProvider(_ => Emit(events)), projection)
            .RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProtocolConflict, result.Error);
        Assert.Equal(AnswerProjectionState.Failed, projection.Snapshot.State);
        Assert.Empty(projection.Snapshot.ReportedVerifiedCitationIds);
        Assert.DoesNotContain(Unknown, result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExactCitationCountLengthAndAggregateLimitsAreAccepted()
    {
        string limitId = new('v', 256);
        var snapshot = Snapshot(1, limitId);
        var projection = Active(snapshot, maxCitations: 128);
        CitationId[] references = Enumerable.Range(0, 128).Select(_ => new CitationId(limitId)).ToArray();
        var events = new AnswerEvent[] { Started(snapshot, 0), Evidence(snapshot, 1, references), Completed(snapshot, 2, references) };

        var result = await new AnswerStreamPump(new SyntheticProvider(_ => Emit(events)), projection)
            .RunAsync(snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(AnswerStreamPumpOutcome.Completed, result.Outcome);
        Assert.Equal(128, projection.Snapshot.CitationIds.Length);
        Assert.Equal(128, projection.Snapshot.ReportedVerifiedCitationIds.Length);
    }

    [Fact]
    public async Task CancellationBeforeLateEvidencePreventsItsApplication()
    {
        var snapshot = Snapshot(1, Supplied);
        var projection = Active(snapshot);
        var ready = Signal();
        var release = Signal();
        var disposed = Signal();
        var provider = new SyntheticProvider(token => Gated(snapshot, ready, release, disposed, Supplied, token));
        var pump = new AnswerStreamPump(provider, projection);
        using var cancellation = new CancellationTokenSource();
        Task<AnswerStreamPumpResult> run = pump.RunAsync(snapshot, cancellation.Token);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            cancellation.Cancel();
            var result = await run.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Equal(AnswerStreamPumpOutcome.Cancelled, result.Outcome);
            Assert.Equal(AnswerProjectionState.Cancelled, projection.Snapshot.State);
            Assert.Empty(projection.Snapshot.CitationIds);
        }
        finally { release.TrySetResult(); }
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(AnswerProjectionState.Cancelled, projection.Snapshot.State);
        Assert.Empty(projection.Snapshot.CitationIds);
    }

    [Fact]
    public async Task ReplacementCannotReceiveOldRequestEvidenceEvenIfTheLabelIsReused()
    {
        var old = Snapshot(1, Supplied);
        var replacement = Snapshot(2, Supplied);
        var projection = Active(old);
        var ready = Signal();
        var release = Signal();
        var disposed = Signal();
        var pump = new AnswerStreamPump(new SyntheticProvider(token => Gated(old, ready, release, disposed, Supplied, token)), projection);
        Task<AnswerStreamPumpResult> run = pump.RunAsync(old, TestContext.Current.CancellationToken);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Equal(AnswerProjectionOutcome.Applied, projection.Activate(2, replacement.Fence).Outcome);
            release.TrySetResult();
            var result = await run.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Equal(AnswerStreamPumpOutcome.Stale, result.Outcome);
            Assert.Equal(replacement.Fence, projection.Snapshot.Fence);
            Assert.Equal(AnswerProjectionState.AwaitingStart, projection.Snapshot.State);
            Assert.Empty(projection.Snapshot.CitationIds);
        }
        finally { release.TrySetResult(); }
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ValidCitedTerminalStillWaitsForDisposalAndCannotSucceedOnDisposalFailure()
    {
        var snapshot = Snapshot(1, Supplied);
        var projection = Active(snapshot);
        var disposing = Signal();
        var release = Signal();
        var pump = new AnswerStreamPump(new SyntheticProvider(token => DisposalFailure(snapshot, disposing, release, token)), projection);
        Task<AnswerStreamPumpResult> run = pump.RunAsync(snapshot, TestContext.Current.CancellationToken);
        try
        {
            await disposing.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.False(run.IsCompleted);
            Assert.NotEqual(AnswerProjectionState.Completed, projection.Snapshot.State);
            release.TrySetResult();
            var result = await run.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
            Assert.Equal(EventErrorCategory.ProviderUnavailable, result.Error);
            Assert.Equal(AnswerProjectionState.Failed, projection.Snapshot.State);
            Assert.DoesNotContain(Supplied, result.ToString(), StringComparison.Ordinal);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task UnknownCitedTerminalCannotSucceedWhileItsDisposalIsPending()
    {
        var snapshot = Snapshot(1, Supplied);
        var projection = Active(snapshot);
        var disposing = Signal();
        var release = Signal();
        var pump = new AnswerStreamPump(new SyntheticProvider(token => InvalidTerminal(snapshot, disposing, release, token)), projection);
        Task<AnswerStreamPumpResult> run = pump.RunAsync(snapshot, TestContext.Current.CancellationToken);
        try
        {
            await disposing.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.False(run.IsCompleted);
            Assert.NotEqual(AnswerProjectionState.Completed, projection.Snapshot.State);
            Assert.Empty(projection.Snapshot.ReportedVerifiedCitationIds);
            release.TrySetResult();
            var result = await run.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Equal(AnswerStreamPumpOutcome.Failed, result.Outcome);
            Assert.Equal(EventErrorCategory.ProtocolConflict, result.Error);
            Assert.DoesNotContain(Unknown, result.ToString(), StringComparison.Ordinal);
        }
        finally { release.TrySetResult(); }
    }

    private static ContextSnapshot Snapshot(int request, params string[] supplied)
    {
        var fence = new AnswerFence(Session, new ContextEpoch(request), new RequestId(Id(10 + request)));
        var assist = new AssistRequest(ContractVersion.Current, fence, AssistAction.Summarize,
            new ProfileVersionId(Id(20)), new TranscriptCommitVersion(1000),
            new TimelinePosition(Timeline, new SessionOffset(100)), AssistOutputProfile.Concise,
            new TokenBudget(1000, 100), "en");
        var transcript = supplied.Select((id, index) => Entry(id, index + 1, 110 + index));
        return new ContextSnapshot(assist, Generation, transcript, omissions:
            [new ContextOmission(ContextOmissionReason.TokenBudget, 1), new ContextOmission(ContextOmissionReason.BeforeContextBoundary, 1)]);
    }

    private static TranscriptContextEntry Entry(string citation, int ordinal, long start)
    {
        var interval = new TimelineInterval(new TimelinePosition(Timeline, new SessionOffset(start)),
            new TimelinePosition(Timeline, new SessionOffset(start + 1)));
        var header = new TranscriptEventHeader(ContractVersion.Current, Source, new EventId(Id(100 + ordinal)), new EventSequence(ordinal));
        var final = new FinalSegment(header, new SegmentId(Id(200 + ordinal)), new SegmentRevision(0), [interval],
            TimingCertainty.Exact, "Synthetic evidence text");
        return new TranscriptContextEntry(new CitationId(citation), new TranscriptCommitVersion(ordinal), final);
    }

    private static AnswerEventProjection Active(ContextSnapshot snapshot, int maxCitations = 256)
    {
        var projection = new AnswerEventProjection(maxCitations: maxCitations);
        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Activate(1, snapshot.Fence).Outcome);
        return projection;
    }

    private static AnswerEventHeader Header(ContextSnapshot snapshot, long sequence) =>
        new(ContractVersion.Current, snapshot.Fence, new AnswerSequence(sequence));
    private static AnswerStarted Started(ContextSnapshot snapshot, long sequence) => new(Header(snapshot, sequence));
    private static AnswerEvidenceUpdated Evidence(ContextSnapshot snapshot, long sequence, IEnumerable<CitationId> ids) =>
        new(Header(snapshot, sequence), ids);
    private static AnswerCompleted Completed(ContextSnapshot snapshot, long sequence, IEnumerable<CitationId> ids,
        string text = "Synthetic answer") => new(Header(snapshot, sequence), text, ids, "synthetic-provider", "fixture-model");
    private static CitationId[] Citations(params string[] ids) => ids.Select(id => new CitationId(id)).ToArray();
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class SyntheticProvider(Func<CancellationToken, IAsyncEnumerable<AnswerEvent>> make) : IAssistanceProvider
    {
        public IAsyncEnumerable<AnswerEvent> GenerateAsync(ContextSnapshot snapshot, CancellationToken cancellationToken) => make(cancellationToken);
    }

    private static async IAsyncEnumerable<AnswerEvent> Emit(AnswerEvent[] events)
    {
        foreach (AnswerEvent item in events)
        {
            await Task.Yield();
            yield return item;
        }
    }

    private static async IAsyncEnumerable<AnswerEvent> Gated(ContextSnapshot snapshot, TaskCompletionSource ready,
        TaskCompletionSource release, TaskCompletionSource disposed, string id,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        try
        {
            yield return Started(snapshot, 0);
            ready.TrySetResult();
            await release.Task;
            yield return Evidence(snapshot, 1, Citations(id));
            yield return Completed(snapshot, 2, Citations(id));
        }
        finally { disposed.TrySetResult(); }
    }

    private static async IAsyncEnumerable<AnswerEvent> DisposalFailure(ContextSnapshot snapshot, TaskCompletionSource disposing,
        TaskCompletionSource release, [EnumeratorCancellation] CancellationToken ct = default)
    {
        try
        {
            yield return Started(snapshot, 0);
            yield return Completed(snapshot, 1, Citations(Supplied));
        }
        finally
        {
            disposing.TrySetResult();
            await release.Task;
            #pragma warning disable CA2219 // Simulate an untrusted provider throwing during disposal.
            throw new InvalidOperationException("synthetic-private-disposal-failure");
            #pragma warning restore CA2219
        }
    }

    private static async IAsyncEnumerable<AnswerEvent> InvalidTerminal(ContextSnapshot snapshot, TaskCompletionSource disposing,
        TaskCompletionSource release, [EnumeratorCancellation] CancellationToken ct = default)
    {
        try
        {
            yield return Started(snapshot, 0);
            yield return Completed(snapshot, 1, Citations(Unknown));
        }
        finally
        {
            disposing.TrySetResult();
            await release.Task;
        }
    }
}
