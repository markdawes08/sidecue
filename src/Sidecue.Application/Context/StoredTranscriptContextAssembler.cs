using Sidecue.Application.Abstractions;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Context;

/// <summary>Assembles transcript-only context from committed history and a pinned profile.</summary>
/// <remarks>
/// The caller establishes that the session exists and owns lifecycle authority for the result.
/// The current store interface reads the full history before the requested prefix can be selected;
/// this component does not bound that read or prove the store's durability. The supplied counter
/// must represent the final request format, and this component does not authorize provider sends.
/// One operation per instance is admitted until all of its work settles, including after cancellation.
/// </remarks>
public sealed class StoredTranscriptContextAssembler : IContextAssembler
{
    private readonly ISessionStore store;
    private readonly IAssistanceProfileStore profiles;
    private readonly ITranscriptContextTokenCounter counter;
    private int busy;

    public StoredTranscriptContextAssembler(ISessionStore store, IAssistanceProfileStore profiles,
        ITranscriptContextTokenCounter counter)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        this.counter = counter ?? throw new ArgumentNullException(nameof(counter));
    }

    public Task<ContextSnapshot> BuildAsync(AssistRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            throw new InvalidOperationException("A stored context assembly is already in progress.");

        try
        {
            // Store implementations can perform work before returning their task. Keep that work,
            // all validation, and the supplied counter away from the calling dispatcher.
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

        SessionSnapshot history = await store.ReadSessionAsync(request.Fence.SessionId, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (history is null || history.SessionId != request.Fence.SessionId || history.Version != request.Version)
            throw new InvalidOperationException("The stored transcript snapshot is inconsistent with the request.");
        if (history.CommitVersion.Value != history.Entries.Length)
            throw new InvalidOperationException("The stored transcript history is incomplete.");
        for (int index = 0; index < history.Entries.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (history.Entries[index].CommitVersion.Value != index + 1L)
                throw new InvalidOperationException("The stored transcript history is incomplete.");
        }

        long cutoff = request.TranscriptCutoff.Value;
        if (cutoff > history.CommitVersion.Value)
            throw new InvalidOperationException("The requested transcript cutoff is unavailable.");
        SessionSnapshot frozen = cutoff == history.CommitVersion.Value
            ? history
            : new SessionSnapshot(history.Version, history.SessionId, request.TranscriptCutoff,
                history.Entries.Take((int)cutoff));
        cancellationToken.ThrowIfCancellationRequested();
        var assembler = new FrozenTranscriptContextAssembler(frozen, profile, counter);
        ContextSnapshot result = await assembler.BuildAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
}
