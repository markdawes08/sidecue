using Sidecue.Application.Abstractions;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Context;

/// <summary>Fits local paged transcript evidence using bounded asynchronous counts.</summary>
/// <remarks>
/// The initial candidate is private and unmeasured. Only the fitter may return a snapshot,
/// after counting it against the pinned profile's budget. The reducer disposes its snapshot
/// before any async count. This service does not authorize provider use, establish lifecycle
/// authority, or reject stale results; production composition must provide those controls.
/// One operation is admitted per instance, including deferred fitter cleanup after cancellation.
/// </remarks>
public sealed class AsyncPagedTranscriptContextAssembler
{
    private readonly TranscriptPageReducer reducer;
    private readonly IAssistanceProfileStore profiles;
    private readonly AsyncFrozenContextFitter fitter;
    private int busy;

    public AsyncPagedTranscriptContextAssembler(TranscriptPageReducer reducer,
        IAssistanceProfileStore profiles, IAsyncTranscriptContextTokenCounter counter)
    {
        this.reducer = reducer ?? throw new ArgumentNullException(nameof(reducer));
        this.profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        fitter = new AsyncFrozenContextFitter(counter ?? throw new ArgumentNullException(nameof(counter)));
    }

    /// <summary>Returns only a measured fitted snapshot, or a content-free fit outcome.</summary>
    public Task<ContextFitResult> BuildAsync(AssistRequest request, CancellationToken cancellationToken) =>
        BuildAsync(request, provisional: null, includeProvisional: false, cancellationToken);

    /// <summary>Fits context with an optionally permitted caller-supplied provisional revision.</summary>
    /// <remarks>
    /// A supplied revision is immutable and remains separately labelled in the resulting snapshot.
    /// The caller must explicitly permit inclusion and establish that the revision is current;
    /// matching session and timeline alone do not establish lifecycle authority. When permission is
    /// absent or the revision is ineligible, it is reported as omitted rather than persisted.
    /// </remarks>
    public Task<ContextFitResult> BuildAsync(AssistRequest request, PartialSegment? provisional,
        bool includeProvisional, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            return Task.FromResult(new ContextFitResult(ContextFitOutcome.Busy));

        // This fitter is owned exclusively by this instance. An earlier cancelled fit may
        // have returned while its counter and cancellation callbacks are still settling.
        // Reject before profile or snapshot access until the fitter releases that admission.
        if (fitter.IsBusy)
        {
            Interlocked.Exchange(ref busy, 0);
            return Task.FromResult(new ContextFitResult(ContextFitOutcome.Busy));
        }

        try
        {
            return Task.Run(async () =>
            {
                try { return await BuildCoreAsync(request, provisional, includeProvisional, cancellationToken).ConfigureAwait(false); }
                finally { Interlocked.Exchange(ref busy, 0); }
            }, CancellationToken.None);
        }
        catch
        {
            Interlocked.Exchange(ref busy, 0);
            throw;
        }
    }

    private async Task<ContextFitResult> BuildCoreAsync(AssistRequest request, PartialSegment? provisional,
        bool includeProvisional, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AssistanceProfileVersion? profile = await profiles.ReadVersionAsync(request.ProfileVersionId, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (profile is null || profile.Id != request.ProfileVersionId)
            throw new InvalidOperationException("The requested profile version is unavailable or inconsistent.");

        ReducedTranscriptInput input = await reducer.ReduceAsync(request.Fence.SessionId, request.TranscriptCutoff,
            request.ContextStart, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        // Zero is a private draft-building sentinel, not a token measurement. It causes the
        // shared selector to retain every eligible revision. The draft never leaves this method.
        var draftAssembler = new FrozenTranscriptContextAssembler(input, profile, UnmeasuredDraftCounter.Instance,
            provisional, includeProvisional);
        ContextSnapshot draft = await draftAssembler.BuildAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        ContextFitResult result = await fitter.FitAsync(draft, profile, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private sealed class UnmeasuredDraftCounter : ITranscriptContextTokenCounter
    {
        internal static UnmeasuredDraftCounter Instance { get; } = new();

        public int CountInputTokens(AssistRequest request, AssistanceProfileVersion profile,
            GenerationConfiguration generation, IReadOnlyList<TranscriptContextEntry> transcript,
            PartialSegment? provisional, IReadOnlyList<ContextOmission> omissions,
            IReadOnlyList<ContextGapEvidence> gaps) => 0;
    }
}
