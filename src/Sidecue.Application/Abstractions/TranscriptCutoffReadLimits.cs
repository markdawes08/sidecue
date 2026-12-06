namespace Sidecue.Application.Abstractions;

/// <summary>Bounds the number of records and encoded variable fields in one cutoff read.</summary>
/// <remarks>
/// These ceilings do not measure exact managed heap use, SQLite native memory, or execution time.
/// A reader must fail explicitly instead of returning a partial transcript when a limit is exceeded.
/// </remarks>
public sealed record TranscriptCutoffReadLimits
{
    public const int MaximumEntries = 4_096;
    public const long MaximumEncodedBytes = 4_194_304;

    public static TranscriptCutoffReadLimits Default { get; } = new(MaximumEntries, MaximumEncodedBytes);

    public TranscriptCutoffReadLimits(int maxEntries, long maxEncodedBytes)
    {
        if (maxEntries is < 1 or > MaximumEntries) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        if (maxEncodedBytes is < 1 or > MaximumEncodedBytes) throw new ArgumentOutOfRangeException(nameof(maxEncodedBytes));
        MaxEntries = maxEntries;
        MaxEncodedBytes = maxEncodedBytes;
    }

    public int MaxEntries { get; }
    public long MaxEncodedBytes { get; }
}

public enum TranscriptCutoffLimitKind { EntryCount, EncodedBytes }

/// <summary>Signals a capacity limit without classifying valid stored data as corrupt.</summary>
public sealed class TranscriptCutoffLimitExceededException : Exception
{
    public TranscriptCutoffLimitExceededException(TranscriptCutoffLimitKind kind)
        : base("The requested transcript exceeds the supported context read limit.")
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        Kind = kind;
    }

    public TranscriptCutoffLimitKind Kind { get; }
}
