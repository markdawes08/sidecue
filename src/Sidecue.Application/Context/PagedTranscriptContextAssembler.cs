using Sidecue.Application.Abstractions;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Context;

/// <summary>Assembles local transcript-only context from one paged snapshot and pinned profile.</summary>
/// <remarks>
/// The reducer disposes its snapshot before this service invokes the supplied counter.
/// The caller still owns lifecycle authority, provider consent and stale-result rejection.
/// A counter must represent the actual request format and may be synchronous or uncooperative;
/// one operation per instance remains admitted until all work has settled.
/// </remarks>
public sealed class PagedTranscriptContextAssembler : IContextAssembler
{
    private readonly TranscriptPageReducer reducer;
    private readonly IAssistanceProfileStore profiles;
    private readonly ITranscriptContextTokenCounter counter;
    private int busy;

    public PagedTranscriptContextAssembler(TranscriptPageReducer reducer, IAssistanceProfileStore profiles,
        ITranscriptContextTokenCounter counter)
    {
        this.reducer = reducer ?? throw new ArgumentNullException(nameof(reducer));
        this.profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        this.counter = counter ?? throw new ArgumentNullException(nameof(counter));
    }

    public Task<ContextSnapshot> BuildAsync(AssistRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            throw new InvalidOperationException("A paged context assembly is already in progress.");
        try
        {
            // Both store methods and counter implementations may do synchronous work before
            // returning. Never run them or their validation on the caller's dispatcher.
            return Task.Run(async () =>
            {
                try { return await BuildCoreAsync(request, cancellationToken).ConfigureAwait(false); }
                finally { Interlocked.Exchange(ref busy, 0); }
            }, CancellationToken.None);
        }
        catch
        {
            Interlocked.Exchange(ref busy, 0);
            throw;
        }
    }

    private async Task<ContextSnapshot> BuildCoreAsync(AssistRequest request, CancellationToken cancellationToken)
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
        var assembler = new FrozenTranscriptContextAssembler(input, profile, counter);
        ContextSnapshot result = await assembler.BuildAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
}
