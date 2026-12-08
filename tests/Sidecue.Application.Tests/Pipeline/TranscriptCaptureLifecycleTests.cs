using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Sessions;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Pipeline;

public sealed partial class TranscriptCaptureLifecycleTests
{
    private static readonly SessionId Session = new(new Guid("11111111-1111-1111-1111-111111111111"));
    private static readonly TimelineEpochId Timeline = new(new Guid("22222222-2222-2222-2222-222222222222"));
    private static readonly AudioFormat Format = new(16_000, 1, AudioSampleRepresentation.Pcm16, AudioByteOrder.LittleEndian);

    [Fact]
    public async Task PauseFencesPrefetchedAudioAndResumeKeepsOldEpochCutoff()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var store = new Store();
        var inner = new StoredEffects();
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; }, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));

        await coordinator.StartAsync(deadline.Token);
        Batch original = Assert.Single(factory.Batches);
        Assert.True(original.Gate.IsCapturing);
        MemoryOwner sentFirst = original.Mic.Queue(0, 100_000);
        MemoryOwner sentAfterHole = original.Mic.Queue(200_000, 300_000);
        MemoryOwner sentRemote = original.Remote.Queue(0, 100_000);
        await WaitUntilAsync(() => original.Transcriber.Sent.Length == 3, deadline.Token);

        original.Transcriber.HoldNextFrame(original.Microphone);
        Task held = original.Transcriber.FrameHeld(original.Microphone);
        MemoryOwner unsent = original.Mic.Queue(300_000, 400_000);
        await held.WaitAsync(deadline.Token);
        MemoryOwner queued = original.Mic.Queue(400_000, 500_000);
        clock.AdvanceTo(350_000);
        await coordinator.PauseAsync(deadline.Token);
        Assert.Equal(SessionLifecycleState.Paused, coordinator.Snapshot.State);
        Assert.False(original.Gate.IsCapturing);
        Assert.True(queued.Disposed);
        original.Transcriber.ReleaseHeld(original.Microphone);
        await WaitUntilAsync(() => unsent.Disposed, deadline.Token);
        Assert.Contains(original.Transcriber.Rejected, frame => frame.Interval.Start.Offset.Value == 300_000);
        Assert.True(sentFirst.Disposed);
        Assert.True(sentAfterHole.Disposed);
        Assert.True(sentRemote.Disposed);

        clock.AdvanceTo(500_000);
        await coordinator.ResumeAsync(deadline.Token);
        Assert.Equal(SessionLifecycleState.Listening, coordinator.Snapshot.State);
        Assert.Equal(2, factory.Batches.Count);
        Batch resumed = factory.Batches[1];
        Assert.True(resumed.Gate.IsCapturing);
        Assert.True(resumed.Microphone.StreamEpoch.Value > original.Microphone.StreamEpoch.Value);
        Assert.True(resumed.Playback.StreamEpoch.Value > original.Playback.StreamEpoch.Value);

        MemoryOwner newSent = resumed.Mic.Queue(0, 100_000);
        MemoryOwner newRemote = resumed.Remote.Queue(0, 100_000);
        await WaitUntilAsync(() => resumed.Transcriber.Sent.Length == 2, deadline.Token);
        FinalSegment oldValid = Final(original.Microphone, 1, 0, 100_000);
        FinalSegment hole = Final(original.Microphone, 2, 100_000, 200_000);
        FinalSegment pastCutoff = Final(original.Microphone, 3, 200_000, 400_000);
        FinalSegment newValid = Final(resumed.Microphone, 4, 0, 100_000);
        original.Transcriber.Send(oldValid);
        original.Transcriber.Send(hole);
        original.Transcriber.Send(pastCutoff);
        original.Transcriber.Send(new StreamStatus(new TranscriptEventHeader(ContractVersion.Current, original.Microphone,
            new EventId(new Guid(5, 0, 0, new byte[8])), new EventSequence(5)), TranscriptionStreamState.Live));
        resumed.Transcriber.Send(newValid);
        await WaitUntilAsync(() => store.Entries.Length == 2, deadline.Token);
        await WaitUntilAsync(() => updates.Reader.TryPeek(out _), deadline.Token);
        var observed = new List<TranscriptPipelineUpdate>();
        while (!observed.Any(value => value.Kind == TranscriptPipelineUpdateKind.Status))
            observed.Add(await updates.Reader.ReadAsync(deadline.Token));
        Assert.Contains(store.Entries, entry => ReferenceEquals(entry.Write.Event, oldValid));
        Assert.Contains(store.Entries, entry => ReferenceEquals(entry.Write.Event, newValid));
        Assert.DoesNotContain(store.Entries, entry => ReferenceEquals(entry.Write.Event, hole) || ReferenceEquals(entry.Write.Event, pastCutoff));
        Assert.True(newSent.Disposed);
        Assert.True(newRemote.Disposed);

        original.Transcriber.Complete();
        resumed.Transcriber.Complete();
        await coordinator.EndAsync(deadline.Token);
        Assert.True(original.Mic.Disposed);
        Assert.True(original.Remote.Disposed);
        Assert.True(resumed.Mic.Disposed);
        Assert.True(resumed.Remote.Disposed);
        Assert.True(inner.Finalized?.Complete);
    }

    [Fact]
    public async Task EndDeadlineReportsIncompleteAndRejectsAnUncooperativeLateFinal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        using var timer = new ManualTimeProvider();
        var factory = new CaptureFactory { IgnoreResponseCancellation = true };
        var store = new Store();
        var inner = new StoredEffects();
        var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8, timer);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        MemoryOwner sent = active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        clock.AdvanceTo(100_000);
        Task ending = coordinator.EndAsync(timeout.Token);
        await timer.TimerCreated.Task.WaitAsync(timeout.Token);
        Assert.False(active.Gate.IsCapturing);
        timer.Expire();
        await ending.WaitAsync(timeout.Token);
        Assert.Equal(SessionLifecycleState.Completed, coordinator.Snapshot.State);
        Assert.NotNull(inner.Finalized);
        Assert.False(inner.Finalized.Complete);

        var late = Final(active.Microphone, 8, 0, 100_000);
        active.Transcriber.Send(late);
        await active.Transcriber.ResponseYielded.Task.WaitAsync(timeout.Token);
        active.Transcriber.Complete();
        await WaitUntilAsync(() => active.Mic.Disposed && active.Remote.Disposed, timeout.Token);
        Assert.Empty(store.Entries);
        Assert.True(sent.Disposed);
    }

    [Fact]
    public async Task EndDoesNotFinalizeWhileAnAmbiguousWriteIsStillRunning()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        using var timer = new ManualTimeProvider();
        var factory = new CaptureFactory();
        var store = new Store { BlockFirstWrite = true, IgnoreWriteCancellation = true };
        var inner = new StoredEffects();
        var updates = Channel.CreateUnbounded<TranscriptPipelineUpdate>();
        var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (update, _) => { Assert.True(updates.Writer.TryWrite(update)); return ValueTask.CompletedTask; }, 8, 8, timer);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(1));

        await coordinator.StartAsync(timeout.Token);
        Batch active = Assert.Single(factory.Batches);
        active.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => active.Transcriber.Sent.Length == 1, timeout.Token);
        FinalSegment inFlight = Final(active.Microphone, 9, 0, 100_000);
        active.Transcriber.Send(inFlight);
        await store.WriteEntered.Task.WaitAsync(timeout.Token);
        clock.AdvanceTo(100_000);
        Task ending = coordinator.EndAsync(timeout.Token);
        await timer.TimerCreated.Task.WaitAsync(timeout.Token);
        timer.Expire();
        await ending.WaitAsync(timeout.Token);
        Assert.NotEqual(SessionLifecycleState.Completed, coordinator.Snapshot.State);
        Assert.Equal(SessionLifecycleState.RecoveryRequired, coordinator.Snapshot.State);
        Assert.Equal(EventErrorCategory.StorageUnavailable, coordinator.Snapshot.Error);
        Assert.True(effects.RecoverySnapshot.RecoveryRequired);
        Assert.Contains(effects.RecoverySnapshot.Unsaved, item => item.Header.EventId == inFlight.Header.EventId);
        Assert.Null(inner.Finalized);
        Assert.Empty(store.Entries);

        // Cancellation cannot prove that an in-flight store transaction rolled back.
        store.AllowWrite.TrySetResult();
        active.Transcriber.Complete();
        await WaitUntilAsync(() => store.Entries.Length == 1, timeout.Token);
        await WaitUntilAsync(() => active.Mic.Disposed && active.Remote.Disposed, timeout.Token);
        while (updates.Reader.TryRead(out var update))
            Assert.NotEqual(TranscriptPipelineUpdateKind.Committed, update.Kind);
    }

    [Fact]
    public async Task RecoveryFencesOldDrainingAndResumedSourcesBeforeLateResults()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory { IgnoreResponseCancellation = true };
        var store = new Store();
        var inner = new StoredEffects();
        var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (_, _) => ValueTask.CompletedTask, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));

        await coordinator.StartAsync(timeout.Token);
        Batch old = Assert.Single(factory.Batches);
        old.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => old.Transcriber.Sent.Length == 1, timeout.Token);
        clock.AdvanceTo(100_000);
        await coordinator.PauseAsync(timeout.Token);
        await coordinator.ResumeAsync(timeout.Token);
        Batch resumed = factory.Batches[1];
        resumed.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => resumed.Transcriber.Sent.Length == 1, timeout.Token);

        await coordinator.ReportPersistenceFailureAsync(timeout.Token);
        Assert.Equal(SessionLifecycleState.RecoveryRequired, coordinator.Snapshot.State);
        Assert.False(old.Gate.IsCapturing);
        Assert.False(resumed.Gate.IsCapturing);
        old.Transcriber.Send(Final(old.Microphone, 10, 0, 100_000));
        resumed.Transcriber.Send(Final(resumed.Microphone, 11, 0, 100_000));
        await Task.WhenAll(old.Transcriber.ResponseYielded.Task, resumed.Transcriber.ResponseYielded.Task).WaitAsync(timeout.Token);
        old.Transcriber.Complete();
        resumed.Transcriber.Complete();
        await WaitUntilAsync(() => old.Mic.Disposed && old.Remote.Disposed &&
            resumed.Mic.Disposed && resumed.Remote.Disposed, timeout.Token);
        Assert.Empty(store.Entries);
        Assert.Null(inner.Finalized);
    }

    [Fact]
    public async Task ResumeRejectsChangedLogicalSourcesBeforeActivation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory { ReplaceMicrophoneOnResume = true };
        var inner = new StoredEffects();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, new Store(),
            (_, _) => ValueTask.CompletedTask, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));

        await coordinator.StartAsync(timeout.Token);
        Batch original = Assert.Single(factory.Batches);
        original.Mic.Queue(0, 100_000);
        await WaitUntilAsync(() => original.Transcriber.Sent.Length == 1, timeout.Token);
        clock.AdvanceTo(100_000);
        await coordinator.PauseAsync(timeout.Token);
        await coordinator.ResumeAsync(timeout.Token);

        Assert.Equal(2, factory.Batches.Count);
        Batch substituted = factory.Batches[1];
        Assert.NotEqual(original.Microphone.SourceId, substituted.Microphone.SourceId);
        Assert.Equal(original.Playback.SourceId, substituted.Playback.SourceId);
        Assert.False(substituted.Gate.IsCapturing);
        Assert.True(substituted.Mic.Disposed);
        Assert.True(substituted.Remote.Disposed);
        Assert.Equal(SessionLifecycleState.Interrupted, coordinator.Snapshot.State);
        Assert.Equal(EventErrorCategory.DeviceUnavailable, coordinator.Snapshot.Error);

        original.Transcriber.Complete();
        await WaitUntilAsync(() => original.Mic.Disposed && original.Remote.Disposed, timeout.Token);
    }

    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));

    private sealed class Clock : ISessionClock
    {
        private long offset;
        public SessionClockAnchor Anchor { get; } = new(Session, Position(0), new UtcTimestamp(DateTimeOffset.UnixEpoch));
        public void AdvanceTo(long value) => Interlocked.Exchange(ref offset, value);
        public TimelinePosition GetPosition() => Position(Interlocked.Read(ref offset));
        public UtcTimestamp GetUtcNow() => new(DateTimeOffset.UnixEpoch);
    }

    private sealed class ManualTimeProvider : TimeProvider, IDisposable
    {
        private ManualTimer? timer;
        public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            timer = new ManualTimer(callback, state);
            TimerCreated.TrySetResult();
            return timer;
        }
        public void Expire() => timer!.Expire();
        public void Dispose() => timer?.Dispose();

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private int disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period) => Volatile.Read(ref disposed) == 0;
            public void Expire()
            {
                if (Volatile.Read(ref disposed) == 0) callback(state);
            }
            public void Dispose() => Interlocked.Exchange(ref disposed, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class StoredEffects : ISessionLifecycleEffects
    {
        private int recoveryFenced;
        public DrainOutcome? Finalized { get; private set; }
        public bool BlockFinalization { get; init; }
        public bool RecoveryFenced => Volatile.Read(ref recoveryFenced) != 0;
        public TaskCompletionSource FinalizationEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowFinalization { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task PersistStartAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ICaptureLease> OpenCaptureAsync(SessionId session, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void FenceCapture(SessionId session, CaptureStopReason reason, TimelinePosition cutoff)
        {
            if (reason != CaptureStopReason.Recovery) throw new NotSupportedException();
            Interlocked.Exchange(ref recoveryFenced, 1);
        }
        public Task PauseAsync(SessionId session, TimelinePosition cutoff, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<DrainOutcome> StopAndDrainAsync(SessionId session, TimelinePosition cutoff, TimeSpan deadline, CancellationToken cancellationToken) => throw new NotSupportedException();
        public async Task FinalizeAndEnqueueAsync(SessionId session, DrainOutcome outcome, CancellationToken cancellationToken)
        {
            FinalizationEntered.TrySetResult();
            if (BlockFinalization) await AllowFinalization.Task;
            if (RecoveryFenced) return;
            Finalized = outcome;
        }
        public Task ClearDerivedContextAsync(SessionId session, ContextEpoch epoch, TimelinePosition boundary, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task HideAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopForRecoveryAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MarkInterruptedAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Store : ISessionStore
    {
        private readonly object sync = new();
        private readonly List<CommittedTranscriptEntry> entries = [];
        private int sessionRegistered = 1;
        private int started;
        public bool SessionRegistered
        {
            get => Volatile.Read(ref sessionRegistered) != 0;
            set => Volatile.Write(ref sessionRegistered, value ? 1 : 0);
        }
        public bool BlockFirstWrite { get; init; }
        public bool IgnoreWriteCancellation { get; init; }
        public bool FailLookups { get; init; }
        public bool ReturnWrongLookupIdentity { get; init; }
        public TaskCompletionSource WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CommittedTranscriptEntry[] Entries { get { lock (sync) return entries.ToArray(); } }

        public async Task<CommitReceipt> CommitTranscriptAsync(TranscriptWrite write, CancellationToken ct)
        {
            if (BlockFirstWrite && Interlocked.Increment(ref started) == 1)
            {
                WriteEntered.TrySetResult();
                if (IgnoreWriteCancellation) await AllowWrite.Task;
                else await AllowWrite.Task.WaitAsync(ct);
            }
            else ct.ThrowIfCancellationRequested();
            lock (sync)
            {
                var existing = entries.FirstOrDefault(entry => entry.Write.Event.Header.Source == write.Event.Header.Source &&
                    entry.Write.Event.Header.EventId == write.Event.Header.EventId);
                if (existing is not null)
                {
                    return new CommitReceipt(ContractVersion.Current, write.Event.Header.Source,
                        write.Event.Header.EventId, existing.CommitVersion, TranscriptCommitDisposition.NoOp);
                }
                var version = new TranscriptCommitVersion(entries.Count + 1);
                entries.Add(new CommittedTranscriptEntry(version, write));
                return new CommitReceipt(ContractVersion.Current, write.Event.Header.Source,
                    write.Event.Header.EventId, version, TranscriptCommitDisposition.Applied);
            }
        }

        public Task<SessionSnapshot> ReadSessionAsync(SessionId session, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (sync)
            {
                return Task.FromResult(new SessionSnapshot(ContractVersion.Current, session,
                    new TranscriptCommitVersion(entries.Count), entries));
            }
        }

        public async Task<SessionSnapshot?> ReadExistingSessionAsync(SessionId session, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return SessionRegistered && session == Session ? await ReadSessionAsync(session, ct) : null;
        }

        public Task<FinalizedSegmentLookup> LookupFinalizedSegmentAsync(SourceIdentity source, SegmentId segmentId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (FailLookups) throw new IOException("Synthetic lookup failure.");
            if (ReturnWrongLookupIdentity)
            {
                var wrong = new SourceIdentity(source.SessionId,
                    new SourceId(new Guid("99999999-9999-9999-9999-999999999999")), source.StreamEpoch);
                return Task.FromResult(new FinalizedSegmentLookup(ContractVersion.Current, wrong, segmentId, false,
                    new TranscriptCommitVersion(42)));
            }
            lock (sync)
                return Task.FromResult(SyntheticFinalizedLookup.FromWrites(source, segmentId, entries.Select(entry => entry.Write)));
        }
    }

    private sealed class MemoryOwner(int size) : IMemoryOwner<byte>
    {
        private byte[]? bytes = new byte[size];
        public bool Disposed => bytes is null;
        public Memory<byte> Memory => bytes ?? throw new ObjectDisposedException(nameof(MemoryOwner));
        public void Dispose() => Interlocked.Exchange(ref bytes, null);
    }

    private static SourceIdentity Source(int number, int epoch) => new(Session,
        new SourceId(new Guid(number, 0, 0, new byte[8])), new StreamEpoch(epoch));

    private static TimelineInterval Interval(long start, long end) => new(Position(start), Position(end));

    private static FinalSegment Final(SourceIdentity source, int number, long start, long end) =>
        new(new TranscriptEventHeader(ContractVersion.Current, source,
                new EventId(new Guid(number, 0, 0, new byte[8])), new EventSequence(number)),
            new SegmentId(new Guid(number, 1, 0, new byte[8])), new SegmentRevision(1),
            [Interval(start, end)], TimingCertainty.Exact, "Synthetic final");

    private sealed class Capture(SourceIdentity source) : IAudioCaptureRun
    {
        private readonly Channel<OwnedAudioFrame> frames = Channel.CreateUnbounded<OwnedAudioFrame>();
        private long sequence;
        public bool Disposed { get; private set; }
        public bool BlockStop { get; set; }
        public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CaptureStatusEvent? TerminalStatus { get; private set; }

        public MemoryOwner Queue(long start, long end)
        {
            var metadata = new AudioFrameMetadata(ContractVersion.Current, source, new FrameSequence(sequence++),
                Interval(start, end), Format, 1_600);
            var owner = new MemoryOwner(metadata.PayloadByteCount);
            Assert.True(frames.Writer.TryWrite(new OwnedAudioFrame(metadata, owner, metadata.PayloadByteCount)));
            return owner;
        }

        public IAsyncEnumerable<OwnedAudioFrame> ReadFramesAsync(CancellationToken ct) => frames.Reader.ReadAllAsync(ct);
        public async IAsyncEnumerable<CaptureStatusEvent> ReadStatusAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield break;
        }
        public async Task StopAsync(CaptureStopReason reason, CancellationToken ct)
        {
            frames.Writer.TryComplete();
            while (frames.Reader.TryRead(out var frame)) frame.Dispose();
            StopEntered.TrySetResult();
            if (BlockStop) await AllowStop.Task.WaitAsync(ct);
            TerminalStatus = new CaptureStatusEvent(ContractVersion.Current, source, Position(0),
                reason == CaptureStopReason.Pause ? CaptureState.Paused : CaptureState.Stopped);
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            frames.Writer.TryComplete();
            while (frames.Reader.TryRead(out var frame)) frame.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Transcriber(TranscriptUploadGate gate) : IStreamingTranscriber
    {
        private readonly ConcurrentDictionary<SourceIdentity, Channel<TranscriptEvent>> events = new();
        private readonly ConcurrentDictionary<SourceIdentity, TaskCompletionSource> heldFrames = new();
        private readonly ConcurrentDictionary<SourceIdentity, TaskCompletionSource> releases = new();
        private readonly ConcurrentDictionary<SourceIdentity, byte> holdNext = new();
        private readonly ConcurrentQueue<AudioFrameMetadata> sent = new();
        private readonly ConcurrentQueue<AudioFrameMetadata> rejected = new();
        private readonly ConcurrentQueue<TranscriptEvent> emitted = new();
        public AudioFrameMetadata[] Sent => sent.ToArray();
        public IReadOnlyCollection<AudioFrameMetadata> Rejected => rejected.ToArray();
        public TranscriptEvent[] Emitted => emitted.ToArray();
        public bool IgnoreResponseCancellation { get; init; }
        public TaskCompletionSource ResponseYielded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Register(SourceIdentity source) => events[source] = Channel.CreateUnbounded<TranscriptEvent>();

        public void HoldNextFrame(SourceIdentity source)
        {
            heldFrames[source] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            releases[source] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            holdNext[source] = 0;
        }

        public Task FrameHeld(SourceIdentity source) => heldFrames[source].Task;
        public void ReleaseHeld(SourceIdentity source) => releases[source].TrySetResult();
        public void Send(TranscriptEvent item) => Assert.True(events[item.Header.Source].Writer.TryWrite(item));
        public void SendFrom(SourceIdentity connection, TranscriptEvent item) =>
            Assert.True(events[connection].Writer.TryWrite(item));
        public void Complete()
        {
            foreach (var channel in events.Values) channel.Writer.TryComplete();
        }

        public async IAsyncEnumerable<TranscriptEvent> TranscribeAsync(TranscriptionRequest request,
            IAsyncEnumerable<OwnedAudioFrame> frames, [EnumeratorCancellation] CancellationToken ct)
        {
            Task uploading = UploadAsync();
            try
            {
                CancellationToken responseToken = IgnoreResponseCancellation ? CancellationToken.None : ct;
                await foreach (var item in events[request.Source].Reader.ReadAllAsync(responseToken))
                {
                    emitted.Enqueue(item);
                    ResponseYielded.TrySetResult();
                    yield return item;
                }
            }
            finally
            {
                try { await uploading; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }

            async Task UploadAsync()
            {
                await foreach (var frame in frames.WithCancellation(ct))
                {
                    using (frame)
                    {
                        if (holdNext.TryRemove(request.Source, out _))
                        {
                            heldFrames[request.Source].TrySetResult();
                            await releases[request.Source].Task.WaitAsync(ct);
                        }
                        if (gate.TryBeginUpload(frame.Metadata, out var admission))
                        {
                            admission!.Confirm();
                            sent.Enqueue(frame.Metadata);
                        }
                        else rejected.Enqueue(frame.Metadata);
                    }
                }
            }
        }
    }

    private sealed class CaptureFactory : ITranscriptCaptureFactory
    {
        private int epoch = -1;
        public bool IgnoreResponseCancellation { get; init; }
        public bool ReplaceMicrophoneOnResume { get; init; }
        public List<Batch> Batches { get; } = [];

        public Task<TranscriptCaptureBatch> OpenAsync(SessionId session, TranscriptUploadGate gate, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal(Session, session);
            int number = ++epoch;
            var microphone = Source(number > 0 && ReplaceMicrophoneOnResume ? 3 : 1, number);
            var playback = Source(2, number);
            var transcriber = new Transcriber(gate) { IgnoreResponseCancellation = IgnoreResponseCancellation };
            transcriber.Register(microphone);
            transcriber.Register(playback);
            var mic = new Capture(microphone);
            var remote = new Capture(playback);
            var batch = new Batch(microphone, playback, mic, remote, transcriber, gate);
            Batches.Add(batch);
            return Task.FromResult(new TranscriptCaptureBatch(
                [new(mic, Request(microphone)), new(remote, Request(playback))], transcriber));
        }

        private static TranscriptionRequest Request(SourceIdentity source) =>
            new(ContractVersion.Current, source, "en", Format, new ProviderConfigurationReference("fixture", "fixture"), Position(0));
    }

    private sealed record Batch(SourceIdentity Microphone, SourceIdentity Playback, Capture Mic, Capture Remote,
        Transcriber Transcriber, TranscriptUploadGate Gate);

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition()) await Task.Delay(10, ct);
    }
}
