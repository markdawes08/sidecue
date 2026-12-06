using Sidecue.Core.Contracts;

namespace Sidecue.Application.Abstractions;

/// <summary>Reads a committed transcript prefix at a specific session version.</summary>
/// <remarks>
/// The read uses one consistent store snapshot and returns null when the session does not exist
/// or the cutoff is newer than the current committed version. A successful result contains the
/// complete contiguous prefix through the cutoff. Structurally inconsistent history or a
/// malformed prefix fails explicitly.
/// Later payloads are not audited; full-history integrity checks remain necessary when opening
/// or recovering a session. The reader enforces the supplied entry and encoded-input limits
/// before decoding and must fail rather than return an incomplete prefix. The limits do not
/// bound exact managed or native memory use or the time spent auditing session metadata.
/// </remarks>
public interface ITranscriptCutoffReader
{
    Task<SessionSnapshot?> ReadThroughAsync(SessionId session, TranscriptCommitVersion cutoff,
        TranscriptCutoffReadLimits limits, CancellationToken cancellationToken);
}
