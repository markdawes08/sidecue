using Sidecue.Core.Contracts;

namespace Sidecue.Application.Abstractions;

/// <summary>The durable transcript subset needed for the first deterministic replay.</summary>
/// <remarks>
/// Implementations own and serialize their storage work. Callers never receive a
/// SQL connection or an uncommitted transaction. End/summary-job and assistance
/// artifact operations are added with their later persistence tasks.
/// </remarks>
public interface ISessionStore
{
    /// <summary>Commit a final revision or gap and return its durable outcome.</summary>
    /// <remarks>
    /// The source and event ID are the idempotency key. An identical retry returns
    /// NoOp with the original assigned commit version. An equivalent replay of an
    /// immutable revision may bind a new event ID to the same commit. Conflicting
    /// content for a bound ID must be reported as a protocol conflict.
    /// Cancellation can race with commit. A caller receiving an ambiguous failure
    /// must reread state or retry the same identity,
    /// rather than assuming cancellation rolled back the transaction.
    /// </remarks>
    Task<CommitReceipt> CommitTranscriptAsync(TranscriptWrite write, CancellationToken ct);

    /// <summary>Check whether a source-scoped segment has a durable final or amendment.</summary>
    /// <remarks>
    /// Read the finalized flag and session's current commit version from the same consistent
    /// store snapshot. No transcript text is returned. The caller checks the returned identity.
    /// </remarks>
    Task<FinalizedSegmentLookup> LookupFinalizedSegmentAsync(SourceIdentity source, SegmentId segmentId, CancellationToken ct);

    /// <summary>Read consistent committed evidence for one session.</summary>
    /// <remarks>
    /// Cancellation ends the read, not the session. The returned snapshot owns no
    /// database resources and remains immutable after the operation completes.
    /// </remarks>
    Task<SessionSnapshot> ReadSessionAsync(SessionId id, CancellationToken ct);

    /// <summary>Read the full committed history of a registered session, or null if the session is absent.</summary>
    /// <remarks>
    /// Resolve session presence and validate the history in the same consistent read.
    /// A registered session with no transcript entries returns an empty version-zero snapshot.
    /// </remarks>
    Task<SessionSnapshot?> ReadExistingSessionAsync(SessionId id, CancellationToken ct);
}
