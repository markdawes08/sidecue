using Sidecue.Core.Contracts;

namespace Sidecue.Application.Context;

/// <summary>A content-free, provider-independent context counting failure.</summary>
/// <remarks>Counter implementations must not attach provider messages or underlying exceptions.</remarks>
public sealed class ContextTokenCountException : Exception
{
    public ContextTokenCountException(EventErrorCategory category)
        : base("The context token count failed.")
    {
        Category = category is EventErrorCategory.PermissionDenied or EventErrorCategory.ProviderAuthentication or EventErrorCategory.ProviderRateLimit or
            EventErrorCategory.ProviderUnavailable or EventErrorCategory.ProviderTimeout or EventErrorCategory.ProtocolConflict or
            EventErrorCategory.UnsupportedCapability or EventErrorCategory.ContextLimitExceeded
            ? category : EventErrorCategory.Unknown;
    }

    public EventErrorCategory Category { get; }
}
