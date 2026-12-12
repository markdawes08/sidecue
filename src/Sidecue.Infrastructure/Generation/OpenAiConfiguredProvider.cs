using Sidecue.Application.Assistance;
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
    private readonly AssistanceProfileVersion profile;
    private readonly OpenAiModelCapability capability;
    private readonly RetryingOpenAiResponsesTransport transport;
    private readonly ProviderConfigurationReference? httpDestination;

    public OpenAiConfiguredProvider(AssistanceProfileVersion profile, OpenAiProviderConfiguration configuration,
        IOpenAiResponsesTransport transport, TimeProvider? timeProvider = null)
        : this(profile, RequireEnabled(configuration), new RetryingOpenAiResponsesTransport(transport, configuration.RetryPolicy, timeProvider),
            (transport as OpenAiHttpResponsesTransport)?.Destination, authorization: null)
    {
    }

    /// <summary>Builds one fitting and generation pair that shares the approved request's HTTP budget.</summary>
    public OpenAiConfiguredProvider ForRequest(ProviderTransmissionAuthorization authorization)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        if (authorization.Provider != httpDestination || authorization.Provider != capability.Generation.Provider)
            throw new OpenAiTransportException(EventErrorCategory.PermissionDenied);
        return new OpenAiConfiguredProvider(profile, capability, transport, httpDestination, authorization);
    }

    private OpenAiConfiguredProvider(AssistanceProfileVersion profile, OpenAiModelCapability capability,
        RetryingOpenAiResponsesTransport transport, ProviderConfigurationReference? httpDestination,
        ProviderTransmissionAuthorization? authorization)
    {
        this.profile = profile ?? throw new ArgumentNullException(nameof(profile));
        this.capability = capability;
        this.transport = transport;
        this.httpDestination = httpDestination;
        Adapter = new OpenAiGenerationAdapter(profile, capability, transport, authorization);
        ContextCounter = new OpenAiTranscriptContextCounter(profile, capability, transport, authorization);
    }

    private static OpenAiModelCapability RequireEnabled(OpenAiProviderConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!configuration.Enabled ||
            !string.Equals(configuration.Capability.Generation.Provider.ProviderId, "openai", StringComparison.Ordinal))
            throw new OpenAiTransportException(EventErrorCategory.UnsupportedCapability);
        return configuration.Capability;
    }

    public OpenAiGenerationAdapter Adapter { get; }
    // The lifecycle will compose this scoped counter with local evidence selection.
    internal IAsyncTranscriptContextTokenCounter ContextCounter { get; }
}
