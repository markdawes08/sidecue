using System.Collections.Concurrent;
using Sidecue.Application.Sessions;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Xunit;

namespace Sidecue.Application.Tests.Pipeline;

public sealed partial class TranscriptCaptureLifecycleTests
{
    [Fact]
    public async Task FailedSpeechStreamFinalizesIncompleteAndPreservesCommittedEvidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var store = new Store();
        var inner = new StoredEffects();
        var updates = new ConcurrentQueue<TranscriptPipelineUpdate>();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, store,
            (update, _) => { updates.Enqueue(update); return ValueTask.CompletedTask; }, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));

        await coordinator.StartAsync(timeout.Token);
        Batch run = Assert.Single(factory.Batches);
        run.Mic.Queue(0, 100_000);
        run.Remote.Queue(0, 100_000);
        await WaitUntilAsync(() => run.Transcriber.Sent.Length == 2, timeout.Token);

        var final = Final(run.Microphone, 101, 0, 100_000);
        var gap = new TranscriptGap(SpeechHeader(run.Playback, 102), Interval(0, 100_000),
            GapReason.TransportDisconnected, TimingCertainty.Unknown);
        var failed = SpeechStatus(run.Microphone, 103, TranscriptionStreamState.Failed);
        var stopped = SpeechStatus(run.Playback, 104, TranscriptionStreamState.Stopped);
        run.Transcriber.Send(final);
        run.Transcriber.Send(gap);
        run.Transcriber.Send(failed);
        run.Transcriber.Send(stopped);
        await WaitUntilAsync(() => store.Entries.Length == 2 &&
            updates.Any(update => ReferenceEquals(update.Event, failed)) &&
            updates.Any(update => ReferenceEquals(update.Event, stopped)), timeout.Token);

        clock.AdvanceTo(100_000);
        run.Transcriber.Complete();
        await coordinator.EndAsync(timeout.Token);

        Assert.Equal(SessionLifecycleState.Completed, coordinator.Snapshot.State);
        Assert.NotNull(inner.Finalized);
        Assert.False(inner.Finalized.Complete);
        Assert.Contains(store.Entries, entry => ReferenceEquals(entry.Write.Event, final));
        Assert.Contains(store.Entries, entry => ReferenceEquals(entry.Write.Event, gap));
        Assert.True(run.Mic.Disposed);
        Assert.True(run.Remote.Disposed);
    }

    [Fact]
    public async Task FailedRetiredRunRemainsIncompleteAfterPauseAndResume()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var inner = new StoredEffects();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, new Store(),
            (_, _) => ValueTask.CompletedTask, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));

        await coordinator.StartAsync(timeout.Token);
        Batch old = Assert.Single(factory.Batches);
        clock.AdvanceTo(100_000);
        await coordinator.PauseAsync(timeout.Token);
        old.Transcriber.Send(SpeechStatus(old.Microphone, 111, TranscriptionStreamState.Failed));
        old.Transcriber.Send(SpeechStatus(old.Playback, 112, TranscriptionStreamState.Stopped));
        old.Transcriber.Complete();

        // Await the completed old pipeline before Resume so its run is retired on opening.
        DrainOutcome oldOutcome = await effects.StopAndDrainAsync(Session, Position(100_000),
            TimeSpan.FromSeconds(2), timeout.Token);
        Assert.False(oldOutcome.Complete);
        await coordinator.ResumeAsync(timeout.Token);
        Batch current = factory.Batches[1];
        current.Transcriber.Send(SpeechStatus(current.Microphone, 113, TranscriptionStreamState.Stopped));
        current.Transcriber.Send(SpeechStatus(current.Playback, 114, TranscriptionStreamState.Stopped));
        current.Transcriber.Complete();
        await coordinator.EndAsync(timeout.Token);

        Assert.NotNull(inner.Finalized);
        Assert.False(inner.Finalized.Complete);
        Assert.Equal(SessionLifecycleState.Completed, coordinator.Snapshot.State);
    }

    [Fact]
    public async Task DegradedSpeechThatStopsNormallyFinalizesComplete()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var inner = new StoredEffects();
        var updates = new ConcurrentQueue<TranscriptPipelineUpdate>();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, new Store(),
            (update, _) => { updates.Enqueue(update); return ValueTask.CompletedTask; }, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));

        await coordinator.StartAsync(timeout.Token);
        Batch run = Assert.Single(factory.Batches);
        var degraded = SpeechStatus(run.Microphone, 121, TranscriptionStreamState.Degraded);
        var recovered = SpeechStatus(run.Microphone, 122, TranscriptionStreamState.Stopped);
        var stopped = SpeechStatus(run.Playback, 123, TranscriptionStreamState.Stopped);
        run.Transcriber.Send(degraded);
        run.Transcriber.Send(recovered);
        run.Transcriber.Send(stopped);
        await WaitUntilAsync(() => updates.Any(update => ReferenceEquals(update.Event, degraded)) &&
            updates.Any(update => ReferenceEquals(update.Event, recovered)) &&
            updates.Any(update => ReferenceEquals(update.Event, stopped)), timeout.Token);
        run.Transcriber.Complete();
        await coordinator.EndAsync(timeout.Token);

        Assert.NotNull(inner.Finalized);
        Assert.True(inner.Finalized.Complete);
        Assert.Equal(SessionLifecycleState.Completed, coordinator.Snapshot.State);
    }

    [Fact]
    public async Task PriorRunFailingAfterResumeMakesFinalDrainIncomplete()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new Clock();
        var factory = new CaptureFactory();
        var inner = new StoredEffects();
        var updates = new ConcurrentQueue<TranscriptPipelineUpdate>();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, new Store(),
            (update, _) => { updates.Enqueue(update); return ValueTask.CompletedTask; }, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, clock, effects, TimeSpan.FromSeconds(2));

        await coordinator.StartAsync(timeout.Token);
        Batch old = Assert.Single(factory.Batches);
        clock.AdvanceTo(100_000);
        await coordinator.PauseAsync(timeout.Token);
        await coordinator.ResumeAsync(timeout.Token);
        Batch current = factory.Batches[1];
        var failed = SpeechStatus(old.Microphone, 131, TranscriptionStreamState.Failed);
        old.Transcriber.Send(failed);
        old.Transcriber.Send(SpeechStatus(old.Playback, 132, TranscriptionStreamState.Stopped));
        current.Transcriber.Send(SpeechStatus(current.Microphone, 133, TranscriptionStreamState.Stopped));
        current.Transcriber.Send(SpeechStatus(current.Playback, 134, TranscriptionStreamState.Stopped));
        await WaitUntilAsync(() => updates.Any(update => ReferenceEquals(update.Event, failed)), timeout.Token);
        old.Transcriber.Complete();
        current.Transcriber.Complete();
        await coordinator.EndAsync(timeout.Token);

        Assert.NotNull(inner.Finalized);
        Assert.False(inner.Finalized.Complete);
    }

    [Fact]
    public async Task ReconnectedSpeechFailureMakesFinalDrainIncomplete()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var factory = new CaptureFactory();
        var inner = new StoredEffects();
        await using var effects = new TranscriptCaptureEffects(Session, inner, factory, new Store(),
            (_, _) => ValueTask.CompletedTask, 8, 8);
        await using var coordinator = new SessionLifecycleCoordinator(Session, new Clock(), effects, TimeSpan.FromSeconds(2));

        await coordinator.StartAsync(timeout.Token);
        Batch run = Assert.Single(factory.Batches);
        var reconnect = new SourceIdentity(run.Microphone.SessionId, run.Microphone.SourceId,
            new StreamEpoch(run.Microphone.StreamEpoch.Value + 1));
        var degraded = SpeechStatus(run.Microphone, 141, TranscriptionStreamState.Degraded);
        var failed = SpeechStatus(reconnect, 142, TranscriptionStreamState.Failed);
        run.Transcriber.Send(degraded);
        run.Transcriber.SendFrom(run.Microphone, failed);
        run.Transcriber.Send(SpeechStatus(run.Playback, 143, TranscriptionStreamState.Stopped));
        await WaitUntilAsync(() => run.Transcriber.Emitted.Contains(failed), timeout.Token);
        run.Transcriber.Complete();
        await coordinator.EndAsync(timeout.Token);

        Assert.NotNull(inner.Finalized);
        Assert.False(inner.Finalized.Complete);
        Assert.Equal(SessionLifecycleState.Completed, coordinator.Snapshot.State);
    }

    private static TranscriptEventHeader SpeechHeader(SourceIdentity source, int number) =>
        new(ContractVersion.Current, source, new EventId(new Guid(number, 0, 0, new byte[8])),
            new EventSequence(number));

    private static StreamStatus SpeechStatus(SourceIdentity source, int number, TranscriptionStreamState state) =>
        new(SpeechHeader(source, number), state,
            state == TranscriptionStreamState.Failed ? EventErrorCategory.ProviderAuthentication : null);
}
