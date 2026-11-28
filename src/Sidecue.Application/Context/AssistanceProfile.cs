using Sidecue.Core.Contracts;

namespace Sidecue.Application.Context;

/// <summary>The stable identity shared by all versions of one assistance profile.</summary>
public readonly record struct AssistanceProfileId
{
    public AssistanceProfileId(Guid value)
    {
        if (value == Guid.Empty)
        {
            throw new ArgumentException("A profile identity is required.", nameof(value));
        }
        Value = value;
    }

    public Guid Value { get; }
}

/// <summary>Versioned model settings and limits for one response mode.</summary>
public sealed record AssistanceModelSettings
{
    public AssistanceModelSettings(GenerationConfiguration generation, TokenBudget budget, int contextLimit, int outputLimit)
    {
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputLimit);
        if (budget.OutputTokens > outputLimit || (long)budget.InputTokens + budget.OutputTokens > contextLimit)
        {
            throw new ArgumentException("The response budget exceeds the configured model limits.", nameof(budget));
        }

        Generation = generation;
        Budget = budget;
        ContextLimit = contextLimit;
        OutputLimit = outputLimit;
    }

    public GenerationConfiguration Generation { get; }
    public TokenBudget Budget { get; }
    public int ContextLimit { get; }
    public int OutputLimit { get; }
}

/// <summary>Prompt content and response-mode configuration pinned by a profile version.</summary>
public sealed record AssistanceProfileSettings
{
    public AssistanceProfileSettings(string behavior, string noteTemplate, string followUpTemplate, string? outputSchema,
        AssistanceModelSettings live, AssistanceModelSettings detailed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(behavior);
        ArgumentNullException.ThrowIfNull(noteTemplate);
        ArgumentNullException.ThrowIfNull(followUpTemplate);
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(detailed);

        Behavior = behavior;
        NoteTemplate = noteTemplate;
        FollowUpTemplate = followUpTemplate;
        OutputSchema = outputSchema;
        Live = live;
        Detailed = detailed;
    }

    public string Behavior { get; }
    public string NoteTemplate { get; }
    public string FollowUpTemplate { get; }
    public string? OutputSchema { get; }
    public AssistanceModelSettings Live { get; }
    public AssistanceModelSettings Detailed { get; }

    public override string ToString() => nameof(AssistanceProfileSettings);
}

/// <summary>One immutable revision that can be referenced by a request or artifact.</summary>
public sealed record AssistanceProfileVersion
{
    public AssistanceProfileVersion(AssistanceProfileId profileId, ProfileVersionId id, long number,
        AssistanceProfileSettings settings, DateTimeOffset createdUtc)
    {
        if (profileId.Value == Guid.Empty || id.Value == Guid.Empty)
        {
            throw new ArgumentException("A profile and version identity are required.");
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        ArgumentNullException.ThrowIfNull(settings);

        ProfileId = profileId;
        Id = id;
        Number = number;
        Settings = settings;
        CreatedUtc = createdUtc.ToUniversalTime();
    }

    public AssistanceProfileId ProfileId { get; }
    public ProfileVersionId Id { get; }
    public long Number { get; }
    public AssistanceProfileSettings Settings { get; }
    public DateTimeOffset CreatedUtc { get; }

    public override string ToString() => $"AssistanceProfileVersion {{ Id = {Id.Value}, Number = {Number} }}";
}
