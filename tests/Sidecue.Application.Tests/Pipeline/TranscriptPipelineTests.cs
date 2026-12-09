using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Pipeline;

public sealed class TranscriptPipelineTests
{
    private static readonly SessionId Session = new(new Guid("11111111-1111-1111-1111-111111111111"));
    private static readonly TimelineEpochId Timeline = new(new Guid("22222222-2222-2222-2222-222222222222"));
    private static readonly SegmentId Segment = new(new Guid("33333333-3333-3333-3333-333333333333"));
    private static readonly AudioFormat Format = new(16_000, 1, AudioSampleRepresentation.Pcm16, AudioByteOrder.LittleEndian);
    private static readonly TimelineInterval Interval = new(Position(0), Position(100_000));

    [Fact]
    public async Task TwoSourcesPublishProvisionalAndCommittedEvidenceOnlyAfterReceipts()
    {
        var microphone = Source(1);
        var playback = Source(2);
        var transcriber = new ScriptedTranscriber(microphone, playback);
        var store = new ControlledStore();
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        var micCapture = new SyntheticCapture(microphone);
        var playbackCapture = new SyntheticCapture(playback);
        var pipeline = new TranscriptPipeline(store, transcriber, capacity: 8, projectionCapacity: 8);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = pipeline.RunAsync(
            [new(micCapture, Request(microphone)), new(playbackCapture, Request(playback))],
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; },
            cancellation.Token);

        var micPartial = Partial(microphone, 1, "Microphone partial");
        var playbackPartial = Partial(playback, 1, "Playback partial");
        await transcriber.SendAsync(microphone, micPartial);
        await transcriber.SendAsync(playback, playbackPartial);
        var first = await ReadAsync(updates.Reader, cancellation.Token);
        var second = await ReadAsync(updates.Reader, cancellation.Token);
        Assert.Equal(TranscriptPipelineUpdateKind.Partial, first.Kind);
        Assert.Equal(TranscriptPipelineUpdateKind.Partial, second.Kind);
        Assert.Contains(new[] { first.Event, second.Event }, item => ReferenceEquals(item, micPartial));
        Assert.Contains(new[] { first.Event, second.Event }, item => ReferenceEquals(item, playbackPartial));

        var retraction = new PartialSegmentRetraction(Header(playback, 2), Segment, new SegmentRevision(1));
        await transcriber.SendAsync(playback, retraction);
        var retracted = await ReadAsync(updates.Reader, cancellation.Token);
        Assert.Equal(TranscriptPipelineUpdateKind.Retraction, retracted.Kind);
        Assert.Same(retraction, retracted.Event);
        await transcriber.SendAsync(playback, playbackPartial);
        var playbackBarrier = new StreamStatus(Header(playback, 4), TranscriptionStreamState.Live);
        await transcriber.SendAsync(playback, playbackBarrier);
        var playbackStatus = await ReadAsync(updates.Reader, cancellation.Token);
        Assert.Equal(TranscriptPipelineUpdateKind.Status, playbackStatus.Kind);
        Assert.Same(playbackBarrier, playbackStatus.Event);
        await transcriber.SendAsync(microphone, micPartial);
        var newerMicPartial = new PartialSegment(Header(microphone, 4), Segment, new SegmentRevision(2),
            Interval, "New microphone partial");
        await transcriber.SendAsync(microphone, newerMicPartial);
        var newer = await ReadAsync(updates.Reader, cancellation.Token);
        Assert.Equal(TranscriptPipelineUpdateKind.Partial, newer.Kind);
        Assert.Same(newerMicPartial, newer.Event);

        var final = Final(microphone, 5);
        await transcriber.SendAsync(microphone, final);
        var pending = await ReadAsync(updates.Reader, cancellation.Token);
        Assert.Equal(TranscriptPipelineUpdateKind.Pending, pending.Kind);
        Assert.Same(final, pending.Event);
        await store.FirstWriteStarted.Task.WaitAsync(cancellation.Token);
        Assert.Empty(store.Committed);
        Assert.False(updates.Reader.TryRead(out _));

        var gap = new TranscriptGap(Header(playback, 3), Interval, GapReason.TransportDisconnected, TimingCertainty.Unknown);
        await transcriber.SendAsync(playback, gap);
        var amendment = new FinalAmendment(Header(microphone, 6), Segment, new SegmentRevision(3),
            final.Revision, [Interval], TimingCertainty.Exact, "Synthetic amendment");
        await transcriber.SendAsync(microphone, amendment);
        store.AllowWrites.TrySetResult();
        transcriber.Complete();

        var remaining = await DrainAsync(updates.Reader, run, cancellation.Token);
        Assert.Contains(remaining, item => item.Kind == TranscriptPipelineUpdateKind.Committed && ReferenceEquals(item.Event, final));
        Assert.Contains(remaining, item => item.Kind == TranscriptPipelineUpdateKind.Committed && ReferenceEquals(item.Event, gap));
        Assert.Contains(remaining, item => item.Kind == TranscriptPipelineUpdateKind.Committed && ReferenceEquals(item.Event, amendment));
        Assert.Equal(3, store.Committed.Count);
        Assert.Equal(1, micCapture.OwnersDisposed);
        Assert.Equal(1, playbackCapture.OwnersDisposed);
        Assert.True(micCapture.Disposed);
        Assert.True(playbackCapture.Disposed);
    }

    [Fact]
    public async Task FailedStoreWriteNeverPublishesACommittedUpdate()
    {
        var microphone = Source(1);
        var playback = Source(2);
        var transcriber = new ScriptedTranscriber(microphone, playback);
        var store = new ControlledStore(failWrites: true);
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        var micCapture = new SyntheticCapture(microphone);
        var playbackCapture = new SyntheticCapture(playback);
        var pipeline = new TranscriptPipeline(store, transcriber, capacity: 1, projectionCapacity: 8);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = pipeline.RunAsync(
            [new(micCapture, Request(microphone)), new(playbackCapture, Request(playback))],
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; },
            cancellation.Token);

        var failedFinal = Final(microphone, 1);
        var queuedGap = new TranscriptGap(Header(playback, 2), Interval, GapReason.QueueOverflow, TimingCertainty.Unknown);
        var blockedFinal = Final(microphone, 3);
        await transcriber.SendAsync(microphone, failedFinal);
        await store.FirstWriteStarted.Task.WaitAsync(cancellation.Token);
        Assert.Equal(TranscriptPipelineUpdateKind.Pending, (await ReadAsync(updates.Reader, cancellation.Token)).Kind);
        await transcriber.SendAsync(playback, queuedGap);
        await WaitUntilAsync(() => pipeline.PendingCount == 1, cancellation.Token);
        await transcriber.SendAsync(microphone, blockedFinal);
        await WaitUntilAsync(() => pipeline.BackpressureCount > 0, cancellation.Token);
        store.AllowWrites.TrySetResult();
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(cancellation.Token));
        Assert.False(updates.Reader.TryRead(out _));
        Assert.Empty(store.Committed);
        Assert.Equal(3, pipeline.InterruptedWrites.Length);
        Assert.Contains(pipeline.InterruptedWrites, item => ReferenceEquals(item, failedFinal));
        Assert.Contains(pipeline.InterruptedWrites, item => ReferenceEquals(item, queuedGap));
        Assert.Contains(pipeline.InterruptedWrites, item => ReferenceEquals(item, blockedFinal));
        Assert.Empty(pipeline.UnretainedWrites);
        Assert.True(micCapture.Disposed);
        Assert.True(playbackCapture.Disposed);
    }

    [Fact]
    public async Task CancellationRetainsInFlightAndQueuedWritesForReconciliation()
    {
        var microphone = Source(1);
        var playback = Source(2);
        var transcriber = new ScriptedTranscriber(microphone, playback);
        var store = new ControlledStore();
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        var pipeline = new TranscriptPipeline(store, transcriber, capacity: 1, projectionCapacity: 8);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = new CancellationTokenSource();
        Task run = pipeline.RunAsync(
            [new(new SyntheticCapture(microphone), Request(microphone)), new(new SyntheticCapture(playback), Request(playback))],
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; },
            stop.Token);

        var inFlight = Final(microphone, 1);
        var queued = new TranscriptGap(Header(playback, 2), Interval, GapReason.QueueOverflow, TimingCertainty.Unknown);
        await transcriber.SendAsync(microphone, inFlight);
        await store.FirstWriteStarted.Task.WaitAsync(timeout.Token);
        await transcriber.SendAsync(playback, queued);
        await WaitUntilAsync(() => pipeline.PendingCount == 1, timeout.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(timeout.Token));

        Assert.Contains(pipeline.InterruptedWrites, item => ReferenceEquals(item, inFlight));
        Assert.Contains(pipeline.InterruptedWrites, item => ReferenceEquals(item, queued));
        Assert.Empty(store.Committed);
        Assert.Empty(pipeline.UnretainedWrites);
        while (updates.Reader.TryRead(out var update))
        {
            Assert.NotEqual(TranscriptPipelineUpdateKind.Committed, update.Kind);
        }
    }

    [Fact]
    public async Task OversizedFinalReportsUnretainedIdentityAndIncompleteCoverage()
    {
        var microphone = Source(1);
        var playback = Source(2);
        var transcriber = new ScriptedTranscriber(microphone, playback);
        var store = new ControlledStore();
        var micCapture = new SyntheticCapture(microphone);
        var playbackCapture = new SyntheticCapture(playback);
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        var pipeline = new TranscriptPipeline(store, transcriber, capacity: 1,
            projectionCapacity: 8, maximumEventBytes: 1_024);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = pipeline.RunAsync(
            [new(micCapture, Request(microphone)), new(playbackCapture, Request(playback))],
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; },
            cancellation.Token);

        var final = new FinalSegment(Header(microphone, 1), Segment, new SegmentRevision(1),
            [Interval], TimingCertainty.Exact, new string('x', 2_000));
        await transcriber.SendAsync(microphone, final);
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(cancellation.Token));

        Assert.Equal(final.Header, Assert.Single(pipeline.UnretainedWrites));
        Assert.True(pipeline.CoverageMayBeIncomplete);
        Assert.Empty(pipeline.InterruptedWrites);
        Assert.Empty(store.Committed);
        Assert.False(updates.Reader.TryRead(out _));
        Assert.True(micCapture.Disposed);
        Assert.True(playbackCapture.Disposed);
    }

    [Fact]
    public async Task FinalizedSegmentsFreeProjectionCapacityAndFenceLatePartials()
    {
        var microphone = Source(1);
        var playback = Source(2);
        var transcriber = new ScriptedTranscriber(microphone, playback);
        var store = new ControlledStore();
        store.AllowWrites.TrySetResult();
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        var pipeline = new TranscriptPipeline(store, transcriber, capacity: 2, projectionCapacity: 1);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = pipeline.RunAsync(
            [new(new SyntheticCapture(microphone), Request(microphone)), new(new SyntheticCapture(playback), Request(playback))],
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; },
            cancellation.Token);

        var firstPartial = Partial(microphone, 1, "First segment");
        var firstFinal = Final(microphone, 2);
        await transcriber.SendAsync(microphone, firstPartial);
        Assert.Equal(TranscriptPipelineUpdateKind.Partial, (await ReadAsync(updates.Reader, cancellation.Token)).Kind);
        await transcriber.SendAsync(microphone, firstFinal);
        Assert.Equal(TranscriptPipelineUpdateKind.Pending, (await ReadAsync(updates.Reader, cancellation.Token)).Kind);
        Assert.Equal(TranscriptPipelineUpdateKind.Committed, (await ReadAsync(updates.Reader, cancellation.Token)).Kind);

        var secondSegment = new SegmentId(new Guid("44444444-4444-4444-4444-444444444444"));
        var secondPartial = new PartialSegment(Header(microphone, 3), secondSegment, new SegmentRevision(1),
            Interval, "Second segment");
        var secondFinal = new FinalSegment(Header(microphone, 4), secondSegment, new SegmentRevision(2),
            [Interval], TimingCertainty.Exact, "Second final");
        await transcriber.SendAsync(microphone, secondPartial);
        Assert.Equal(TranscriptPipelineUpdateKind.Partial, (await ReadAsync(updates.Reader, cancellation.Token)).Kind);
        await transcriber.SendAsync(microphone, secondFinal);
        Assert.Equal(TranscriptPipelineUpdateKind.Pending, (await ReadAsync(updates.Reader, cancellation.Token)).Kind);
        Assert.Equal(TranscriptPipelineUpdateKind.Committed, (await ReadAsync(updates.Reader, cancellation.Token)).Kind);

        await transcriber.SendAsync(microphone, firstPartial);
        var barrier = new StreamStatus(Header(microphone, 5), TranscriptionStreamState.Live);
        await transcriber.SendAsync(microphone, barrier);
        var status = await ReadAsync(updates.Reader, cancellation.Token);
        Assert.Equal(TranscriptPipelineUpdateKind.Status, status.Kind);
        Assert.Same(barrier, status.Event);
        transcriber.Complete();
        await run.WaitAsync(cancellation.Token);
        Assert.False(updates.Reader.TryRead(out _));
        Assert.Equal(2, store.Committed.Count);
        Assert.Equal(0, store.SnapshotReads);
        Assert.Contains(store.Lookups, item => item.Source == microphone && item.Segment == Segment);
        Assert.Contains(store.Lookups, item => item.Source == microphone && item.Segment == secondSegment);
    }

    [Fact]
    public async Task RetractedSegmentsFreeCapacityAndFenceOnlyTheirOlderRevisions()
    {
        var microphone = Source(1);
        var playback = Source(2);
        var transcriber = new ScriptedTranscriber(microphone, playback);
        var store = new ControlledStore();
        store.AllowWrites.TrySetResult();
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        var pipeline = new TranscriptPipeline(store, transcriber, capacity: 2, projectionCapacity: 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = pipeline.RunAsync(
            [new(new SyntheticCapture(microphone), Request(microphone)), new(new SyntheticCapture(playback), Request(playback))],
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; }, timeout.Token);

        var first = Partial(microphone, 1, "First partial");
        var retractFirst = new PartialSegmentRetraction(Header(microphone, 2), Segment, new SegmentRevision(2));
        await SendAndObserveAsync(first, TranscriptPipelineUpdateKind.Partial);
        await SendAndObserveAsync(retractFirst, TranscriptPipelineUpdateKind.Retraction);

        var secondSegment = new SegmentId(new Guid("44444444-4444-4444-4444-444444444444"));
        var second = new PartialSegment(Header(microphone, 3), secondSegment, new SegmentRevision(1), Interval, "Second partial");
        var unseenSegment = new SegmentId(new Guid("55555555-5555-5555-5555-555555555555"));
        var retractUnseen = new PartialSegmentRetraction(Header(microphone, 4), unseenSegment, new SegmentRevision(2));
        var staleUnseen = new PartialSegment(Header(microphone, 5), unseenSegment, new SegmentRevision(2),
            Interval, "Unseen partial at the withdrawn revision");
        var retractSecond = new PartialSegmentRetraction(Header(microphone, 6), secondSegment, new SegmentRevision(2));
        await SendAndObserveAsync(second, TranscriptPipelineUpdateKind.Partial);
        await transcriber.SendAsync(microphone, first);
        await transcriber.SendAsync(microphone, retractFirst);
        await transcriber.SendAsync(microphone, retractUnseen);
        await transcriber.SendAsync(microphone, staleUnseen);
        await SendAndObserveAsync(retractSecond, TranscriptPipelineUpdateKind.Retraction);

        var otherSource = Partial(playback, 1, "Same segment identity on playback");
        var retractPlayback = new PartialSegmentRetraction(Header(playback, 2), Segment, new SegmentRevision(1));
        await SendAndObserveAsync(otherSource, TranscriptPipelineUpdateKind.Partial);
        await SendAndObserveAsync(retractPlayback, TranscriptPipelineUpdateKind.Retraction);

        var newer = new PartialSegment(Header(microphone, 7), Segment, new SegmentRevision(3), Interval, "Newer partial");
        await SendAndObserveAsync(newer, TranscriptPipelineUpdateKind.Partial);
        await transcriber.SendAsync(microphone, retractFirst);
        var final = new FinalSegment(Header(microphone, 8), Segment, new SegmentRevision(4),
            [Interval], TimingCertainty.Exact, "Synthetic final after retraction");
        await SendAndObserveAsync(final, TranscriptPipelineUpdateKind.Pending);
        Assert.Equal(TranscriptPipelineUpdateKind.Committed, (await ReadAsync(updates.Reader, timeout.Token)).Kind);

        transcriber.Complete();
        await run.WaitAsync(timeout.Token);
        Assert.False(updates.Reader.TryRead(out _));
        Assert.Same(final, Assert.Single(store.Committed).Event);

        async Task SendAndObserveAsync(TranscriptEvent item, TranscriptPipelineUpdateKind expected)
        {
            await transcriber.SendAsync(item.Header.Source, item);
            var update = await ReadAsync(updates.Reader, timeout.Token);
            Assert.Equal(expected, update.Kind);
            Assert.Same(item, update.Event);
        }
    }

    [Fact]
    public async Task ConcurrentActivePartialsStillRespectProjectionCapacity()
    {
        var microphone = Source(1);
        var playback = Source(2);
        var transcriber = new ScriptedTranscriber(microphone, playback);
        var store = new ControlledStore();
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        var pipeline = new TranscriptPipeline(store, transcriber, capacity: 2, projectionCapacity: 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = pipeline.RunAsync(
            [new(new SyntheticCapture(microphone), Request(microphone)), new(new SyntheticCapture(playback), Request(playback))],
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; }, timeout.Token);

        var first = Partial(microphone, 1, "First active partial");
        await transcriber.SendAsync(microphone, first);
        Assert.Same(first, (await ReadAsync(updates.Reader, timeout.Token)).Event);
        await transcriber.SendAsync(playback, Partial(playback, 1, "Second active partial"));
        transcriber.Complete();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(timeout.Token));
        Assert.Equal("The transcript projection limit was reached.", error.Message);
        Assert.False(updates.Reader.TryRead(out _));
        Assert.Empty(store.Committed);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task LookupFailureOrMismatchedIdentityStopsThePipeline(bool failed, bool wrongSource)
    {
        var microphone = Source(1);
        var playback = Source(2);
        var transcriber = new ScriptedTranscriber(microphone, playback);
        var store = new ControlledStore
        {
            FailLookups = failed,
            ReturnWrongLookupIdentity = wrongSource,
            ReturnWrongSegment = !failed && !wrongSource
        };
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        var pipeline = new TranscriptPipeline(store, transcriber, capacity: 2, projectionCapacity: 2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = pipeline.RunAsync(
            [new(new SyntheticCapture(microphone), Request(microphone)), new(new SyntheticCapture(playback), Request(playback))],
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; }, timeout.Token);
        await transcriber.SendAsync(microphone, Partial(microphone, 1, "Synthetic pending"));

        if (failed) await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(timeout.Token));
        else await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(timeout.Token));
        Assert.Equal(0, store.SnapshotReads);
        Assert.Single(store.Lookups);
        Assert.False(updates.Reader.TryRead(out _));
    }

    [Fact]
    public async Task NewPipelineFencesOnlyTheMatchingSourceAndSegment()
    {
        var microphone = Source(1);
        var playback = Source(2);
        var transcriber = new ScriptedTranscriber(microphone, playback);
        var store = new ControlledStore();
        store.AllowWrites.TrySetResult();
        _ = await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, Final(microphone, 1)),
            TestContext.Current.CancellationToken);
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        var pipeline = new TranscriptPipeline(store, transcriber, capacity: 4, projectionCapacity: 4);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = pipeline.RunAsync(
            [new(new SyntheticCapture(microphone), Request(microphone)), new(new SyntheticCapture(playback), Request(playback))],
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; }, timeout.Token);

        await transcriber.SendAsync(microphone, Partial(microphone, 2, "Synthetic stale"));
        var micBarrier = new StreamStatus(Header(microphone, 3), TranscriptionStreamState.Live);
        await transcriber.SendAsync(microphone, micBarrier);
        await transcriber.SendAsync(playback, Partial(playback, 4, "Synthetic other source"));
        var first = await ReadAsync(updates.Reader, timeout.Token);
        var second = await ReadAsync(updates.Reader, timeout.Token);
        Assert.Contains(new[] { first, second }, item => item.Kind == TranscriptPipelineUpdateKind.Status && ReferenceEquals(item.Event, micBarrier));
        Assert.Contains(new[] { first, second }, item => item.Kind == TranscriptPipelineUpdateKind.Partial && item.Event.Header.Source == playback);
        transcriber.Complete();
        await run.WaitAsync(timeout.Token);
        Assert.False(updates.Reader.TryRead(out _));
        Assert.Equal(0, store.SnapshotReads);
    }

    [Fact]
    public async Task SlowWriterReportsBoundedPressureAndKeepsGapAndReplayIdentity()
    {
        var microphone = Source(1);
        var playback = Source(2);
        var transcriber = new ScriptedTranscriber(microphone, playback);
        var store = new ControlledStore();
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        var micCapture = new SyntheticCapture(microphone);
        var playbackCapture = new SyntheticCapture(playback);
        var pipeline = new TranscriptPipeline(store, transcriber, capacity: 1, projectionCapacity: 8);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = pipeline.RunAsync(
            [new(micCapture, Request(microphone)), new(playbackCapture, Request(playback))],
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; },
            cancellation.Token);

        var final = Final(microphone, 1);
        var gap = new TranscriptGap(Header(playback, 2), Interval, GapReason.QueueOverflow, TimingCertainty.Unknown);
        await transcriber.SendAsync(microphone, final);
        await store.FirstWriteStarted.Task.WaitAsync(cancellation.Token);
        await transcriber.SendAsync(playback, gap);
        await transcriber.SendAsync(microphone, final);
        await WaitUntilAsync(() => pipeline.BackpressureCount > 0, cancellation.Token);
        Assert.InRange(pipeline.PendingCount, 0, pipeline.Capacity);
        Assert.Empty(store.Committed);

        store.AllowWrites.TrySetResult();
        transcriber.Complete();
        var all = await DrainAsync(updates.Reader, run, cancellation.Token);
        var finalApplied = Assert.Single(all, item => item.Kind == TranscriptPipelineUpdateKind.Committed && ReferenceEquals(item.Event, final));
        var replay = Assert.Single(all, item => item.Kind == TranscriptPipelineUpdateKind.AlreadyCommitted && ReferenceEquals(item.Event, final));
        Assert.Equal(finalApplied.Receipt!.CommitVersion, replay.Receipt!.CommitVersion);
        Assert.Contains(all, item => item.Kind == TranscriptPipelineUpdateKind.Committed && ReferenceEquals(item.Event, gap));
        Assert.Equal(2, store.Committed.Count);
        Assert.Equal(1, micCapture.OwnersDisposed);
        Assert.Equal(1, playbackCapture.OwnersDisposed);
        Assert.True(micCapture.Disposed);
        Assert.True(playbackCapture.Disposed);
    }

    private static async Task<TranscriptPipelineUpdate> ReadAsync(ChannelReader<TranscriptPipelineUpdate> reader, CancellationToken ct) =>
        await reader.ReadAsync(ct);

    private static async Task<List<TranscriptPipelineUpdate>> DrainAsync(
        ChannelReader<TranscriptPipelineUpdate> reader, Task run, CancellationToken ct)
    {
        await run.WaitAsync(ct);
        var result = new List<TranscriptPipelineUpdate>();
        while (reader.TryRead(out var update)) { result.Add(update); }
        return result;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition()) { await Task.Delay(10, ct); }
    }

    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
    private static SourceIdentity Source(int id) => new(Session, new SourceId(new Guid(id, 0, 0, new byte[8])), new StreamEpoch(0));
    private static TranscriptEventHeader Header(SourceIdentity source, int id) =>
        new(ContractVersion.Current, source, new EventId(new Guid(id, 0, 0, new byte[8])), new EventSequence(id));
    private static PartialSegment Partial(SourceIdentity source, int id, string text) =>
        new(Header(source, id), Segment, new SegmentRevision(1), Interval, text);
    private static FinalSegment Final(SourceIdentity source, int id) =>
        new(Header(source, id), Segment, new SegmentRevision(2), [Interval], TimingCertainty.Exact, "Synthetic final");
    private static TranscriptionRequest Request(SourceIdentity source) =>
        new(ContractVersion.Current, source, "en", Format, new ProviderConfigurationReference("test", "test"), Position(0));

    private sealed class ControlledStore(bool failWrites = false) : ISessionStore
    {
        private readonly Dictionary<(SourceIdentity, EventId), CommitReceipt> receipts = [];
        public TaskCompletionSource FirstWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowWrites { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<TranscriptWrite> Committed { get; } = [];
        public List<(SourceIdentity Source, SegmentId Segment)> Lookups { get; } = [];
        public int SnapshotReads { get; private set; }
        public bool FailLookups { get; init; }
        public bool ReturnWrongLookupIdentity { get; init; }
        public bool ReturnWrongSegment { get; init; }

        public async Task<CommitReceipt> CommitTranscriptAsync(TranscriptWrite write, CancellationToken ct)
        {
            FirstWriteStarted.TrySetResult();
            await AllowWrites.Task.WaitAsync(ct);
            if (failWrites) { throw new IOException("Synthetic storage failure."); }
            var header = write.Event.Header;
            var key = (header.Source, header.EventId);
            if (receipts.TryGetValue(key, out var previous))
            {
                return new CommitReceipt(write.Version, header.Source, header.EventId, previous.CommitVersion, TranscriptCommitDisposition.NoOp);
            }
            var receipt = new CommitReceipt(write.Version, header.Source, header.EventId,
                new TranscriptCommitVersion(Committed.Count + 1), TranscriptCommitDisposition.Applied);
            receipts.Add(key, receipt);
            Committed.Add(write);
            return receipt;
        }

        public Task<SessionSnapshot> ReadSessionAsync(SessionId id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            SnapshotReads++;
            var entries = Committed.Select((write, index) =>
                new CommittedTranscriptEntry(new TranscriptCommitVersion(index + 1), write)).ToArray();
            return Task.FromResult(new SessionSnapshot(ContractVersion.Current, id,
                new TranscriptCommitVersion(entries.Length), entries));
        }

        public async Task<SessionSnapshot?> ReadExistingSessionAsync(SessionId id, CancellationToken ct) =>
            await ReadSessionAsync(id, ct);

        public Task<FinalizedSegmentLookup> LookupFinalizedSegmentAsync(SourceIdentity source, SegmentId segmentId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Lookups.Add((source, segmentId));
            if (FailLookups) throw new IOException("Synthetic lookup failure.");
            var actualSource = ReturnWrongLookupIdentity ? Source(99) : source;
            var actualSegment = ReturnWrongSegment ? new SegmentId(new Guid("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")) : segmentId;
            return Task.FromResult(SyntheticFinalizedLookup.FromWrites(actualSource, actualSegment, Committed));
        }
    }

    private sealed class ScriptedTranscriber : IStreamingTranscriber
    {
        private readonly Dictionary<SourceIdentity, Channel<TranscriptEvent>> scripts;
        public ScriptedTranscriber(params SourceIdentity[] sources) =>
            scripts = sources.ToDictionary(source => source, _ => Channel.CreateUnbounded<TranscriptEvent>());

        public ValueTask SendAsync(SourceIdentity source, TranscriptEvent item) => scripts[source].Writer.WriteAsync(item);
        public void Complete() { foreach (var script in scripts.Values) { script.Writer.TryComplete(); } }

        public async IAsyncEnumerable<TranscriptEvent> TranscribeAsync(
            TranscriptionRequest request, IAsyncEnumerable<OwnedAudioFrame> frames,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var frame in frames.WithCancellation(ct))
            {
                using (frame) { Assert.Equal(request.Source, frame.Metadata.Source); }
            }
            await foreach (var item in scripts[request.Source].Reader.ReadAllAsync(ct))
            {
                yield return item;
            }
        }
    }

    private sealed class SyntheticCapture(SourceIdentity source) : IAudioCaptureRun
    {
        private int ownersDisposed;
        public int OwnersDisposed => Volatile.Read(ref ownersDisposed);
        public bool Disposed { get; private set; }
        public CaptureStatusEvent? TerminalStatus => null;

        public async IAsyncEnumerable<OwnedAudioFrame> ReadFramesAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            var metadata = new AudioFrameMetadata(ContractVersion.Current, source, new FrameSequence(0), Interval, Format, 1_600);
            yield return new OwnedAudioFrame(metadata, new CountingOwner(metadata.PayloadByteCount, () => Interlocked.Increment(ref ownersDisposed)), metadata.PayloadByteCount);
        }

        public async IAsyncEnumerable<CaptureStatusEvent> ReadStatusAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield break;
        }
        public Task StopAsync(CaptureStopReason reason, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class CountingOwner(int size, Action onDispose) : IMemoryOwner<byte>
    {
        private byte[]? buffer = new byte[size];
        public Memory<byte> Memory => buffer ?? throw new ObjectDisposedException(nameof(CountingOwner));
        public void Dispose() { if (Interlocked.Exchange(ref buffer, null) is not null) { onDispose(); } }
    }
}
