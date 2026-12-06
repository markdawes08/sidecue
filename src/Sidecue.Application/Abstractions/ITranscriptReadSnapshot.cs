using Sidecue.Core.Contracts;

namespace Sidecue.Application.Abstractions;

/// <summary>A bounded-lifetime, fixed-session transcript read view.</summary>
/// <remarks>Dispose after use. Cancellation, expiry or store disposal ends the view permanently.
/// Cancelling any page read ends the entire view. Cleanup waits for an in-progress synchronous native call to settle; the deadline is not a
/// hard bound on native-call execution time. No lifecycle or provider-send authority is implied.</remarks>
public interface ITranscriptReadSnapshot : IAsyncDisposable
{
    Task<TranscriptJournalPage> ReadPageAsync(TranscriptCommitVersion after,
        TranscriptCutoffReadLimits limits, CancellationToken cancellationToken);
}

/// <summary>Opens an independently bounded, fixed-cutoff read view.</summary>
/// <remarks>Returns null for an absent session or future cutoff. Implementations may reject
/// concurrent views. The lifetime token remains active for the returned view; its cancellation
/// closes it. The local encrypted implementation accepts lifetimes from 50 milliseconds to 30 seconds.</remarks>
public interface ITranscriptSnapshotReader
{
    Task<ITranscriptReadSnapshot?> OpenTranscriptSnapshotAsync(SessionId session,
        TranscriptCommitVersion cutoff, TimeSpan lifetime, CancellationToken cancellationToken);
}
