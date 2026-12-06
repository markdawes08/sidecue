using Sidecue.Application.Context;
using Sidecue.Core.Contracts;

namespace Sidecue.Infrastructure.Generation;

public sealed partial class OpenAiConfiguredProvider
{
    /// <summary>Counts transcript-only candidates using the configured provider's bounded transport.</summary>
    /// <remarks>
    /// This is an internal integration seam, not permission to transmit context. A real caller must
    /// enforce trusted profile provenance and request admission at the send boundary. The underlying
    /// transport is shared with the configured generation adapter and remains caller-owned.
    /// </remarks>
    private sealed class OpenAiTranscriptContextCounter(
        AssistanceProfileVersion pinnedProfile, OpenAiModelCapability capability, RetryingOpenAiResponsesTransport transport)
        : IAsyncTranscriptContextTokenCounter
    {
        public async Task<int> CountInputTokensAsync(ContextSnapshot snapshot, AssistanceProfileVersion profile,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(profile);
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                // Validation, potentially large profile comparison and serialization stay off the
                // caller's dispatcher. Every candidate uses the same formatter as generation.
                OpenAiRequestPayload payload = await Task.Run(() =>
                {
                    if (profile != pinnedProfile)
                        throw new OpenAiTransportException(EventErrorCategory.UnsupportedCapability);
                    OpenAiGenerationAdapter.ValidateSnapshot(snapshot, pinnedProfile, capability);
                    return OpenAiRequestFormatter.Create(snapshot, pinnedProfile, image: null);
                }, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                int count = await transport.CountInputTokensAsync(payload, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (count < 0) throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
                return count;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OpenAiTransportException error)
            {
                // Only the category crosses the application boundary. Do not retain the provider
                // exception, its retry metadata, or any transport-specific details.
                throw new ContextTokenCountException(error.Category);
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                throw new ContextTokenCountException(EventErrorCategory.ProviderUnavailable);
            }
        }
    }
}
