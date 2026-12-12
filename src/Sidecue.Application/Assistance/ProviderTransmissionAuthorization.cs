using System.Collections.Immutable;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Assistance;

/// <summary>One trusted request's permitted text evidence and shared provider transmission limits.</summary>
/// <remarks>The owner creates this authorization from trusted local selection before remote fitting or generation.</remarks>
public sealed class ProviderTransmissionAuthorization
{
    private readonly object sync = new();
    private readonly AssistRequest request;
    private readonly GenerationConfiguration generation;
    private readonly AssistanceProfileVersion profile;
    private readonly HashSet<TranscriptContextEntry> transcript;
    private readonly HashSet<ContextGapEvidence> gaps;
    private readonly PartialSegment? provisional;
    private readonly Dictionary<ContextOmissionReason, long> omissions;
    private readonly int maximumAttempts;
    private readonly long maximumEncodedBytes;
    private bool revoked;
    private int attempts;
    private long encodedBytes;

    public ProviderTransmissionAuthorization(ContextSnapshot permitted, AssistanceProfileVersion profile,
        int maximumAttempts, long maximumEncodedBytes)
    {
        ArgumentNullException.ThrowIfNull(permitted);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumAttempts);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumEncodedBytes);
        AssistanceModelSettings settings = permitted.Request.OutputProfile == AssistOutputProfile.Concise
            ? profile.Settings.Live : profile.Settings.Detailed;
        if (permitted.Request.ProfileVersionId != profile.Id || permitted.Generation != settings.Generation)
            throw new ArgumentException("The provider authorization requires matching pinned profile settings.", nameof(profile));

        request = permitted.Request;
        generation = permitted.Generation;
        this.profile = profile;
        // Fitting reuses these immutable entries. Checking the references also fences changes to
        // the content or metadata of an entry that reuses a citation or commit identity.
        transcript = new HashSet<TranscriptContextEntry>(permitted.Transcript, ReferenceEqualityComparer.Instance);
        gaps = new HashSet<ContextGapEvidence>(permitted.Gaps, ReferenceEqualityComparer.Instance);
        provisional = permitted.Provisional;
        omissions = CountOmissions(permitted.Omissions);
        this.maximumAttempts = maximumAttempts;
        this.maximumEncodedBytes = maximumEncodedBytes;
    }

    public ProviderConfigurationReference Provider => generation.Provider;
    public bool IsRevoked { get { lock (sync) return revoked; } }
    public (int Attempts, long EncodedBytes) Usage { get { lock (sync) return (attempts, encodedBytes); } }

    /// <summary>Checks the full frozen request and evidence before a candidate is formatted.</summary>
    public bool Permits(ContextSnapshot candidate, AssistanceProfileVersion profile)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(profile);
        if (IsRevoked || candidate.Request != request || candidate.Generation != generation || profile != this.profile ||
            !transcript.IsSupersetOf(candidate.Transcript) || !gaps.IsSupersetOf(candidate.Gaps) ||
            (candidate.Provisional is not null && !ReferenceEquals(candidate.Provisional, provisional)))
            return false;

        foreach (var (reason, count) in CountOmissions(candidate.Omissions))
        {
            long allowance = omissions.GetValueOrDefault(reason) + (reason switch
            {
                ContextOmissionReason.TokenBudget => transcript.Count - candidate.Transcript.Length,
                ContextOmissionReason.ProvisionalExcluded when provisional is not null && candidate.Provisional is null => 1,
                _ => 0
            });
            if (count > allowance) return false;
        }
        return true;
    }

    /// <summary>Prevents later provider submissions while leaving admitted work charged.</summary>
    public void Revoke()
    {
        lock (sync) revoked = true;
    }

    /// <summary>Charges one local transport handoff or returns its content-free failure category.</summary>
    /// <remarks>Call immediately before submitting the formatted body. Revocation and attempts are ordered by this
    /// admission decision. Once admitted, the charge stays even when the transport outcome is uncertain.</remarks>
    public EventErrorCategory? Admit(ProviderConfigurationReference destination, int encodedBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(encodedBytes);
        bool matchesProvider = destination == Provider;
        lock (sync)
        {
            ct.ThrowIfCancellationRequested();
            if (revoked || !matchesProvider) return EventErrorCategory.PermissionDenied;
            if (attempts >= maximumAttempts || encodedBytes > maximumEncodedBytes - this.encodedBytes)
                return EventErrorCategory.ContextLimitExceeded;

            attempts++;
            this.encodedBytes += encodedBytes;
            return null;
        }
    }

    private static Dictionary<ContextOmissionReason, long> CountOmissions(ImmutableArray<ContextOmission> source)
    {
        var counts = new Dictionary<ContextOmissionReason, long>();
        foreach (var omission in source)
            counts[omission.Reason] = counts.GetValueOrDefault(omission.Reason) + omission.Count;
        return counts;
    }
}
