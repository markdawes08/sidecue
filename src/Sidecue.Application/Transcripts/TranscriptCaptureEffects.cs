using Sidecue.Application.Abstractions;
using Sidecue.Application.Sessions;
using Sidecue.Core.Contracts;
using System.Runtime.ExceptionServices;

namespace Sidecue.Application.Transcripts;

/// <summary>Creates inert runs and a transcriber that cooperate with the supplied gate.</summary>
public interface ITranscriptCaptureFactory
{
    Task<TranscriptCaptureBatch> OpenAsync(SessionId session, TranscriptUploadGate gate, CancellationToken cancellationToken);
}

public sealed record TranscriptCaptureBatch(
    IReadOnlyList<TranscriptPipelineSource> Sources, IStreamingTranscriber Transcriber);

/// <summary>Connects the lifecycle's capture effects to a pair of transcript streams.</summary>
/// <remarks>
/// The factory must return inert capture runs and a transcriber which consult the supplied gate
/// at acquisition and at the actual upload boundary. Opening active Windows devices and wiring
/// the production transport belong to the platform composition.
/// </remarks>
public sealed class TranscriptCaptureEffects : ISessionLifecycleEffects, IAsyncDisposable
{
    private const int MaximumPendingRuns = 16;
    private readonly SessionId ownedSession;
    private readonly ISessionLifecycleEffects inner;
    private readonly ITranscriptCaptureFactory factory;
    private readonly ISessionStore store;
    private readonly Func<TranscriptPipelineUpdate, CancellationToken, ValueTask> publish;
    private readonly int queueCapacity;
    private readonly int projectionCapacity;
    private readonly TimeProvider timeProvider;
    private readonly object sync = new();
    private readonly SemaphoreSlim serialization = new(1, 1);
    private readonly List<Run> runs = [];
    private readonly Dictionary<SourceId, StreamEpoch> lastEpochs = [];
    private Run[] publishedRuns = [];
    private Run? active;
    private int recoveryFenced;
    private bool recovering;
    private bool disposed;

    public TranscriptCaptureEffects(SessionId session, ISessionLifecycleEffects inner, ITranscriptCaptureFactory factory,
        ISessionStore store, Func<TranscriptPipelineUpdate, CancellationToken, ValueTask> publish,
        int queueCapacity, int projectionCapacity, TimeProvider? timeProvider = null)
    {
        if (session.Value == Guid.Empty) throw new ArgumentException("A session identity is required.", nameof(session));
        ownedSession = session;
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.publish = publish ?? throw new ArgumentNullException(nameof(publish));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(projectionCapacity);
        this.queueCapacity = queueCapacity;
        this.projectionCapacity = projectionCapacity;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task PersistStartAsync(SessionId session, CancellationToken cancellationToken) => inner.PersistStartAsync(session, cancellationToken);

    public async Task<ICaptureLease> OpenCaptureAsync(SessionId session, CancellationToken cancellationToken)
    {
        RequireSession(session);
        lock (sync)
        {
            foreach (var previous in runs.Where(run => run.Task.IsCompletedSuccessfully).ToArray())
            {
                runs.Remove(previous);
                previous.Cancellation.Dispose();
            }
            Volatile.Write(ref publishedRuns, runs.ToArray());
            if (disposed || recovering || Volatile.Read(ref recoveryFenced) != 0 || runs.Count >= MaximumPendingRuns)
                throw new InvalidOperationException("Capture cannot open while prior runs are recovering or still draining.");
        }
        var gate = new TranscriptUploadGate();
        var batch = await factory.OpenAsync(session, gate, cancellationToken).ConfigureAwait(false);
        try
        {
            ArgumentNullException.ThrowIfNull(batch);
            ArgumentNullException.ThrowIfNull(batch.Sources);
            ArgumentNullException.ThrowIfNull(batch.Transcriber);
            if (batch.Sources.Count != 2) throw new InvalidOperationException("Two source runs are required.");
            var sources = batch.Sources.Select(source => source.Request.Source).ToArray();
            if (sources.Any(source => source.SessionId != session) || sources[0].SourceId == sources[1].SourceId)
                throw new InvalidOperationException("Capture sources do not belong to this session.");
            lock (sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (recovering || Volatile.Read(ref recoveryFenced) != 0)
                    throw new InvalidOperationException("Capture is recovering.");
                if (lastEpochs.Count != 0 && sources.Any(source => !lastEpochs.ContainsKey(source.SourceId)))
                    throw new InvalidOperationException("Resumed capture must use the same logical sources.");
                foreach (var source in sources)
                    if (lastEpochs.TryGetValue(source.SourceId, out var prior) && source.StreamEpoch.Value <= prior.Value)
                        throw new InvalidOperationException("A resumed source must use a new epoch.");
                foreach (var source in sources) lastEpochs[source.SourceId] = source.StreamEpoch;
                gate.BindSources(sources);
                var run = new Run(gate, batch, new TranscriptPipeline(store, batch.Transcriber, queueCapacity, projectionCapacity), publish, serialization);
                runs.Add(run);
                Volatile.Write(ref publishedRuns, runs.ToArray());
                if (Volatile.Read(ref recoveryFenced) != 0) gate.Seal();
                Volatile.Write(ref active, run);
                return run;
            }
        }
        catch
        {
            if (batch?.Sources is not null)
            {
                try { await DisposeCapturesAsync(batch.Sources).ConfigureAwait(false); }
                catch { /* Preserve the opening failure after attempting every disposal. */ }
            }
            throw;
        }
    }

    public void FenceCapture(SessionId session, CaptureStopReason reason, TimelinePosition cutoff)
    {
        RequireSession(session);
        if (reason == CaptureStopReason.Recovery)
        {
            Interlocked.Exchange(ref recoveryFenced, 1);
            foreach (var run in Volatile.Read(ref publishedRuns)) run.Gate.Seal();
        }
        else
        {
            Volatile.Read(ref active)?.Gate.Fence(cutoff);
        }
    }

    public Task PauseAsync(SessionId session, TimelinePosition cutoff, CancellationToken cancellationToken) => inner.PauseAsync(session, cutoff, cancellationToken);

    public async Task<DrainOutcome> StopAndDrainAsync(SessionId session, TimelinePosition cutoff, TimeSpan deadline, CancellationToken cancellationToken)
    {
        RequireSession(session);
        Run[] pending;
        lock (sync) pending = runs.ToArray();
        Task all = Task.WhenAll(pending.Select(run => run.Task));
        Task timer = Task.Delay(deadline, timeProvider, cancellationToken);
        if (await Task.WhenAny(all, timer).ConfigureAwait(false) == all)
        {
            await all.ConfigureAwait(false);
            return new DrainOutcome(true);
        }
        foreach (var run in pending) run.Gate.Seal();
        foreach (var run in pending) _ = run.Cancellation.CancelAsync();
        _ = ObserveAsync(all);
        cancellationToken.ThrowIfCancellationRequested();
        if (pending.Any(run => run.Gate.HasUnconfirmedWrite))
            throw new TranscriptWriteUnresolvedException();
        return new DrainOutcome(false);
    }

    public Task FinalizeAndEnqueueAsync(SessionId session, DrainOutcome outcome, CancellationToken cancellationToken) =>
        inner.FinalizeAndEnqueueAsync(session, outcome, cancellationToken);
    public Task ClearDerivedContextAsync(SessionId session, ContextEpoch epoch, TimelinePosition boundary, CancellationToken cancellationToken) =>
        inner.ClearDerivedContextAsync(session, epoch, boundary, cancellationToken);
    public Task HideAsync(SessionId session, CancellationToken cancellationToken) => inner.HideAsync(session, cancellationToken);
    public Task MarkInterruptedAsync(SessionId session, CancellationToken cancellationToken) => inner.MarkInterruptedAsync(session, cancellationToken);
    public Task StopForRecoveryAsync(SessionId session, CancellationToken cancellationToken)
    {
        RequireSession(session);
        Run[] pending;
        lock (sync) { recovering = true; pending = runs.ToArray(); }
        foreach (var run in pending) run.Gate.Seal();
        foreach (var run in pending) _ = run.Cancellation.CancelAsync();
        return inner.StopForRecoveryAsync(session, cancellationToken);
    }

    private void RequireSession(SessionId session)
    {
        if (session != ownedSession) throw new ArgumentException("The effect belongs to another session.", nameof(session));
    }

    private static async Task ObserveAsync(Task task) { try { await task.ConfigureAwait(false); } catch { } }

    private static async Task DisposeCapturesAsync(IReadOnlyList<TranscriptPipelineSource> sources)
    {
        ExceptionDispatchInfo? failure = null;
        foreach (var source in sources)
        {
            try { await source.Capture.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { failure ??= ExceptionDispatchInfo.Capture(error); }
        }
        failure?.Throw();
    }

    public ValueTask DisposeAsync()
    {
        Run[] pending;
        lock (sync)
        {
            if (disposed) return ValueTask.CompletedTask;
            disposed = true;
            recovering = true;
            pending = runs.ToArray();
        }
        foreach (var run in pending) run.Gate.Seal();
        foreach (var run in pending) _ = run.Cancellation.CancelAsync();
        _ = CleanupAsync(pending);
        return ValueTask.CompletedTask;
    }

    private async Task CleanupAsync(Run[] pending)
    {
        try { await Task.WhenAll(pending.Select(run => run.Task)).ConfigureAwait(false); }
        catch { }
        foreach (var run in pending) run.Cancellation.Dispose();
        serialization.Dispose();
    }

    private sealed class Run : ICaptureLease
    {
        private readonly TranscriptCaptureBatch batch;
        private readonly TranscriptPipeline pipeline;
        private readonly Func<TranscriptPipelineUpdate, CancellationToken, ValueTask> publish;
        private readonly SemaphoreSlim serialization;
        private bool activated;
        public Run(TranscriptUploadGate gate, TranscriptCaptureBatch batch, TranscriptPipeline pipeline,
            Func<TranscriptPipelineUpdate, CancellationToken, ValueTask> publish, SemaphoreSlim serialization)
        {
            Gate = gate;
            this.batch = batch;
            this.pipeline = pipeline;
            this.publish = publish;
            this.serialization = serialization;
        }
        public TranscriptUploadGate Gate { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Task { get; private set; } = Task.CompletedTask;
        public void Activate()
        {
            activated = true;
            Gate.Activate();
            Task = System.Threading.Tasks.Task.Run(() =>
                pipeline.RunAsync(batch.Sources, publish, Cancellation.Token, Gate.Accept, serialization,
                    Gate.TryBeginWrite, Gate.ConfirmWrite));
        }
        public async Task StopAsync(CaptureStopReason reason, CancellationToken cancellationToken)
        {
            await System.Threading.Tasks.Task.WhenAll(batch.Sources.Select(
                source => source.Capture.StopAsync(reason, cancellationToken))).ConfigureAwait(false);
        }
        // An activated pipeline owns the runs until its provider drain has finished.
        public async ValueTask DisposeAsync()
        {
            if (activated) return;
            await DisposeCapturesAsync(batch.Sources).ConfigureAwait(false);
        }
    }
}
