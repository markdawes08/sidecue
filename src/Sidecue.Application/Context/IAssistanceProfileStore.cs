using Sidecue.Core.Contracts;

namespace Sidecue.Application.Context;

public interface IAssistanceProfileStore
{
    /// <summary>Appends a version. Retrying the same identity and settings returns the existing version.</summary>
    Task<AssistanceProfileVersion> SaveVersionAsync(AssistanceProfileId profileId, ProfileVersionId versionId,
        AssistanceProfileSettings settings, CancellationToken ct);

    /// <summary>Selects an existing profile. Subsequent reads use its newest version.</summary>
    Task SelectProfileAsync(AssistanceProfileId profileId, CancellationToken ct);

    Task<AssistanceProfileVersion?> ReadSelectedAsync(CancellationToken ct);

    /// <summary>Resolves the exact version pinned by an earlier request or artifact.</summary>
    Task<AssistanceProfileVersion?> ReadVersionAsync(ProfileVersionId versionId, CancellationToken ct);
}
