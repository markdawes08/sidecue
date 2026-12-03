using Sidecue.Application.Assistance;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Assistance;

public sealed class AnswerEventProjectionTests
{
    [Fact]
    public void OrderedEventsProduceOneCompleteAnswerWithEvidenceAndUsage()
    {
        var projection = new AnswerEventProjection();
        var fence = Fence(1, 1, 1);
        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Activate(1, fence).Outcome);
        Assert.Equal(AnswerProjectionState.AwaitingStart, projection.Snapshot.State);

        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Apply(Started(fence, 0)).Outcome);
        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Apply(Delta(fence, 1, "Synthetic ")).Outcome);
        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Apply(new AnswerEvidenceUpdated(Header(fence, 2), [new CitationId("synthetic-citation")])).Outcome);
        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Apply(Delta(fence, 3, "answer")).Outcome);
        var result = projection.Apply(Completed(fence, 4, "Synthetic answer", [new CitationId("synthetic-reported")], new TokenUsage(12, 3)));

        Assert.Equal(AnswerProjectionOutcome.Applied, result.Outcome);
        Assert.Equal(AnswerProjectionState.Completed, result.Snapshot.State);
        Assert.Equal(fence, result.Snapshot.Fence);
        Assert.Equal("Synthetic answer", result.Snapshot.Text);
        Assert.Equal(5, result.Snapshot.NextSequence);
        Assert.Equal("synthetic-citation", Assert.Single(result.Snapshot.CitationIds).Value);
        Assert.Equal("synthetic-reported", Assert.Single(result.Snapshot.ReportedVerifiedCitationIds).Value);
        Assert.Equal(12, result.Snapshot.Usage?.InputTokens);
        Assert.Equal(3, result.Snapshot.Usage?.OutputTokens);
        Assert.Equal("fixture-provider", result.Snapshot.ProviderId);
        Assert.Equal("fixture-model", result.Snapshot.ModelId);
        Assert.Equal(AnswerFinishReason.Stop, result.Snapshot.FinishReason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancelledAndFailedTerminalsAreNotSuccessful(bool cancelled)
    {
        var projection = new AnswerEventProjection();
        var fence = Fence(1, 1, 1);
        projection.Activate(1, fence);
        projection.Apply(Started(fence, 0));
        projection.Apply(Delta(fence, 1, "Synthetic partial"));
        AnswerEvent terminal = cancelled
            ? new AnswerCancelled(Header(fence, 2))
            : new AnswerFailed(Header(fence, 2), EventErrorCategory.ProviderUnavailable);

        var result = projection.Apply(terminal);

        Assert.Equal(AnswerProjectionOutcome.Applied, result.Outcome);
        Assert.Equal(cancelled ? AnswerProjectionState.Cancelled : AnswerProjectionState.Failed, result.Snapshot.State);
        Assert.Equal("Synthetic partial", result.Snapshot.Text);
        if (!cancelled) Assert.Equal(EventErrorCategory.ProviderUnavailable, result.Snapshot.Error);
    }

    [Theory]
    [InlineData("missing-start")]
    [InlineData("gap")]
    [InlineData("duplicate")]
    [InlineData("second-start")]
    [InlineData("completion-mismatch")]
    public void MalformedOrderingFailsExplicitlyWithoutSuccessfulCompletion(string scenario)
    {
        var projection = new AnswerEventProjection();
        var fence = Fence(1, 1, 1);
        projection.Activate(1, fence);
        AnswerEvent malformed;
        switch (scenario)
        {
            case "missing-start":
                malformed = Delta(fence, 0, "Synthetic");
                break;
            case "gap":
                malformed = Started(fence, 1);
                break;
            case "duplicate":
                projection.Apply(Started(fence, 0));
                malformed = Delta(fence, 0, "Synthetic");
                break;
            case "second-start":
                projection.Apply(Started(fence, 0));
                malformed = Started(fence, 1);
                break;
            case "completion-mismatch":
                projection.Apply(Started(fence, 0));
                projection.Apply(Delta(fence, 1, "Synthetic partial"));
                malformed = Completed(fence, 2, "Different answer");
                break;
            default: throw new InvalidOperationException("Unexpected test scenario.");
        }

        var result = projection.Apply(malformed);

        Assert.Equal(AnswerProjectionOutcome.ProtocolFailure, result.Outcome);
        Assert.Equal(AnswerProjectionState.Failed, result.Snapshot.State);
        Assert.Equal(EventErrorCategory.ProtocolConflict, result.Snapshot.Error);
        Assert.NotEqual(AnswerProjectionState.Completed, projection.Snapshot.State);
    }

    [Fact]
    public void CompletionWithoutDeltasUsesBoundedFinalText()
    {
        var projection = new AnswerEventProjection(maxTextCharacters: 4);
        var fence = Fence(1, 1, 1);
        projection.Activate(1, fence);
        projection.Apply(Started(fence, 0));
        var completed = projection.Apply(Completed(fence, 1, "1234"));
        Assert.Equal(AnswerProjectionOutcome.Applied, completed.Outcome);
        Assert.Equal(AnswerProjectionState.Completed, completed.Snapshot.State);
        Assert.Equal("1234", completed.Snapshot.Text);

        var emptyDelta = new AnswerEventProjection(maxTextCharacters: 4);
        emptyDelta.Activate(1, fence);
        emptyDelta.Apply(Started(fence, 0));
        emptyDelta.Apply(Delta(fence, 1, ""));
        Assert.Equal(AnswerProjectionOutcome.Applied, emptyDelta.Apply(Completed(fence, 2, "1234")).Outcome);
        Assert.Equal("1234", emptyDelta.Snapshot.Text);

        var oversized = new AnswerEventProjection(maxTextCharacters: 4);
        oversized.Activate(1, fence);
        oversized.Apply(Started(fence, 0));
        var rejected = oversized.Apply(Completed(fence, 1, "12345"));
        Assert.Equal(AnswerProjectionOutcome.ProtocolFailure, rejected.Outcome);
        Assert.Equal(AnswerProjectionState.Failed, rejected.Snapshot.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EventsAfterATerminalAreRejectedWithoutChangingTheTerminal(bool completed)
    {
        var projection = new AnswerEventProjection();
        var fence = Fence(1, 1, 1);
        projection.Activate(1, fence);
        projection.Apply(Started(fence, 0));
        projection.Apply(Delta(fence, 1, "Synthetic"));
        var terminal = projection.Apply(completed
            ? Completed(fence, 2, "Synthetic")
            : new AnswerCancelled(Header(fence, 2)));

        var duplicate = projection.Apply(completed
            ? Completed(fence, 3, "Synthetic")
            : Delta(fence, 3, " late"));

        Assert.Equal(AnswerProjectionOutcome.ProtocolFailure, duplicate.Outcome);
        Assert.Equal(terminal.Snapshot, duplicate.Snapshot);
        Assert.Equal(completed ? AnswerProjectionState.Completed : AnswerProjectionState.Cancelled, projection.Snapshot.State);
        Assert.Equal("Synthetic", projection.Snapshot.Text);
    }

    [Theory]
    [InlineData(2, 1, 1)]
    [InlineData(1, 2, 1)]
    [InlineData(1, 1, 2)]
    public void StaleSessionEpochOrRequestCannotChangeTheCurrentAnswer(int session, int epoch, int request)
    {
        var projection = new AnswerEventProjection();
        var current = Fence(1, 1, 1);
        var stale = Fence(session, epoch, request);
        projection.Activate(1, current);
        projection.Apply(Started(current, 0));
        projection.Apply(Delta(current, 1, "Current"));

        Assert.Equal(AnswerProjectionOutcome.Stale, projection.Apply(Delta(stale, 2, " stale")).Outcome);
        Assert.Equal(AnswerProjectionOutcome.Stale, projection.Apply(Completed(stale, 2, "Current stale")).Outcome);
        Assert.Equal(current, projection.Snapshot.Fence);
        Assert.Equal("Current", projection.Snapshot.Text);
        Assert.Equal(AnswerProjectionState.Streaming, projection.Snapshot.State);
        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Apply(Completed(current, 2, "Current")).Outcome);
    }

    [Fact]
    public void InvalidationFencesLateEventsAndRequiresNewerControlVersion()
    {
        var projection = new AnswerEventProjection();
        var first = Fence(1, 1, 1);
        var next = Fence(1, 2, 2);
        projection.Activate(5, first);
        projection.Apply(Started(first, 0));
        projection.Apply(Delta(first, 1, "First"));

        Assert.Equal(AnswerProjectionOutcome.RejectedControlVersion, projection.Invalidate(5).Outcome);
        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Invalidate(6).Outcome);
        Assert.Equal(AnswerProjectionState.Inactive, projection.Snapshot.State);
        Assert.Equal(AnswerProjectionOutcome.Stale, projection.Apply(Completed(first, 2, "First")).Outcome);
        Assert.Equal(AnswerProjectionOutcome.RejectedControlVersion, projection.Activate(6, next).Outcome);
        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Activate(7, next).Outcome);
        Assert.Equal(AnswerProjectionOutcome.RejectedControlVersion, projection.Invalidate(6).Outcome);
        Assert.Equal(AnswerProjectionOutcome.Stale, projection.Apply(Delta(first, 2, " stale")).Outcome);
        Assert.Equal(next, projection.Snapshot.Fence);
        Assert.Equal(AnswerProjectionState.AwaitingStart, projection.Snapshot.State);
    }

    [Fact]
    public void RequestIdentitiesCannotBeReusedAndMemoryHasAnExplicitLimit()
    {
        var projection = new AnswerEventProjection(maxRequestIds: 2);
        var first = Fence(1, 1, 1);
        var second = Fence(1, 2, 2);
        projection.Activate(1, first);
        projection.Activate(2, second);

        Assert.Equal(AnswerProjectionOutcome.RequestIdReused, projection.Activate(3, Fence(2, 3, 1)).Outcome);
        Assert.Equal(AnswerProjectionState.Inactive, projection.Snapshot.State);
        Assert.Equal(AnswerProjectionOutcome.RejectedControlVersion, projection.Activate(2, Fence(1, 2, 3)).Outcome);
        Assert.Equal(AnswerProjectionOutcome.RequestLimitReached, projection.Activate(4, Fence(1, 2, 3)).Outcome);
        Assert.Equal(AnswerProjectionState.Inactive, projection.Snapshot.State);
        Assert.Null(projection.Snapshot.Fence);
    }

    [Fact]
    public void NewerInvalidActivationClearsCurrentStateAndFencesOlderControls()
    {
        var projection = new AnswerEventProjection();
        var first = Fence(1, 1, 1);
        projection.Activate(1, first);
        projection.Apply(Started(first, 0));
        projection.Apply(Delta(first, 1, "Synthetic"));

        Assert.Throws<ArgumentNullException>(() => projection.Activate(3, null!));
        Assert.Equal(AnswerProjectionState.Inactive, projection.Snapshot.State);
        Assert.Equal(3, projection.Snapshot.ControlVersion);
        Assert.Equal(AnswerProjectionOutcome.RejectedControlVersion, projection.Activate(2, Fence(1, 1, 2)).Outcome);
        Assert.Equal(AnswerProjectionOutcome.Stale, projection.Apply(Completed(first, 2, "Synthetic")).Outcome);
        Assert.Equal(AnswerProjectionState.Inactive, projection.Snapshot.State);
    }

    [Fact]
    public void OversizedTextAndCitationCollectionsFailWithoutCompletion()
    {
        var textProjection = new AnswerEventProjection(maxTextCharacters: 4);
        var fence = Fence(1, 1, 1);
        textProjection.Activate(1, fence);
        textProjection.Apply(Started(fence, 0));
        Assert.Equal(AnswerProjectionOutcome.Applied, textProjection.Apply(Delta(fence, 1, "1234")).Outcome);
        var oversizedText = textProjection.Apply(Delta(fence, 2, "5"));
        Assert.Equal(AnswerProjectionOutcome.ProtocolFailure, oversizedText.Outcome);
        Assert.Equal(AnswerProjectionState.Failed, oversizedText.Snapshot.State);
        Assert.Equal("1234", oversizedText.Snapshot.Text);

        var citationProjection = new AnswerEventProjection(maxCitations: 1);
        citationProjection.Activate(1, fence);
        citationProjection.Apply(Started(fence, 0));
        var oversizedEvidence = citationProjection.Apply(new AnswerEvidenceUpdated(Header(fence, 1),
            [new CitationId("synthetic-1"), new CitationId("synthetic-2")]));
        Assert.Equal(AnswerProjectionOutcome.ProtocolFailure, oversizedEvidence.Outcome);
        Assert.Equal(AnswerProjectionState.Failed, oversizedEvidence.Snapshot.State);
    }

    [Fact]
    public void OversizedTerminalMetadataAndCitationValuesAreRejected()
    {
        var fence = Fence(1, 1, 1);
        var evidenceProjection = new AnswerEventProjection();
        evidenceProjection.Activate(1, fence);
        evidenceProjection.Apply(Started(fence, 0));
        var oversizedCitation = evidenceProjection.Apply(new AnswerEvidenceUpdated(Header(fence, 1),
            [new CitationId(new string('c', 257))]));
        Assert.Equal(AnswerProjectionOutcome.ProtocolFailure, oversizedCitation.Outcome);
        Assert.Equal(AnswerProjectionState.Failed, oversizedCitation.Snapshot.State);

        var terminalProjection = new AnswerEventProjection();
        terminalProjection.Activate(1, fence);
        terminalProjection.Apply(Started(fence, 0));
        var oversizedProvider = terminalProjection.Apply(new AnswerCompleted(Header(fence, 1), "", [],
            new string('p', 257), "fixture-model"));
        Assert.Equal(AnswerProjectionOutcome.ProtocolFailure, oversizedProvider.Outcome);
        Assert.Equal(AnswerProjectionState.Failed, oversizedProvider.Snapshot.State);
    }

    [Fact]
    public void DiagnosticStringsExcludeAnswerAndCitationContent()
    {
        var projection = new AnswerEventProjection();
        var fence = Fence(1, 1, 1);
        projection.Activate(1, fence);
        projection.Apply(Started(fence, 0));
        var result = projection.Apply(Delta(fence, 1, "synthetic-sensitive-answer"));
        projection.Apply(new AnswerEvidenceUpdated(Header(fence, 2), [new CitationId("synthetic-sensitive-citation")]));

        foreach (string diagnostic in new[] { result.ToString(), result.Snapshot.ToString(), projection.Snapshot.ToString() })
        {
            Assert.DoesNotContain("synthetic-sensitive-answer", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-sensitive-citation", diagnostic, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ConcurrentSupersessionNeverAdmitsOldEventsIntoNewProjection()
    {
        var projection = new AnswerEventProjection();
        var old = Fence(1, 1, 1);
        var current = Fence(2, 2, 2);
        projection.Activate(1, old);
        projection.Apply(Started(old, 0));
        using var start = new ManualResetEventSlim();
        var cancellationToken = TestContext.Current.CancellationToken;
        var racingOld = Task.Run(() =>
        {
            start.Wait(cancellationToken);
            for (int i = 0; i < 100; i++) projection.Apply(Delta(old, 1, "old synthetic text"));
        }, cancellationToken);
        var supersede = Task.Run(() =>
        {
            start.Wait(cancellationToken);
            Assert.Equal(AnswerProjectionOutcome.Applied, projection.Activate(2, current).Outcome);
            Assert.Equal(AnswerProjectionOutcome.Applied, projection.Apply(Started(current, 0)).Outcome);
            Assert.Equal(AnswerProjectionOutcome.Applied, projection.Apply(Delta(current, 1, "new synthetic text")).Outcome);
        }, cancellationToken);
        start.Set();
        await Task.WhenAll(racingOld, supersede);

        Assert.Equal(AnswerProjectionOutcome.Stale, projection.Apply(Completed(old, 2, "old synthetic text")).Outcome);
        Assert.Equal(current, projection.Snapshot.Fence);
        Assert.Equal("new synthetic text", projection.Snapshot.Text);
        Assert.Equal(AnswerProjectionOutcome.Applied, projection.Apply(Completed(current, 2, "new synthetic text")).Outcome);
        Assert.Equal(AnswerProjectionState.Completed, projection.Snapshot.State);
    }

    [Fact]
    public async Task ConcurrentInvalidationLeavesNoCurrentOrLateAnswer()
    {
        var projection = new AnswerEventProjection();
        var old = Fence(1, 1, 1);
        projection.Activate(1, old);
        projection.Apply(Started(old, 0));
        using var start = new ManualResetEventSlim();
        var cancellationToken = TestContext.Current.CancellationToken;
        var racingOld = Task.Run(() =>
        {
            start.Wait(cancellationToken);
            for (int i = 0; i < 100; i++) projection.Apply(Delta(old, 1, "old synthetic text"));
        }, cancellationToken);
        var invalidate = Task.Run(() =>
        {
            start.Wait(cancellationToken);
            Assert.Equal(AnswerProjectionOutcome.Applied, projection.Invalidate(2).Outcome);
        }, cancellationToken);
        start.Set();
        await Task.WhenAll(racingOld, invalidate);

        Assert.Equal(AnswerProjectionOutcome.Stale, projection.Apply(Completed(old, 2, "old synthetic text")).Outcome);
        Assert.Equal(AnswerProjectionState.Inactive, projection.Snapshot.State);
        Assert.Null(projection.Snapshot.Fence);
        Assert.Empty(projection.Snapshot.Text);
    }

    private static AnswerFence Fence(int session, int epoch, int request) =>
        new(new SessionId(Id(session)), new ContextEpoch(epoch), new RequestId(Id(request)));
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static AnswerEventHeader Header(AnswerFence fence, long sequence) =>
        new(ContractVersion.Current, fence, new AnswerSequence(sequence));
    private static AnswerStarted Started(AnswerFence fence, long sequence) => new(Header(fence, sequence));
    private static AnswerTextDelta Delta(AnswerFence fence, long sequence, string text) => new(Header(fence, sequence), text);
    private static AnswerCompleted Completed(AnswerFence fence, long sequence, string text,
        IEnumerable<CitationId>? citations = null, TokenUsage? usage = null) =>
        new(Header(fence, sequence), text, citations ?? [], "fixture-provider", "fixture-model", usage);
}
