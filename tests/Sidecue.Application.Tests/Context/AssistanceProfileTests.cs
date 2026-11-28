using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Context;

public sealed class AssistanceProfileTests
{
    private static readonly GenerationConfiguration Generation = new(
        new ProviderConfigurationReference("synthetic-provider", "configuration-1"), "synthetic-model", "capability-1");

    [Theory]
    [InlineData(60, 41, 100, 50)]
    [InlineData(50, 51, 120, 50)]
    [InlineData(int.MaxValue, 1, int.MaxValue, 50)]
    public void BudgetCannotExceedContextOrOutputLimit(int input, int output, int contextLimit, int outputLimit)
    {
        Assert.Throws<ArgumentException>("budget",
            () => new AssistanceModelSettings(Generation, new TokenBudget(input, output), contextLimit, outputLimit));
    }

    [Fact]
    public void ExactLimitsAreAllowedAndDiagnosticFormattingOmitsProfileContent()
    {
        var mode = new AssistanceModelSettings(Generation, new TokenBudget(80, 20), contextLimit: 100, outputLimit: 20);
        var settings = new AssistanceProfileSettings("synthetic behavior", "synthetic note template",
            "synthetic follow-up template", """{"description":"synthetic schema"}""", mode, mode);
        var version = new AssistanceProfileVersion(new AssistanceProfileId(Guid.NewGuid()),
            new ProfileVersionId(Guid.NewGuid()), 1, settings, DateTimeOffset.UnixEpoch);

        Assert.Equal(100, mode.Budget.InputTokens + mode.Budget.OutputTokens);
        Assert.Equal(mode.OutputLimit, mode.Budget.OutputTokens);
        Assert.DoesNotContain("synthetic", settings.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic", version.ToString(), StringComparison.Ordinal);
    }
}
