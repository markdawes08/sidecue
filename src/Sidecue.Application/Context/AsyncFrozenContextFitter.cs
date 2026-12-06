using System.Collections.Immutable;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Context;

/// <summary>Counts a complete frozen candidate using its matching immutable profile.</summary>
/// <remarks>
/// A production counter must count the exact transmitted format and be explicitly enabled by its
/// owner. Calling a remote counter may transmit context. This interface does not authorize a send.
/// </remarks>
public interface IAsyncTranscriptContextTokenCounter
{
    Task<int> CountInputTokensAsync(ContextSnapshot snapshot, AssistanceProfileVersion profile,
        CancellationToken cancellationToken);
}

public enum ContextFitOutcome { Fitted, Exhausted, Busy, CounterFailed }

/// <summary>A content-free result; a snapshot exists only for a measured fitting candidate.</summary>
public sealed record ContextFitResult(ContextFitOutcome Outcome, ContextSnapshot? Snapshot = null)
{
    /// <summary>The content-free error category when counting failed; otherwise null.</summary>
    public EventErrorCategory? Error { get; init; }

    public override string ToString() => $"ContextFitResult {{ Outcome = {Outcome} }}";
}

/// <summary>Fits an already frozen transcript-only snapshot using bounded asynchronous counts.</summary>
/// <remarks>
/// This component does not read storage, validate profile provenance, authorize providers or fence
/// lifecycle transitions. One run or deferred cleanup is admitted per instance. The caller must
/// recheck request authority before using the result. The counter's internal work is not bounded by
/// this component. The selection first removes provisional evidence, then older finalized evidence;
/// it is a finite recency heuristic, not an optimality guarantee. A cancellation racing completion
/// is resolved by the local completion/cancellation decision and still requires an authority check.
/// </remarks>
public sealed class AsyncFrozenContextFitter
{
    private const int MaximumAttempts = 8;
    private const int MaximumTranscriptEntries = 4096;
    private const int MaximumIntervals = 16_384;
    private const int MaximumOmissions = 256;
    private const int MaximumCitationCharacters = 256;
    private const int MaximumRetainedCharacters = 1_048_576;
    private const int MaximumSpeakerMetadataItems = 16_384;
    private readonly IAsyncTranscriptContextTokenCounter counter;
    private readonly int maxAttempts;
    private int busy;

    // A privately owned fitter can still be settling a cancellation after FitAsync has
    // returned. Let its owner reject new work before reading storage in that interval.
    internal bool IsBusy => Volatile.Read(ref busy) != 0;

    public AsyncFrozenContextFitter(IAsyncTranscriptContextTokenCounter counter, int maxAttempts = MaximumAttempts)
    {
        this.counter = counter ?? throw new ArgumentNullException(nameof(counter));
        if (maxAttempts is < 1 or > MaximumAttempts) throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        this.maxAttempts = maxAttempts;
    }

    public Task<ContextFitResult> FitAsync(ContextSnapshot snapshot, AssistanceProfileVersion profile,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            return Task.FromResult(new ContextFitResult(ContextFitOutcome.Busy));
        // External counters can block before returning a Task. The caller's dispatcher must never
        // run counter work, its callbacks, or the bounded candidate-building work.
        return Task.Run(() => CoordinateAsync(snapshot, profile, cancellationToken), CancellationToken.None);
    }

    private async Task<ContextFitResult> CoordinateAsync(ContextSnapshot snapshot,
        AssistanceProfileVersion profile, CancellationToken callerToken)
    {
        var counterCancellation = new CancellationTokenSource();
        var signal = new CancellationSignal();
        using var registration = callerToken.UnsafeRegister(static state => ((CancellationSignal)state!).Cancel(), signal);
        Task<ContextFitResult> worker = Task.Run(() => FitCoreAsync(snapshot, profile, callerToken,
            counterCancellation.Token), CancellationToken.None);
        await Task.WhenAny(worker, signal.Cancelled.Task).ConfigureAwait(false);
        if (callerToken.IsCancellationRequested) signal.Cancel();
        if (!worker.IsCompleted || !signal.TryComplete())
        {
            Task cancellation = Task.Run(() => CancelCounter(counterCancellation), CancellationToken.None);
            _ = ReleaseAfterAsync(worker, cancellation, counterCancellation);
            throw new OperationCanceledException(callerToken);
        }

        try { return await worker.ConfigureAwait(false); }
        finally { counterCancellation.Dispose(); Interlocked.Exchange(ref busy, 0); }
    }

    private async Task<ContextFitResult> FitCoreAsync(ContextSnapshot snapshot,
        AssistanceProfileVersion profile, CancellationToken callerToken, CancellationToken counterToken)
    {
        callerToken.ThrowIfCancellationRequested();
        ValidateMetadata(snapshot, profile);
        ValidateConfiguration(snapshot, profile);
        callerToken.ThrowIfCancellationRequested();

        var ranked = snapshot.Transcript.Select((entry, index) => new RankedEntry(index, entry,
                Intervals(entry.FinalEvent)[^1].End.Offset.Value))
            .OrderByDescending(item => item.EndOffset)
            .ThenBy(item => item.Entry.FinalEvent.Header.Source.SourceId.Value)
            .ThenBy(item => Segment(item.Entry.FinalEvent).Value)
            .ThenBy(item => item.Entry.FinalEvent.Header.Source.StreamEpoch.Value)
            .ThenBy(item => item.Entry.CitationId.Value, StringComparer.Ordinal)
            .ToArray();
        int retained = ranked.Length;
        bool retainProvisional = snapshot.Provisional is not null;
        ContextSnapshot candidate = snapshot;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            callerToken.ThrowIfCancellationRequested();
            int count;
            try { count = await counter.CountInputTokensAsync(candidate, profile, counterToken).ConfigureAwait(false); }
            catch (ContextTokenCountException error)
            {
                callerToken.ThrowIfCancellationRequested();
                return new ContextFitResult(ContextFitOutcome.CounterFailed) { Error = error.Category };
            }
            catch (Exception error) when (IsOperational(error))
            {
                callerToken.ThrowIfCancellationRequested();
                return new ContextFitResult(ContextFitOutcome.CounterFailed) { Error = EventErrorCategory.ProviderUnavailable };
            }
            callerToken.ThrowIfCancellationRequested();
            if (count < 0)
                return new ContextFitResult(ContextFitOutcome.CounterFailed) { Error = EventErrorCategory.ProtocolConflict };
            if (count <= snapshot.Request.Budget.InputTokens)
                return new ContextFitResult(ContextFitOutcome.Fitted, candidate);
            if (attempt == maxAttempts - 1 || (retained == 0 && !retainProvisional)) break;

            // Reserve the last measurement for an empty candidate when possible. Every returned
            // candidate is counted in its final form, including its omission markers.
            if (attempt == maxAttempts - 2) { retained = 0; retainProvisional = false; }
            else if (retainProvisional) retainProvisional = false;
            else retained /= 2;
            candidate = BuildCandidate(snapshot, ranked, retained, retainProvisional);
        }
        return new ContextFitResult(ContextFitOutcome.Exhausted);
    }

    private static ContextSnapshot BuildCandidate(ContextSnapshot original, RankedEntry[] ranked,
        int retained, bool retainProvisional)
    {
        var kept = new HashSet<int>(ranked.Take(retained).Select(item => item.Index));
        var entries = original.Transcript.Where((_, index) => kept.Contains(index)).ToArray();
        int omittedFinals = original.Transcript.Length - retained;
        bool omittedProvisional = original.Provisional is not null && !retainProvisional;
        var counts = new Dictionary<ContextOmissionReason, int>();
        var order = new List<ContextOmissionReason>();
        foreach (ContextOmission omission in original.Omissions) Add(omission.Reason, omission.Count);
        if (omittedFinals != 0) Add(ContextOmissionReason.TokenBudget, omittedFinals);
        if (omittedProvisional) Add(ContextOmissionReason.ProvisionalExcluded, 1);
        var omissions = order.Select(reason => new ContextOmission(reason, counts[reason]));
        return new ContextSnapshot(original.Request, original.Generation, entries,
            retainProvisional ? original.Provisional : null, omissions, original.Gaps);

        void Add(ContextOmissionReason reason, int amount)
        {
            if (!counts.TryGetValue(reason, out int previous)) order.Add(reason);
            try { counts[reason] = checked(previous + amount); }
            catch (OverflowException) { throw new InvalidOperationException("Context omission count limit reached."); }
        }
    }

    private static void ValidateConfiguration(ContextSnapshot snapshot, AssistanceProfileVersion profile)
    {
        AssistRequest request = snapshot.Request;
        AssistanceModelSettings settings = request.OutputProfile switch
        {
            AssistOutputProfile.Concise => profile.Settings.Live,
            AssistOutputProfile.Detailed => profile.Settings.Detailed,
            _ => throw new ArgumentException("The request output profile is unsupported.", nameof(snapshot))
        };
        if (request.ProfileVersionId != profile.Id || snapshot.Generation != settings.Generation ||
            request.Budget.InputTokens > settings.Budget.InputTokens ||
            request.Budget.OutputTokens > settings.Budget.OutputTokens ||
            request.Budget.OutputTokens > settings.OutputLimit ||
            (long)request.Budget.InputTokens + request.Budget.OutputTokens > settings.ContextLimit)
            throw new ArgumentException("The snapshot does not match the supplied profile or its limits.", nameof(snapshot));
    }

    private static void ValidateMetadata(ContextSnapshot snapshot, AssistanceProfileVersion profile)
    {
        if (snapshot.Transcript.Length > MaximumTranscriptEntries || snapshot.Omissions.Length > MaximumOmissions)
            throw new ArgumentException("The snapshot exceeds the fitter metadata limits.", nameof(snapshot));
        int totalIntervals = 0;
        int speakerMetadata = 0;
        int textCharacters = 0;
        int metadataCharacters = 0;
        AddCharacters(ref metadataCharacters, profile.Settings.Behavior);
        AddCharacters(ref metadataCharacters, profile.Settings.NoteTemplate);
        AddCharacters(ref metadataCharacters, profile.Settings.FollowUpTemplate);
        AddCharacters(ref metadataCharacters, profile.Settings.OutputSchema);
        AddCharacters(ref metadataCharacters, snapshot.Request.Question);
        AddCharacters(ref metadataCharacters, snapshot.Request.Language);
        AddGeneration(snapshot.Generation);
        AddGeneration(profile.Settings.Live.Generation);
        AddGeneration(profile.Settings.Detailed.Generation);

        foreach (TranscriptContextEntry entry in snapshot.Transcript)
        {
            if (entry.CitationId.Value.Length > MaximumCitationCharacters)
                throw new ArgumentException("A snapshot citation exceeds the fitter limit.", nameof(snapshot));
            AddCharacters(ref metadataCharacters, entry.CitationId.Value);
            int count = Intervals(entry.FinalEvent).Length;
            if (count > MaximumIntervals - totalIntervals)
                throw new ArgumentException("The snapshot exceeds the fitter interval limit.", nameof(snapshot));
            totalIntervals += count;
            switch (entry.FinalEvent)
            {
                case FinalSegment final:
                    AddCharacters(ref textCharacters, final.Text);
                    AddSpeakers(final.Speaker, final.SpeakerSpans);
                    break;
                case FinalAmendment amendment:
                    AddCharacters(ref textCharacters, amendment.Text);
                    AddSpeakers(amendment.Speaker, amendment.SpeakerSpans);
                    break;
            }
        }
        if (snapshot.Provisional is { } provisional)
        {
            AddCharacters(ref textCharacters, provisional.Text);
            AddSpeakers(provisional.Speaker, provisional.SpeakerSpans);
        }

        // Detect an invalid aggregate before any counter sees the snapshot.
        var counts = new Dictionary<ContextOmissionReason, int>();
        foreach (ContextOmission omission in snapshot.Omissions)
        {
            counts.TryGetValue(omission.Reason, out int previous);
            if (omission.Count > int.MaxValue - previous)
                throw new ArgumentException("The snapshot omission counts exceed supported limits.", nameof(snapshot));
            counts[omission.Reason] = previous + omission.Count;
        }

        void AddGeneration(GenerationConfiguration generation)
        {
            AddCharacters(ref metadataCharacters, generation.Provider.ProviderId);
            AddCharacters(ref metadataCharacters, generation.Provider.ConfigurationVersion);
            AddCharacters(ref metadataCharacters, generation.ModelId);
            AddCharacters(ref metadataCharacters, generation.CapabilityVersion);
        }

        void AddSpeakers(SpeakerKey? speaker, ImmutableArray<WordSpeakerSpan> spans)
        {
            AddCharacters(ref metadataCharacters, speaker?.ProviderSpeakerId);
            if (spans.Length > MaximumSpeakerMetadataItems - speakerMetadata)
                throw new ArgumentException("The snapshot exceeds the fitter speaker metadata limit.", nameof(snapshot));
            speakerMetadata += spans.Length;
            foreach (WordSpeakerSpan span in spans)
            {
                if (span.Intervals.Length > MaximumSpeakerMetadataItems - speakerMetadata)
                    throw new ArgumentException("The snapshot exceeds the fitter speaker metadata limit.", nameof(snapshot));
                speakerMetadata += span.Intervals.Length;
                AddCharacters(ref metadataCharacters, span.Speaker.ProviderSpeakerId);
            }
        }

        static void AddCharacters(ref int total, string? value)
        {
            if (value is null) return;
            if (value.Length > MaximumRetainedCharacters - total)
                throw new ArgumentException("The snapshot or profile exceeds the fitter text limit.");
            total += value.Length;
        }
    }

    private static ImmutableArray<TimelineInterval> Intervals(TranscriptEvent item) => item switch
    {
        FinalSegment final => final.Intervals,
        FinalAmendment amendment => amendment.Intervals,
        _ => throw new ArgumentException("A finalized transcript entry is required.", nameof(item))
    };

    private static SegmentId Segment(TranscriptEvent item) => item switch
    {
        FinalSegment final => final.SegmentId,
        FinalAmendment amendment => amendment.SegmentId,
        _ => throw new ArgumentException("A finalized transcript entry is required.", nameof(item))
    };

    private static void CancelCounter(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (Exception error) when (IsOperational(error)) { }
    }

    private async Task ReleaseAfterAsync(Task worker, Task cancellation, CancellationTokenSource source)
    {
        try
        {
            try { await worker.ConfigureAwait(false); } catch (Exception error) when (IsOperational(error)) { }
            try { await cancellation.ConfigureAwait(false); } catch (Exception error) when (IsOperational(error)) { }
        }
        finally { source.Dispose(); Interlocked.Exchange(ref busy, 0); }
    }

    private static bool IsOperational(Exception error) => error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
    private sealed record RankedEntry(int Index, TranscriptContextEntry Entry, long EndOffset);

    private sealed class CancellationSignal
    {
        private int decision;
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Cancel()
        {
            if (Interlocked.CompareExchange(ref decision, 2, 0) == 0) Cancelled.TrySetResult();
        }
        public bool TryComplete() => Interlocked.CompareExchange(ref decision, 1, 0) == 0;
    }
}
