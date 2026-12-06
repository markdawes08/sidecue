using Sidecue.Application.Context;
using Sidecue.Core.Contracts;

namespace Sidecue.Infrastructure.Generation;

/// <summary>Explicit enablement and evaluated capability for one immutable provider configuration.</summary>
public sealed record OpenAiProviderConfiguration
{
    public OpenAiProviderConfiguration(bool enabled, OpenAiModelCapability capability, OpenAiRetryPolicy retryPolicy)
    {
        Enabled = enabled;
        Capability = capability ?? throw new ArgumentNullException(nameof(capability));
        RetryPolicy = retryPolicy ?? throw new ArgumentNullException(nameof(retryPolicy));
    }

    public bool Enabled { get; }
    public OpenAiModelCapability Capability { get; }
    public OpenAiRetryPolicy RetryPolicy { get; }
}

/// <summary>Creates an adapter for the specifically enabled configuration and no other provider.</summary>
/// <remarks>The caller owns and disposes the supplied transport after all requests finish.</remarks>
public sealed partial class OpenAiConfiguredProvider
{
    public OpenAiConfiguredProvider(AssistanceProfileVersion profile, OpenAiProviderConfiguration configuration,
        IOpenAiResponsesTransport transport, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(transport);
        if (!configuration.Enabled ||
            !string.Equals(configuration.Capability.Generation.Provider.ProviderId, "openai", StringComparison.Ordinal))
            throw new OpenAiTransportException(EventErrorCategory.UnsupportedCapability);

        var boundedTransport = new RetryingOpenAiResponsesTransport(transport, configuration.RetryPolicy, timeProvider);
        Adapter = new OpenAiGenerationAdapter(profile, configuration.Capability, boundedTransport);
        ContextCounter = new OpenAiTranscriptContextCounter(profile, configuration.Capability, boundedTransport);
    }

    public OpenAiGenerationAdapter Adapter { get; }
    // Internal until lifecycle admission and real-provider consent are integrated.
    internal IAsyncTranscriptContextTokenCounter ContextCounter { get; }
}
