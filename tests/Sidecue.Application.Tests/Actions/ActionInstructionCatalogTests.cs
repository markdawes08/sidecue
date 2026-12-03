using System.Text;
using Sidecue.Application.Actions;
using Sidecue.Application.Tests.Contracts;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Actions;

public sealed class ActionInstructionCatalogTests
{
    [Fact]
    public void NewActionsDoNotRenumberTheExistingContractValues()
    {
        Assert.Equal(0, (int)AssistAction.AnswerQuestion);
        Assert.Equal(1, (int)AssistAction.Summarize);
        Assert.Equal(2, (int)AssistAction.NextSteps);
        Assert.Equal(3, (int)AssistAction.SuggestWhatToSay);
        Assert.Equal(4, (int)AssistAction.FollowUpQuestions);
    }

    [Fact]
    public void RequestPinsItsTemplateVersionAndPreservesExistingDefault()
    {
        AssistRequest existingCall = CreateRequest(AssistAction.AnswerQuestion, question: "Synthetic private question");
        AssistRequest pinned = CreateRequest(AssistAction.FollowUpQuestions, templateVersion: 2);
        var generation = new GenerationConfiguration(new ProviderConfigurationReference("openai", "fixture-config"),
            "fixture-model", "fixture-capability");
        var snapshot = new ContextSnapshot(pinned, generation, []);

        Assert.Equal(1, existingCall.ActionTemplateVersion);
        Assert.Equal(2, snapshot.Request.ActionTemplateVersion);
        Assert.Equal(AssistAction.FollowUpQuestions, snapshot.Request.Action);
        Assert.Equal(pinned.ProfileVersionId, snapshot.Request.ProfileVersionId);
        Assert.Equal(generation, snapshot.Generation);
        Assert.DoesNotContain("Synthetic private question", existingCall.ToString(), StringComparison.Ordinal);
        Assert.ThrowsAny<ArgumentOutOfRangeException>(() => CreateRequest(AssistAction.Summarize, templateVersion: 0));
        Assert.ThrowsAny<ArgumentOutOfRangeException>(() => CreateRequest(AssistAction.Summarize, templateVersion: -1));
        Assert.ThrowsAny<ArgumentException>(() => CreateRequest((AssistAction)999));
    }

    [Theory]
    [InlineData(AssistAction.SuggestWhatToSay)]
    [InlineData(AssistAction.FollowUpQuestions)]
    public void NewActionsDoNotAcceptAHiddenQuestion(AssistAction action)
    {
        Assert.ThrowsAny<ArgumentException>(() => CreateRequest(action, question: "Synthetic hidden question"));
    }

    [Theory]
    [InlineData(AssistAction.AnswerQuestion, "Sidecue.Actions.v1.ask.txt")]
    [InlineData(AssistAction.Summarize, "Sidecue.Actions.v1.recap.txt")]
    [InlineData(AssistAction.NextSteps, "Sidecue.Actions.v1.next-steps.txt")]
    [InlineData(AssistAction.SuggestWhatToSay, "Sidecue.Actions.v1.suggest.txt")]
    [InlineData(AssistAction.FollowUpQuestions, "Sidecue.Actions.v1.follow-up-questions.txt")]
    public void SupportedActionsLoadTheirVersionedProductResource(AssistAction action, string resourceName)
    {
        Assert.Equal(1, ActionInstructionCatalog.CurrentVersion);
        Assert.True(ActionInstructionCatalog.TryGet(action, 1, out string? instruction));
        Assert.False(string.IsNullOrWhiteSpace(instruction));
        Assert.NotNull(instruction);

        using Stream? stream = typeof(ActionInstructionCatalog).Assembly.GetManifestResourceStream(resourceName);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        Assert.Equal(reader.ReadToEnd().Trim(), instruction.Trim());
    }

    [Fact]
    public void TemplatesAreDistinctAndUnsupportedVersionsHaveNoFallback()
    {
        var instructions = new List<string>();
        foreach (AssistAction action in Enum.GetValues<AssistAction>())
        {
            Assert.True(ActionInstructionCatalog.TryGet(action, 1, out string? instruction));
            Assert.NotNull(instruction);
            instructions.Add(instruction);
            Assert.False(ActionInstructionCatalog.TryGet(action, 2, out _));
            Assert.False(ActionInstructionCatalog.TryGet(action, 0, out _));
        }

        Assert.Equal(5, instructions.Distinct(StringComparer.Ordinal).Count());
        Assert.False(ActionInstructionCatalog.TryGet((AssistAction)999, 1, out _));
    }

    [Theory]
    [InlineData(AssistAction.AnswerQuestion)]
    [InlineData(AssistAction.Summarize)]
    [InlineData(AssistAction.NextSteps)]
    [InlineData(AssistAction.SuggestWhatToSay)]
    [InlineData(AssistAction.FollowUpQuestions)]
    public void EachProductInstructionAddressesMissingEvidenceAndUnauthorizedActions(AssistAction action)
    {
        Assert.True(ActionInstructionCatalog.TryGet(action, 1, out string? instruction));
        Assert.NotNull(instruction);
        Assert.Contains("insufficient", instruction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("do not invent facts", instruction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("owners", instruction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("due dates", instruction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("do not execute code", instruction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("send messages", instruction, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EmbeddedResourcesContainOnlyTheExpectedProductPromptSet()
    {
        string[] names = typeof(ActionInstructionCatalog).Assembly.GetManifestResourceNames();
        string[] actions = names.Where(name => name.StartsWith("Sidecue.Actions.v1.", StringComparison.Ordinal)).ToArray();

        Assert.Equal(5, actions.Length);
        Assert.All(names, name =>
        {
            Assert.DoesNotContain("agent-prompts", name, StringComparison.OrdinalIgnoreCase);
            string path = "/" + name.Replace('.', '/').Replace('\\', '/') + "/";
            Assert.DoesNotContain("/source/", path, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/evidence/", path, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/private/", path, StringComparison.OrdinalIgnoreCase);
        });

        string output = Path.GetDirectoryName(typeof(ActionInstructionCatalog).Assembly.Location)!;
        foreach (string prohibited in new[] { "agent-prompts", "source", "evidence", "private" })
            Assert.False(Directory.Exists(Path.Combine(output, prohibited)));
    }

    private static AssistRequest CreateRequest(AssistAction action, string? question = null, int? templateVersion = null)
    {
        var fence = new AnswerFence(ContractSamples.Session, new ContextEpoch(1), ContractSamples.Request);
        var cutoff = new TranscriptCommitVersion(1);
        var budget = new TokenBudget(1_000, 100);
        return templateVersion is { } version
            ? new AssistRequest(ContractVersion.Current, fence, action, ContractSamples.Profile, cutoff,
                ContractSamples.Position(), AssistOutputProfile.Concise, budget, "en", question, version)
            : new AssistRequest(ContractVersion.Current, fence, action, ContractSamples.Profile, cutoff,
                ContractSamples.Position(), AssistOutputProfile.Concise, budget, "en", question);
    }
}
