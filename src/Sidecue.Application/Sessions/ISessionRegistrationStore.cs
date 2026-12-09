using System.Text;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Sessions;

/// <summary>Registers the durable identities used by the session and transcript writer.</summary>
public interface ISessionRegistrationStore
{
    /// <summary>Atomically persist the initial session, its pinned settings and its timeline.</summary>
    /// <remarks>
    /// An identical retry succeeds without overwriting later state. A conflicting identity fails.
    /// After an ambiguous result, wait for the admitted operation to settle and reread the registration.
    /// </remarks>
    Task RegisterSessionAsync(SessionRegistration registration, CancellationToken ct);

    /// <summary>Register a source epoch before its first durable transcript event.</summary>
    /// <remarks>An identical retry succeeds. Each new epoch must advance for its logical source.</remarks>
    Task RegisterStreamAsync(AudioStreamRegistration registration, CancellationToken ct);

    /// <summary>Read the initial registration. Returns null for absent sessions and legacy sessions without a registration.</summary>
    Task<SessionRegistration?> ReadSessionRegistrationAsync(SessionId session, CancellationToken ct);
}

/// <summary>The initial clock anchor and non-secret settings pinned for durable Start.</summary>
public sealed record SessionRegistration
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private const int MaximumReferenceBytes = 256;

    public SessionRegistration(SessionClockAnchor anchor, string clockKind, long clockFrequency,
        ProfileVersionId profileVersionId, string language, ProviderConfigurationReference speechConfiguration)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(speechConfiguration);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clockFrequency);
        if (profileVersionId.Value == Guid.Empty)
            throw new ArgumentException("A profile version is required.", nameof(profileVersionId));
        ValidateReference(clockKind, nameof(clockKind));
        ValidateReference(language, nameof(language));
        ValidateReference(speechConfiguration.ProviderId, nameof(speechConfiguration));
        ValidateReference(speechConfiguration.ConfigurationVersion, nameof(speechConfiguration));

        Anchor = anchor;
        ClockKind = clockKind;
        ClockFrequency = clockFrequency;
        ProfileVersionId = profileVersionId;
        Language = language;
        SpeechConfiguration = speechConfiguration;
    }

    public SessionClockAnchor Anchor { get; }
    public string ClockKind { get; }
    public long ClockFrequency { get; }
    public ProfileVersionId ProfileVersionId { get; }
    public string Language { get; }
    public ProviderConfigurationReference SpeechConfiguration { get; }

    public override string ToString() => nameof(SessionRegistration);

    private static void ValidateReference(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length > MaximumReferenceBytes || value.Contains('\0'))
            throw new ArgumentException("The registration reference is invalid.", parameterName);
        try
        {
            if (Utf8.GetByteCount(value) > MaximumReferenceBytes)
                throw new ArgumentException("The registration reference is invalid.", parameterName);
        }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException("The registration reference is invalid.", parameterName);
        }
    }
}

/// <summary>A logical audio source and the start of one of its stream epochs.</summary>
public sealed record AudioStreamRegistration
{
    public AudioStreamRegistration(SourceIdentity source, CaptureSourceKind kind, TimelinePosition start)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(start);
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        Source = source;
        Kind = kind;
        Start = start;
    }

    public SourceIdentity Source { get; }
    public CaptureSourceKind Kind { get; }
    public TimelinePosition Start { get; }
}
