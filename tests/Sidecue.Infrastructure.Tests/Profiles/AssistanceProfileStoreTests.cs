using System.Text;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Infrastructure.Tests.Transcripts;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Profiles;

public sealed class AssistanceProfileStoreTests
{
    private const string AppVersion = "0.1.0-profile-test";
    private const string BodyMarker = "Synthetic profile canary 8F5BC213";
    private static readonly AssistanceProfileId FirstProfile = new(Guid.Parse("10000000-0000-0000-0000-000000000001"));
    private static readonly AssistanceProfileId OtherProfile = new(Guid.Parse("10000000-0000-0000-0000-000000000002"));
    private static readonly ProfileVersionId OriginalId = new(Guid.Parse("20000000-0000-0000-0000-000000000001"));
    private static readonly ProfileVersionId EditedId = new(Guid.Parse("20000000-0000-0000-0000-000000000002"));
    private static readonly ProfileVersionId OtherId = new(Guid.Parse("20000000-0000-0000-0000-000000000003"));

    [SqlCipherFact]
    public async Task SelectionFollowsEditsAndPinnedVersionSurvivesSwitchAndReopen()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        AssistanceProfileSettings initial = Settings(BodyMarker, outputSchema: null);
        AssistanceProfileSettings updated = Settings("Synthetic revised profile \0 with café", """{"type":"object"}""");
        AssistanceProfileVersion original;
        AssistanceProfileVersion edited;
        AssistanceProfileVersion other;
        await using (SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: true, ct))
        {
            original = await store.SaveVersionAsync(FirstProfile, OriginalId, initial, ct);
            Assert.Equal(1, original.Number);
            Assert.Null(await store.ReadSelectedAsync(ct));
            await store.SelectProfileAsync(FirstProfile, ct);
            Assert.Equal(original, await store.ReadSelectedAsync(ct));

            other = await store.SaveVersionAsync(OtherProfile, OtherId, initial, ct);
            Assert.Equal(1, other.Number);
            edited = await store.SaveVersionAsync(FirstProfile, EditedId, updated, ct);
            Assert.Equal(2, edited.Number);
            Assert.Equal(edited, await store.ReadSelectedAsync(ct));
            await store.SelectProfileAsync(OtherProfile, ct);
        }

        byte[] storedBytes = await File.ReadAllBytesAsync(database.Paths.DatabasePath, ct);
        Assert.NotEmpty(storedBytes);
        Assert.Equal(-1, storedBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(BodyMarker)));
        await using SqliteSessionStore reopened = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: false, ct);
        Assert.Equal(other, await reopened.ReadSelectedAsync(ct));
        Assert.Equal(original, await reopened.ReadVersionAsync(OriginalId, ct));
        Assert.Equal(FirstProfile, original.ProfileId);
        Assert.Equal(OriginalId, original.Id);
        Assert.Equal(initial, original.Settings);
        await reopened.SelectProfileAsync(FirstProfile, ct);
        Assert.Equal(edited, await reopened.ReadSelectedAsync(ct));
        Assert.Equal(updated, edited.Settings);
    }

    [SqlCipherFact]
    public async Task IdenticalRetriesAreIdempotentAndConflictingVersionsPreserveSelection()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, createNew: true, ct);
        AssistanceProfileSettings initial = Settings(BodyMarker, outputSchema: null);
        AssistanceProfileVersion[] saves = await Task.WhenAll(
            store.SaveVersionAsync(FirstProfile, OriginalId, initial, ct),
            store.SaveVersionAsync(FirstProfile, OriginalId, Settings(BodyMarker, outputSchema: null), ct));
        Assert.Equal(saves[0], saves[1]);
        await store.SelectProfileAsync(FirstProfile, ct);

        InvalidOperationException conflict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SaveVersionAsync(FirstProfile, OriginalId, Settings(BodyMarker + " changed", outputSchema: null), ct));
        Assert.DoesNotContain(BodyMarker, conflict.ToString(), StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveVersionAsync(OtherProfile, OriginalId, initial, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SelectProfileAsync(OtherProfile, ct));
        Assert.Equal(saves[0], await store.ReadSelectedAsync(ct));
        Assert.Null(await store.ReadVersionAsync(OtherId, ct));
        AssistanceProfileVersion edited = await store.SaveVersionAsync(FirstProfile, EditedId, initial, ct);
        Assert.Equal(2, edited.Number);
    }

    private static AssistanceProfileSettings Settings(string behavior, string? outputSchema)
    {
        var provider = new ProviderConfigurationReference("synthetic-provider", "synthetic-config-1");
        var live = new AssistanceModelSettings(
            new GenerationConfiguration(provider, "synthetic-live", "live-capabilities-1"),
            new TokenBudget(80, 20), 100, 20);
        var detailed = new AssistanceModelSettings(
            new GenerationConfiguration(provider, "synthetic-detailed", "detailed-capabilities-2"),
            new TokenBudget(100, 40), 160, 50);
        return new AssistanceProfileSettings(behavior, "Synthetic note template", "Synthetic follow-up template", outputSchema, live, detailed);
    }
}
