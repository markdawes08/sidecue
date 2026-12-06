namespace Sidecue.Application.Context;

/// <summary>Bounds the live latest-revision projection, not the volume scanned.</summary>
public sealed record TranscriptReductionLimits
{
    public const int MaximumSegments = 4_096;
    public const int MaximumTextCharacters = 1_048_576;
    public const int MaximumSpeakerCharacters = 1_048_576;
    public const int MaximumIntervals = 16_384;
    public const int MaximumSpeakerItems = 16_384;

    public static TranscriptReductionLimits Default { get; } = new(MaximumSegments, MaximumTextCharacters,
        MaximumSpeakerCharacters, MaximumIntervals, MaximumSpeakerItems);

    public TranscriptReductionLimits(int maxSegments, int maxTextCharacters, int maxSpeakerCharacters,
        int maxIntervals, int maxSpeakerItems)
    {
        if (maxSegments is < 1 or > MaximumSegments) throw new ArgumentOutOfRangeException(nameof(maxSegments));
        if (maxTextCharacters is < 1 or > MaximumTextCharacters) throw new ArgumentOutOfRangeException(nameof(maxTextCharacters));
        if (maxSpeakerCharacters is < 1 or > MaximumSpeakerCharacters) throw new ArgumentOutOfRangeException(nameof(maxSpeakerCharacters));
        if (maxIntervals is < 1 or > MaximumIntervals) throw new ArgumentOutOfRangeException(nameof(maxIntervals));
        if (maxSpeakerItems is < 1 or > MaximumSpeakerItems) throw new ArgumentOutOfRangeException(nameof(maxSpeakerItems));
        MaxSegments = maxSegments;
        MaxTextCharacters = maxTextCharacters;
        MaxSpeakerCharacters = maxSpeakerCharacters;
        MaxIntervals = maxIntervals;
        MaxSpeakerItems = maxSpeakerItems;
    }

    public int MaxSegments { get; }
    public int MaxTextCharacters { get; }
    public int MaxSpeakerCharacters { get; }
    public int MaxIntervals { get; }
    public int MaxSpeakerItems { get; }
}

public enum TranscriptReductionLimitKind { SegmentCount, TextCharacters, SpeakerCharacters, Intervals, SpeakerItems, GapCount }

/// <summary>Signals a bounded projection limit without including stored content.</summary>
public sealed class TranscriptReductionCapacityException : Exception
{
    public TranscriptReductionCapacityException(TranscriptReductionLimitKind kind)
        : base("The transcript exceeds the supported context projection limit.")
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        Kind = kind;
    }

    public TranscriptReductionLimitKind Kind { get; }
}
