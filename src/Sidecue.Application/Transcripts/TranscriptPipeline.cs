using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Sidecue.Application.Abstractions;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Transcripts;

/// <summary>A capture run and its corresponding transcription request.</summary>
public sealed record TranscriptPipelineSource(IAudioCaptureRun Capture, TranscriptionRequest Request);

public enum TranscriptPipelineUpdateKind
{
    Partial,
    Retraction,
    Pending,
    Committed,
    AlreadyCommitted,
    Status,
    Boundary
}

/// <summary>A serialized observation from the pipeline. A receipt is present only after a store commit.</summary>
public sealed record TranscriptPipelineUpdate(
    TranscriptPipelineUpdateKind Kind,
    TranscriptEvent Event,
    CommitReceipt? Receipt = null)
{
    public override string ToString() => $"TranscriptPipelineUpdate {{ Kind = {Kind}, EventId = {Event.Header.EventId} }}";
}

/// <summary>Routes two independently captured streams through transcription and durable storage.</summary>
/// <remarks>
/// The pipeline owns the supplied capture runs once RunAsync starts. Its bounded queue
/// applies backpressure to transcription rather than dropping finalized events or gaps.
/// The legacy update callback is awaited. The presentation feed only receives bounded in-memory updates.
/// Any error ends the run and is returned to the caller; an ambiguous store failure does
/// not produce a committed update. Lifecycle fencing and recovery are separate work.
/// </remarks>
public sealed class TranscriptPipeline
{
    // Two sources, up to six connections each, and 4,096 segments per connection
    // under the current Deepgram limits. Retain identities and revisions without text.
    private const int MaximumRetainedRetractions = 49_152;
    private readonly ISessionStore store;
    private readonly IStreamingTranscriber transcriber;
    private readonly int projectionCapacity;
    private readonly int maximumEventBytes;
    private readonly Channel<TranscriptEvent> events;
    private readonly TranscriptPresentationFeed? presentation;
    private long backpressureCount;
    private int started;
    private int terminalSpeechFailure;

    public TranscriptPipeline(ISessionStore store, IStreamingTranscriber transcriber, int capacity, int projectionCapacity,
        int maximumEventBytes = 262_144)
        : this(store, transcriber, capacity, projectionCapacity, null, maximumEventBytes)
    {
    }

    internal TranscriptPipeline(ISessionStore store, IStreamingTranscriber transcriber, int capacity, int projectionCapacity,
        TranscriptPresentationFeed? presentation, int maximumEventBytes = 262_144)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(transcriber);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(projectionCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumEventBytes);
        this.store = store;
        this.transcriber = transcriber;
        this.projectionCapacity = projectionCapacity;
        this.maximumEventBytes = maximumEventBytes;
        this.presentation = presentation;
        Capacity = capacity;
        events = Channel.CreateBounded<TranscriptEvent>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    }

    public int Capacity { get; }

    /// <summary>Number of events waiting in the bounded queue, excluding the active write.</summary>
    public int PendingCount => events.Reader.Count;

    /// <summary>Number of times a producer had to wait for queue capacity.</summary>
    public long BackpressureCount => Interlocked.Read(ref backpressureCount);

    /// <summary>Durable writes requiring reconciliation after an interrupted run.</summary>
    /// <remarks>Available after RunAsync returns. A write may have committed before the interruption.</remarks>
    public ImmutableArray<TranscriptEvent> InterruptedWrites { get; private set; } = [];

    /// <summary>Identities of durable events rejected before their payload could be retained.</summary>
    public ImmutableArray<TranscriptEventHeader> UnretainedWrites { get; private set; } = [];

    /// <summary>True when interrupted sources may contain evidence the pipeline did not receive.</summary>
    public bool CoverageMayBeIncomplete { get; private set; }

    /// <summary>Whether a validated source reported a terminal transcription failure.</summary>
    /// <remarks>This remains true even if a later status is published or the run is retired.</remarks>
    internal bool HasTerminalSpeechFailure => Volatile.Read(ref terminalSpeechFailure) != 0;

    /// <summary>Runs one session. Updates are delivered in the order processed by the writer.</summary>
    public async Task RunAsync(IReadOnlyList<TranscriptPipelineSource> sources,
        Func<TranscriptPipelineUpdate, CancellationToken, ValueTask> publish, CancellationToken ct,
        Func<TranscriptEvent, bool>? accept = null, SemaphoreSlim? serialization = null,
        Func<TranscriptEvent, bool>? beginWrite = null, Action? writeConfirmed = null,
        Func<TranscriptEvent, CancellationToken, ValueTask<bool>>? trackPending = null, Action<TranscriptEventHeader>? rejectedWrite = null,
        bool retainInterruptedWrites = true, Action<TranscriptEvent>? discardPending = null,
        Func<TranscriptEvent, bool>? stageEligible = null, Action? endStaging = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(publish);
        if (sources.Count != 2)
        {
            throw new ArgumentException("Exactly two source runs are required.", nameof(sources));
        }
        foreach (var source in sources)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(source.Capture);
            ArgumentNullException.ThrowIfNull(source.Request);
        }
        if (sources[0].Request.Source.SessionId != sources[1].Request.Source.SessionId ||
            sources[0].Request.Source.SourceId == sources[1].Request.Source.SourceId ||
            sources[0].Request.StreamStart.TimelineEpoch != sources[1].Request.StreamStart.TimelineEpoch ||
            ReferenceEquals(sources[0].Capture, sources[1].Capture))
        {
            throw new ArgumentException("Source runs must be distinct and belong to one session.", nameof(sources));
        }
        if (Interlocked.Exchange(ref started, 1) != 0)
        {
            throw new InvalidOperationException("A transcript pipeline can run only once.");
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ExceptionDispatchInfo? producerFailure = null;
        var held = new TranscriptEvent?[sources.Count];
        var rejected = new TranscriptEventHeader?[sources.Count];
        TranscriptEvent? processing = null;
        var producers = sources.Select(ProduceAsync).ToArray();
        var completion = CompleteAsync();
        var projections = new Dictionary<(SourceIdentity Source, SegmentId Segment), TranscriptSegmentProjection>();
        var retractions = new Dictionary<(SourceIdentity Source, SegmentId Segment), SegmentRevision>();
        ExceptionDispatchInfo? failure = null;
        try
        {
            await foreach (var item in events.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                processing = item;
                if (serialization is not null) await serialization.WaitAsync(stop.Token).ConfigureAwait(false);
                try
                {
                    if (accept is null || accept(item))
                        await ProcessAsync(item, projections, retractions, publish, accept, beginWrite, writeConfirmed, discardPending, stop.Token)
                            .ConfigureAwait(false);
                    else if (IsDurable(item)) discardPending?.Invoke(item);
                }
                finally { serialization?.Release(); }
                processing = null;
            }
            await completion.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = ExceptionDispatchInfo.Capture(error);
            stop.Cancel();
            try { await completion.ConfigureAwait(false); }
            catch (Exception) when (stop.IsCancellationRequested) { }
            if (error is OperationCanceledException && !ct.IsCancellationRequested && producerFailure is not null)
            {
                failure = producerFailure;
            }
        }
        finally
        {
            stop.Cancel();
            var interrupted = ImmutableArray.CreateBuilder<TranscriptEvent>();
            var unretained = ImmutableArray.CreateBuilder<TranscriptEventHeader>();
            if (retainInterruptedWrites && failure is not null && IsDurable(processing)) { interrupted.Add(processing!); }
            while (events.Reader.TryRead(out var queued))
            {
                if (retainInterruptedWrites && failure is not null && IsDurable(queued)) { interrupted.Add(queued); }
            }
            for (var index = 0; index < held.Length; index++)
            {
                if (retainInterruptedWrites && failure is not null && IsDurable(held[index])) { interrupted.Add(held[index]!); }
                if (failure is not null && rejected[index] is { } header) { unretained.Add(header); }
            }
            InterruptedWrites = interrupted.ToImmutable();
            UnretainedWrites = unretained.ToImmutable();
            CoverageMayBeIncomplete = failure is not null;
            foreach (var source in sources)
            {
                try { await source.Capture.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { failure ??= ExceptionDispatchInfo.Capture(error); }
            }
        }
        failure?.Throw();

        async Task ProduceAsync(TranscriptPipelineSource source, int index)
        {
            TranscriptEvent? inspected = null;
            try
            {
                await foreach (var item in transcriber.TranscribeAsync(source.Request,
                    source.Capture.ReadFramesAsync(stop.Token), stop.Token).WithCancellation(stop.Token).ConfigureAwait(false))
                {
                    inspected = item;
                    if (item.Header.Source.SessionId != source.Request.Source.SessionId ||
                        item.Header.Source.SourceId != source.Request.Source.SourceId ||
                        item.Header.Source.StreamEpoch.Value < source.Request.Source.StreamEpoch.Value)
                    {
                        throw new InvalidOperationException("The transcriber returned an event for a different source.");
                    }
                    ValidateEvent(item, source.Request);
                    // The upload gate can reject status events from a later provider
                    // connection epoch. Such a terminal failure still makes the run
                    // incomplete, even though it does not authorize that epoch's text.
                    if (item is StreamStatus { State: TranscriptionStreamState.Failed })
                        Interlocked.Exchange(ref terminalSpeechFailure, 1);
                    bool staging = false;
                    if (IsDurable(item) && stageEligible is not null)
                    {
                        if (!stageEligible(item))
                        {
                            inspected = null;
                            continue;
                        }
                        staging = true;
                    }
                    try
                    {
                        if (IsDurable(item) && trackPending is not null &&
                            !await trackPending(item, stop.Token).ConfigureAwait(false))
                        {
                            inspected = null;
                            throw new InvalidOperationException("The bounded unsaved transcript buffer is full.");
                        }
                    }
                    finally { if (staging) endStaging?.Invoke(); }
                    held[index] = item;
                    inspected = null;
                    if (!events.Writer.TryWrite(item))
                    {
                        Interlocked.Increment(ref backpressureCount);
                        await events.Writer.WriteAsync(item, stop.Token).ConfigureAwait(false);
                    }
                    held[index] = null;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                if (IsDurable(inspected))
                {
                    rejected[index] = inspected!.Header;
                    rejectedWrite?.Invoke(inspected.Header);
                }
                Interlocked.CompareExchange(ref producerFailure, ExceptionDispatchInfo.Capture(error), null);
                events.Writer.TryComplete(error);
                stop.Cancel();
                throw;
            }
        }

        async Task CompleteAsync()
        {
            try
            {
                await Task.WhenAll(producers).ConfigureAwait(false);
                events.Writer.TryComplete();
            }
            catch (Exception error)
            {
                events.Writer.TryComplete(error);
                throw;
            }
        }
    }

    private static bool IsDurable(TranscriptEvent? item) => item is FinalSegment or FinalAmendment or TranscriptGap;

    private async Task ProcessAsync(TranscriptEvent item,
        Dictionary<(SourceIdentity Source, SegmentId Segment), TranscriptSegmentProjection> projections,
        Dictionary<(SourceIdentity Source, SegmentId Segment), SegmentRevision> retractions,
        Func<TranscriptPipelineUpdate, CancellationToken, ValueTask> publish,
        Func<TranscriptEvent, bool>? accept, Func<TranscriptEvent, bool>? beginWrite,
        Action? writeConfirmed, Action<TranscriptEvent>? discardPending, CancellationToken ct)
    {
        switch (item)
        {
            case PartialSegment partial:
            {
                var key = (partial.Header.Source, partial.SegmentId);
                if (retractions.TryGetValue(key, out var retracted) && partial.Revision.Value <= retracted.Value)
                    break;
                if (!projections.TryGetValue(key, out var projection))
                {
                    if (await IsFinalizedAsync(key).ConfigureAwait(false)) break;
                    if (projections.Count >= projectionCapacity)
                        throw new InvalidOperationException("The transcript projection limit was reached.");
                    projection = new TranscriptSegmentProjection(key.Source, key.SegmentId);
                    projections.Add(key, projection);
                    // The new active revision is higher than the remembered retraction.
                    retractions.Remove(key);
                }
                if (projection.TryApplyPartial(partial))
                {
                    presentation?.Observe(partial);
                    await publish(new(TranscriptPipelineUpdateKind.Partial, partial), ct).ConfigureAwait(false);
                }
                break;
            }
            case PartialSegmentRetraction retraction:
            {
                var key = (retraction.Header.Source, retraction.SegmentId);
                if (projections.TryGetValue(key, out var projection))
                {
                    projection.ObserveRetraction(retraction);
                    if (projection.Partial is not null) break;
                }
                else if (retractions.TryGetValue(key, out var previous))
                {
                    if (retraction.Revision.Value <= previous.Value) break;
                }
                else if (await IsFinalizedAsync(key).ConfigureAwait(false))
                {
                    break;
                }

                if (retractions.Count >= MaximumRetainedRetractions && !retractions.ContainsKey(key))
                    throw new InvalidOperationException("The transcript retraction history limit was reached.");
                retractions[key] = retraction.Revision;
                presentation?.Observe(retraction);
                if (projections.Remove(key))
                {
                    await publish(new(TranscriptPipelineUpdateKind.Retraction, retraction), ct).ConfigureAwait(false);
                }
                break;
            }
            case FinalSegment or FinalAmendment or TranscriptGap:
                var write = new TranscriptWrite(ContractVersion.Current, item);
                await publish(new(TranscriptPipelineUpdateKind.Pending, item), ct).ConfigureAwait(false);
                if (accept is not null && !accept(item)) { discardPending?.Invoke(item); return; }
                if (beginWrite is not null && !beginWrite(item)) { discardPending?.Invoke(item); return; }
                var receipt = await store.CommitTranscriptAsync(write, ct).ConfigureAwait(false);
                if (receipt.Source != item.Header.Source || receipt.EventId != item.Header.EventId)
                {
                    throw new InvalidOperationException("The transcript store returned a receipt for a different event.");
                }
                writeConfirmed?.Invoke();
                if (accept is not null && !accept(item)) return;
                if (item is FinalSegment final)
                {
                    RetireCommittedSegment(final.Header.Source, final.SegmentId);
                }
                else if (item is FinalAmendment amendment)
                {
                    RetireCommittedSegment(amendment.Header.Source, amendment.SegmentId);
                }
                var kind = receipt.Disposition == TranscriptCommitDisposition.Applied
                    ? TranscriptPipelineUpdateKind.Committed : TranscriptPipelineUpdateKind.AlreadyCommitted;
                await publish(new(kind, item, receipt), ct).ConfigureAwait(false);
                break;
            case StreamStatus status:
                presentation?.Observe(status);
                await publish(new(TranscriptPipelineUpdateKind.Status, status), ct).ConfigureAwait(false);
                break;
            case UtteranceBoundary:
                await publish(new(TranscriptPipelineUpdateKind.Boundary, item), ct).ConfigureAwait(false);
                break;
            default:
                throw new InvalidOperationException("The transcriber returned an unsupported event.");
        }

        void RetireCommittedSegment(SourceIdentity source, SegmentId segment)
        {
            var key = (source, segment);
            projections.Remove(key);
            retractions.Remove(key);
        }

        async Task<bool> IsFinalizedAsync((SourceIdentity Source, SegmentId Segment) key)
        {
            // The scoped store lookup remains authoritative after a projection is retired,
            // including across pipeline restarts. The serialized writer owns session writes.
            var lookup = await store.LookupFinalizedSegmentAsync(key.Source, key.Segment, ct).ConfigureAwait(false);
            if (lookup is null || lookup.Source != key.Source || lookup.SegmentId != key.Segment)
                throw new InvalidOperationException("The transcript store returned a lookup for a different segment.");
            if (lookup.IsFinalized) retractions.Remove(key);
            return lookup.IsFinalized;
        }
    }

    private void ValidateEvent(TranscriptEvent item, TranscriptionRequest request)
    {
        // Account for UTF-16 text, per-object metadata and each interval/span.
        // Reject oversized provider results before they enter the bounded staging queue.
        long bytes = 512;
        void AddText(string? value)
        {
            if (value is not null) { bytes += 32L + 2L * value.Length; }
        }
        void AddIntervals(IEnumerable<TimelineInterval> intervals)
        {
            foreach (var interval in intervals)
            {
                if (interval.TimelineEpoch != request.StreamStart.TimelineEpoch)
                {
                    throw new InvalidOperationException("The transcriber returned an event on a different timeline.");
                }
                bytes += 96;
            }
        }
        void AddSpans(IEnumerable<WordSpeakerSpan> spans)
        {
            foreach (var span in spans)
            {
                bytes += 128;
                AddText(span.Speaker.ProviderSpeakerId);
                AddIntervals(span.Intervals);
            }
        }
        switch (item)
        {
            case PartialSegment partial:
                AddText(partial.Text);
                AddText(partial.Speaker?.ProviderSpeakerId);
                AddIntervals([partial.Interval]);
                AddSpans(partial.SpeakerSpans);
                break;
            case FinalSegment final:
                AddText(final.Text);
                AddText(final.Speaker?.ProviderSpeakerId);
                AddIntervals(final.Intervals);
                AddSpans(final.SpeakerSpans);
                break;
            case FinalAmendment amendment:
                AddText(amendment.Text);
                AddText(amendment.Speaker?.ProviderSpeakerId);
                AddIntervals(amendment.Intervals);
                AddSpans(amendment.SpeakerSpans);
                break;
            case TranscriptGap gap:
                AddIntervals([gap.Interval]);
                break;
            case UtteranceBoundary boundary when boundary.Position.TimelineEpoch != request.StreamStart.TimelineEpoch:
                throw new InvalidOperationException("The transcriber returned an event on a different timeline.");
        }
        if (bytes > maximumEventBytes)
        {
            throw new InvalidOperationException("The transcriber returned an event exceeding the configured memory limit.");
        }
    }
}
