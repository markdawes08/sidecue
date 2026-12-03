using System.Collections.Immutable;
using System.Text;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Assistance;

public enum AnswerProjectionState { Inactive, AwaitingStart, Streaming, Completed, Cancelled, Failed }
public enum AnswerProjectionOutcome { Applied, Stale, ProtocolFailure, RejectedControlVersion, RequestIdReused, RequestLimitReached }

/// <summary>An immutable view of the local projection. Citation IDs are not verified by this component.</summary>
public sealed record AnswerProjectionSnapshot
{
    internal AnswerProjectionSnapshot(long controlVersion, AnswerFence? fence, AnswerProjectionState state,
        long nextSequence, string text, EventErrorCategory? error, ImmutableArray<CitationId> citationIds,
        ImmutableArray<CitationId> reportedVerifiedCitationIds, string? providerId, string? modelId,
        TokenUsage? usage, AnswerFinishReason? finishReason)
    {
        ControlVersion = controlVersion;
        Fence = fence;
        State = state;
        NextSequence = nextSequence;
        Text = text;
        Error = error;
        CitationIds = citationIds;
        ReportedVerifiedCitationIds = reportedVerifiedCitationIds;
        ProviderId = providerId;
        ModelId = modelId;
        Usage = usage;
        FinishReason = finishReason;
    }

    public long ControlVersion { get; }
    public AnswerFence? Fence { get; }
    public AnswerProjectionState State { get; }
    public long NextSequence { get; }
    public string Text { get; }
    public EventErrorCategory? Error { get; }
    /// <summary>Unverified references from the latest evidence update.</summary>
    public ImmutableArray<CitationId> CitationIds { get; }
    /// <summary>References reported on completion; this projection does not verify grounding.</summary>
    public ImmutableArray<CitationId> ReportedVerifiedCitationIds { get; }
    public string? ProviderId { get; }
    public string? ModelId { get; }
    public TokenUsage? Usage { get; }
    public AnswerFinishReason? FinishReason { get; }

    public override string ToString() => $"AnswerProjectionSnapshot {{ State = {State}, ControlVersion = {ControlVersion} }}";
}

public sealed record AnswerProjectionResult(AnswerProjectionOutcome Outcome, AnswerProjectionSnapshot Snapshot)
{
    public override string ToString() => $"AnswerProjectionResult {{ Outcome = {Outcome} }}";
}

/// <summary>Serializes a bounded in-memory projection of one current answer.</summary>
/// <remarks>
/// Callers must assign control versions in their authoritative command order. The local lock does
/// not synchronize lifecycle transitions, UI publication, cancellation or persistence.
/// </remarks>
public sealed class AnswerEventProjection
{
    private const int MaximumTextCharacters = 1_048_576;
    private const int MaximumRequestIds = 4096;
    private const int MaximumCitations = 256;
    private const int MaximumCitationCharacters = 256;
    private const int MaximumCitationAggregateCharacters = 32_768;
    private const int MaximumProviderMetadataCharacters = 256;

    private readonly object sync = new();
    private readonly int maxTextCharacters;
    private readonly int maxRequestIds;
    private readonly int maxCitations;
    private readonly HashSet<RequestId> requestIds = [];
    private readonly StringBuilder text = new();
    private long controlVersion = -1;
    private AnswerFence? fence;
    private AnswerProjectionState state = AnswerProjectionState.Inactive;
    private long nextSequence;
    private EventErrorCategory? error;
    private ImmutableArray<CitationId> citationIds = [];
    private ImmutableArray<CitationId> reportedVerifiedCitationIds = [];
    private string? providerId;
    private string? modelId;
    private TokenUsage? usage;
    private AnswerFinishReason? finishReason;

    public AnswerEventProjection(int maxTextCharacters = MaximumTextCharacters, int maxRequestIds = MaximumRequestIds,
        int maxCitations = MaximumCitations)
    {
        if (maxTextCharacters is < 1 or > MaximumTextCharacters) throw new ArgumentOutOfRangeException(nameof(maxTextCharacters));
        if (maxRequestIds is < 1 or > MaximumRequestIds) throw new ArgumentOutOfRangeException(nameof(maxRequestIds));
        if (maxCitations is < 1 or > MaximumCitations) throw new ArgumentOutOfRangeException(nameof(maxCitations));
        this.maxTextCharacters = maxTextCharacters;
        this.maxRequestIds = maxRequestIds;
        this.maxCitations = maxCitations;
    }

    public AnswerProjectionSnapshot Snapshot { get { lock (sync) return Capture(); } }

    // Used by the stream pump while validating potentially long frozen input. This does
    // not replace the projection's atomic fence check when an event is actually applied.
    internal bool IsActiveFence(AnswerFence candidate)
    {
        lock (sync)
            return fence == candidate && (state is AnswerProjectionState.AwaitingStart or AnswerProjectionState.Streaming);
    }

    /// <summary>Consumes a newer control version even when the requested activation is rejected.</summary>
    public AnswerProjectionResult Activate(long version, AnswerFence nextFence)
    {
        lock (sync)
        {
            if (version < 0 || version <= controlVersion) return Result(AnswerProjectionOutcome.RejectedControlVersion);
            controlVersion = version;
            Reset();
            ArgumentNullException.ThrowIfNull(nextFence);
            if (requestIds.Contains(nextFence.RequestId)) return Result(AnswerProjectionOutcome.RequestIdReused);
            if (requestIds.Count >= maxRequestIds) return Result(AnswerProjectionOutcome.RequestLimitReached);
            requestIds.Add(nextFence.RequestId);
            fence = nextFence;
            state = AnswerProjectionState.AwaitingStart;
            return Result(AnswerProjectionOutcome.Applied);
        }
    }

    public AnswerProjectionResult Invalidate(long version)
    {
        lock (sync)
        {
            if (version < 0 || version <= controlVersion) return Result(AnswerProjectionOutcome.RejectedControlVersion);
            controlVersion = version;
            Reset();
            return Result(AnswerProjectionOutcome.Applied);
        }
    }

    public AnswerProjectionResult Apply(AnswerEvent answerEvent)
    {
        ArgumentNullException.ThrowIfNull(answerEvent);
        lock (sync)
        {
            if (fence is null || answerEvent.Header.Fence != fence) return Result(AnswerProjectionOutcome.Stale);
            if (state is AnswerProjectionState.Completed or AnswerProjectionState.Cancelled or AnswerProjectionState.Failed)
                return Result(AnswerProjectionOutcome.ProtocolFailure);
            if (answerEvent.Header.Sequence.Value != nextSequence || nextSequence == long.MaxValue)
                return FailProtocol();

            if (state == AnswerProjectionState.AwaitingStart && answerEvent is AnswerStarted)
                state = AnswerProjectionState.Streaming;
            else if (state == AnswerProjectionState.Streaming)
            {
                switch (answerEvent)
                {
                    case AnswerTextDelta delta:
                        if (delta.Text.Length > maxTextCharacters - text.Length) return FailProtocol();
                        text.Append(delta.Text);
                        break;
                    case AnswerEvidenceUpdated evidence:
                        if (!CanRetainCitations(evidence.CitationIds)) return FailProtocol();
                        citationIds = evidence.CitationIds;
                        break;
                    case AnswerCompleted completed:
                        if (!CanRetainTerminal(completed) ||
                            (text.Length > 0 && !string.Equals(completed.Text, text.ToString(), StringComparison.Ordinal))) return FailProtocol();
                        if (text.Length == 0) text.Append(completed.Text);
                        reportedVerifiedCitationIds = completed.VerifiedCitationIds;
                        providerId = completed.ProviderId;
                        modelId = completed.ModelId;
                        usage = completed.Usage;
                        finishReason = completed.FinishReason;
                        state = AnswerProjectionState.Completed;
                        break;
                    case AnswerCancelled:
                        state = AnswerProjectionState.Cancelled;
                        break;
                    case AnswerFailed failed:
                        state = AnswerProjectionState.Failed;
                        error = failed.Error;
                        break;
                    default:
                        return FailProtocol();
                }
            }
            else return FailProtocol();

            nextSequence++;
            return Result(AnswerProjectionOutcome.Applied);
        }
    }

    internal bool CanRetainTerminal(AnswerCompleted completed) =>
        completed.Text.Length <= maxTextCharacters && CanRetainCitations(completed.VerifiedCitationIds) &&
        completed.ProviderId.Length <= MaximumProviderMetadataCharacters &&
        completed.ModelId.Length <= MaximumProviderMetadataCharacters;

    internal bool CanRetainCitations(ImmutableArray<CitationId> citations)
    {
        if (citations.Length > maxCitations) return false;
        int total = 0;
        foreach (CitationId citation in citations)
        {
            int length = citation.Value.Length;
            if (length > MaximumCitationCharacters || length > MaximumCitationAggregateCharacters - total) return false;
            total += length;
        }
        return true;
    }

    private AnswerProjectionResult FailProtocol()
    {
        state = AnswerProjectionState.Failed;
        error = EventErrorCategory.ProtocolConflict;
        reportedVerifiedCitationIds = [];
        providerId = null;
        modelId = null;
        usage = null;
        finishReason = null;
        return Result(AnswerProjectionOutcome.ProtocolFailure);
    }

    private void Reset()
    {
        fence = null;
        state = AnswerProjectionState.Inactive;
        nextSequence = 0;
        text.Clear();
        error = null;
        citationIds = [];
        reportedVerifiedCitationIds = [];
        providerId = null;
        modelId = null;
        usage = null;
        finishReason = null;
    }

    private AnswerProjectionSnapshot Capture() => new(controlVersion, fence, state, nextSequence, text.ToString(), error,
        citationIds, reportedVerifiedCitationIds, providerId, modelId, usage, finishReason);
    private AnswerProjectionResult Result(AnswerProjectionOutcome outcome) => new(outcome, Capture());
}
