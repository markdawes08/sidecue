using Sidecue.Core.Contracts;

namespace Sidecue.Application.Sessions;

/// <summary>Persists End and its summary work on the session's durable writer.</summary>
public interface ISessionFinalizationStore
{
    /// <summary>Save a completed session and exactly one pending summary job atomically.</summary>
    /// <remarks>
    /// A retry with the same inputs returns the original receipt. An initial write must match
    /// the session's pinned profile and last committed transcript version. Use the same fence
    /// for every attempt by the session owner.
    /// </remarks>
    Task<EndReceipt> EndAndEnqueueSummaryAsync(EndSessionWrite write, SessionFinalizationFence fence, CancellationToken ct);

    /// <summary>Read the original durable outcome, or null when this operation has not finalized the session.</summary>
    /// <remarks>After an ambiguous acknowledgement, wait for finalization settlement before rereading the outcome.</remarks>
    Task<EndReceipt?> ReadFinalizationAsync(SessionId session, CancellationToken ct);
}

/// <summary>The frozen inputs for one End operation. Complete describes the transcript.</summary>
public sealed record EndSessionWrite
{
    public EndSessionWrite(SessionId sessionId, TranscriptCommitVersion transcriptVersion, ProfileVersionId profileVersionId,
        int templateVersion, bool complete, UtcTimestamp endedUtc)
    {
        if (sessionId.Value == Guid.Empty)
            throw new ArgumentException("A session identity is required.", nameof(sessionId));
        if (profileVersionId.Value == Guid.Empty)
            throw new ArgumentException("A profile version is required.", nameof(profileVersionId));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(templateVersion);

        SessionId = sessionId;
        TranscriptVersion = transcriptVersion;
        ProfileVersionId = profileVersionId;
        TemplateVersion = templateVersion;
        Complete = complete;
        EndedUtc = endedUtc;
    }

    public SessionId SessionId { get; }
    public TranscriptCommitVersion TranscriptVersion { get; }
    public ProfileVersionId ProfileVersionId { get; }
    public int TemplateVersion { get; }
    public bool Complete { get; }
    public UtcTimestamp EndedUtc { get; }
}

/// <summary>The original End inputs and the identity of the summary job committed with them.</summary>
public sealed record EndReceipt(EndSessionWrite Write, Guid SummaryJobId);
