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
public sealed class TranscriptCaptureEffects : ISessionLifecycleEffects, ISessionLifecycleBinding, IAsyncDisposable
{
    private const int MaximumPendingRuns = 16;
    private readonly SessionId ownedSession;
    private readonly ISessionLifecycleEffects inner;
    private readonly ITranscriptCaptureFactory factory;
    private readonly ISessionStore store;
    private readonly RecoveryStore recoveryStore;
    private readonly TranscriptRecoveryState recovery;
    private readonly TimeSpan writeTimeout;
    private readonly SemaphoreSlim reconciliation = new(1, 1);
    private readonly Func<TranscriptPipelineUpdate, CancellationToken, ValueTask> publish;
    private readonly TranscriptPresentationFeed? presentation;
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
    private bool retiredSpeechFailure;
    private bool recovering;
    private bool disposed;
    private SessionLifecycleCoordinator? lifecycle;
    private Task<CommitReceipt>? pendingCommit;
    private TaskCompletionSource? shutdown;

    public TranscriptCaptureEffects(SessionId session, ISessionLifecycleEffects inner, ITranscriptCaptureFactory factory,
        ISessionStore store, Func<TranscriptPipelineUpdate, CancellationToken, ValueTask> publish,
        int queueCapacity, int projectionCapacity, TimeProvider? timeProvider = null,
        int recoveryMaximumBytes = 1_048_576, int recoveryMaximumItems = 256,
        int recoveryReserveBytes = 262_144, int recoveryReserveItems = 64,
        TimeSpan? writeTimeout = null)
    {
        if (session.Value == Guid.Empty) throw new ArgumentException("A session identity is required.", nameof(session));
        ownedSession = session;
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        recovery = new TranscriptRecoveryState(recoveryMaximumBytes, recoveryMaximumItems, recoveryReserveBytes, recoveryReserveItems);
        this.writeTimeout = writeTimeout ?? TimeSpan.FromSeconds(10);
        if (this.writeTimeout <= TimeSpan.Zero || this.writeTimeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(writeTimeout));
        recoveryStore = new RecoveryStore(this, store);
        this.publish = publish ?? throw new ArgumentNullException(nameof(publish));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(projectionCapacity);
        this.queueCapacity = queueCapacity;
        this.projectionCapacity = projectionCapacity;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public TranscriptCaptureEffects(SessionId session, ISessionLifecycleEffects inner, ITranscriptCaptureFactory factory,
        ISessionStore store, TranscriptPresentationFeed presentation,
        int queueCapacity, int projectionCapacity, TimeProvider? timeProvider = null,
        int recoveryMaximumBytes = 1_048_576, int recoveryMaximumItems = 256,
        int recoveryReserveBytes = 262_144, int recoveryReserveItems = 64,
        TimeSpan? writeTimeout = null)
        : this(session, inner, factory, store, static (_, _) => ValueTask.CompletedTask,
            queueCapacity, projectionCapacity, timeProvider, recoveryMaximumBytes, recoveryMaximumItems,
            recoveryReserveBytes, recoveryReserveItems, writeTimeout)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        if (presentation.SessionId != session)
            throw new ArgumentException("The presentation feed belongs to another session.", nameof(presentation));
        presentation.BindRecovery(recovery);
        this.presentation = presentation;
    }

    /// <summary>Current in-memory status and retained records, which are labelled unsaved during recovery.</summary>
    public TranscriptRecoverySnapshot RecoverySnapshot => recovery.Snapshot();

    /// <summary>Raised after recovery has been fenced and its in-memory status is available.</summary>
    public event Action<TranscriptRecoverySnapshot>? RecoveryChanged;

    /// <summary>Connects storage failures to the owning lifecycle. Reattaching the same owner is harmless.</summary>
    public void AttachLifecycle(SessionLifecycleCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        if (coordinator.Snapshot.SessionId != ownedSession)
            throw new ArgumentException("The lifecycle must own this session.", nameof(coordinator));
        var previous = Interlocked.CompareExchange(ref lifecycle, coordinator, null);
        if (previous is not null && !ReferenceEquals(previous, coordinator))
            throw new InvalidOperationException("A different lifecycle is already attached.");
    }

    /// <summary>Reconciles retained identities and retries them only after the previous write has settled.</summary>
    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        if (!RecoverySnapshot.RecoveryRequired)
            throw new InvalidOperationException("The session is not in recovery.");
        await reconciliation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (sync) ObjectDisposedException.ThrowIf(disposed, this);
            var outstanding = Volatile.Read(ref pendingCommit);
            if (outstanding is { IsCompleted: false })
                throw new InvalidOperationException("A previous transcript write is still unresolved.");
            await ObserveExistingSessionAsync(cancellationToken).ConfigureAwait(false);
            bool unconfirmedSource = false;
            foreach (var (item, gate) in recovery.PendingEntries())
            {
                if (!gate.AcceptForRecovery(item))
                {
                    unconfirmedSource = true;
                    continue;
                }
                var operation = store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, item),
                    cancellationToken);
                Volatile.Write(ref pendingCommit, operation);
                CommitReceipt receipt;
                try { receipt = await operation.WaitAsync(writeTimeout, cancellationToken).ConfigureAwait(false); }
                finally { if (!operation.IsCompleted) _ = ObserveAsync(operation); }
                ConfirmReceipt(item, receipt);
            }
            if (unconfirmedSource)
                throw new InvalidOperationException("Some retained transcript evidence lacks confirmed audio within its cutoff.");
        }
        finally
        {
            reconciliation.Release();
            NotifyRecovery();
        }
    }

    public Task PersistStartAsync(SessionId session, CancellationToken cancellationToken) => inner.PersistStartAsync(session, cancellationToken);

    public async Task<ICaptureLease> OpenCaptureAsync(SessionId session, CancellationToken cancellationToken)
    {
        RequireSession(session);
        lock (sync)
        {
            foreach (var previous in runs.Where(run => run.TryRetire()).ToArray())
            {
                retiredSpeechFailure |= previous.HasTerminalSpeechFailure;
                runs.Remove(previous);
            }
            Volatile.Write(ref publishedRuns, runs.ToArray());
            if (disposed || recovering || Volatile.Read(ref recoveryFenced) != 0 || runs.Count >= MaximumPendingRuns)
                throw new InvalidOperationException("Capture cannot open while prior runs are recovering or still draining.");
        }
        // Establish the last known durable revision even when the first new
        // transcript write fails before any receipt is returned.
        try
        {
            await ObserveExistingSessionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            SignalRecovery();
            throw;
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
                var pipeline = new TranscriptPipeline(recoveryStore, batch.Transcriber, queueCapacity, projectionCapacity, presentation);
                var run = new Run(gate, batch, pipeline, publish, serialization, this);
                runs.Add(run);
                Volatile.Write(ref publishedRuns, runs.ToArray());
                if (Volatile.Read(ref recoveryFenced) != 0) gate.Seal(recovery: true);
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
            foreach (var run in Volatile.Read(ref publishedRuns))
            {
                run.Gate.Fence(cutoff);
                run.Gate.Seal(recovery: true);
            }
            inner.FenceCapture(session, reason, cutoff);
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
            lock (sync)
                return new DrainOutcome(!retiredSpeechFailure && !pending.Any(run => run.HasTerminalSpeechFailure));
        }
        foreach (var run in pending) run.Gate.Seal();
        // After sealing no new stage can begin. Read staging first: a stage
        // that finishes before the second check must already be registered.
        bool pendingEvidence = pending.Any(run => run.Gate.HasActiveStages) || recovery.HasPendingOrWaiting;
        if (pendingEvidence) SignalRecovery();
        foreach (var run in pending) _ = run.RequestCancellationAsync();
        _ = ObserveAsync(all);
        cancellationToken.ThrowIfCancellationRequested();
        if (pendingEvidence || pending.Any(run => run.Gate.HasUnconfirmedWrite))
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
        foreach (var run in pending) run.Gate.Seal(recovery: true);
        if (recovery.MarkRecovery())
        {
            recovery.MarkIncomplete(lostItem: false);
            NotifyRecovery();
        }
        foreach (var run in pending) RecordShutdownStatuses(run.Sources);
        foreach (var run in pending) _ = run.RequestCancellationAsync();
        return inner.StopForRecoveryAsync(session, cancellationToken);
    }

    private void RequireSession(SessionId session)
    {
        if (session != ownedSession) throw new ArgumentException("The effect belongs to another session.", nameof(session));
    }

    private async Task ObserveExistingSessionAsync(CancellationToken cancellationToken)
    {
        var snapshot = await store.ReadExistingSessionAsync(ownedSession, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot is null)
            throw new InvalidOperationException("The session has no durable record.");
        if (snapshot.SessionId != ownedSession)
            throw new InvalidOperationException("The transcript store returned a snapshot for another session.");
        presentation?.Initialize(snapshot);
        recovery.ObserveSnapshot(snapshot);
    }

    private static async Task ObserveAsync(Task task) { try { await task.ConfigureAwait(false); } catch { } }

    internal async ValueTask<bool> TrackPending(TranscriptEvent item, TranscriptUploadGate gate, CancellationToken cancellationToken)
    {
        if (await recovery.TrackAsync(item, gate, cancellationToken).ConfigureAwait(false))
        {
            if (recovery.IsRecovering) NotifyRecovery();
            return true;
        }
        bool alreadyRecovering = recovery.IsRecovering;
        SignalRecovery(EventErrorCategory.ProtocolConflict);
        if (alreadyRecovering) NotifyRecovery();
        return false;
    }

    private void RejectWrite(TranscriptEventHeader header)
    {
        recovery.MarkIncomplete(lostItem: true);
        SignalRecovery(EventErrorCategory.ProtocolConflict);
    }

    private void SignalRecovery(EventErrorCategory category = EventErrorCategory.StorageUnavailable)
    {
        if (!recovery.MarkRecovery()) return;
        recovery.MarkIncomplete(lostItem: false);
        var owner = Volatile.Read(ref lifecycle);
        if (owner is not null)
        {
            try
            {
                _ = ObserveAsync(category == EventErrorCategory.StorageUnavailable
                    ? owner.ReportPersistenceFailureAsync()
                    : owner.ReportTranscriptFailureAsync(category));
            }
            catch (ObjectDisposedException) { }
        }
        else
        {
            Interlocked.Exchange(ref recoveryFenced, 1);
            foreach (var run in Volatile.Read(ref publishedRuns)) run.Gate.Seal(recovery: true);
        }
        NotifyRecovery();
    }

    private void NotifyRecovery()
    {
        try { RecoveryChanged?.Invoke(RecoverySnapshot); }
        catch { /* An observer cannot prevent the recovery fence. */ }
    }

    private void RecordShutdownStatuses(IReadOnlyList<TranscriptPipelineSource> sources)
    {
        if (!recovery.IsRecovering) return;
        foreach (var source in sources)
        {
            if (source.Capture.TerminalStatus is { } status) recovery.TrackStatus(status);
        }
        NotifyRecovery();
    }

    private void ConfirmReceipt(TranscriptEvent item, CommitReceipt receipt)
    {
        if (receipt.Source != item.Header.Source || receipt.EventId != item.Header.EventId)
            throw new InvalidOperationException("The transcript store returned a receipt for a different event.");
        // A post-write capture fence may suppress legacy publication. The receipt
        // still belongs in presentation progress and can clear the unsaved entry.
        presentation?.Confirm(item, receipt);
        recovery.Confirm(item, receipt);
    }

    private sealed class RecoveryStore(TranscriptCaptureEffects owner, ISessionStore innerStore) : ISessionStore
    {
        public async Task<CommitReceipt> CommitTranscriptAsync(TranscriptWrite write, CancellationToken ct)
        {
            Task<CommitReceipt>? operation = null;
            try
            {
                operation = innerStore.CommitTranscriptAsync(write, ct);
                Volatile.Write(ref owner.pendingCommit, operation);
                var receipt = await operation.WaitAsync(owner.writeTimeout, ct).ConfigureAwait(false);
                owner.ConfirmReceipt(write.Event, receipt);
                return receipt;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                owner.SignalRecovery();
                throw;
            }
            finally
            {
                if (operation is { IsCompleted: false }) _ = ObserveAsync(operation);
            }
        }

        public Task<SessionSnapshot> ReadSessionAsync(SessionId id, CancellationToken ct) =>
            innerStore.ReadSessionAsync(id, ct);

        public Task<SessionSnapshot?> ReadExistingSessionAsync(SessionId id, CancellationToken ct) =>
            innerStore.ReadExistingSessionAsync(id, ct);

        public async Task<FinalizedSegmentLookup> LookupFinalizedSegmentAsync(SourceIdentity source, SegmentId segmentId, CancellationToken ct)
        {
            try
            {
                if (source is null || source.SessionId != owner.ownedSession)
                {
                    owner.SignalRecovery(EventErrorCategory.ProtocolConflict);
                    throw new InvalidOperationException("The transcript lookup belongs to another session.");
                }
                var result = await innerStore.LookupFinalizedSegmentAsync(source, segmentId, ct).ConfigureAwait(false);
                if (result is null || result.Source != source || result.SegmentId != segmentId)
                {
                    owner.SignalRecovery(EventErrorCategory.ProtocolConflict);
                    throw new InvalidOperationException("The transcript store returned a lookup for a different segment.");
                }
                owner.recovery.ObserveVersion(result.CommitVersion);
                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                owner.SignalRecovery();
                throw;
            }
        }
    }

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

    /// <summary>Waits for run cleanup and any admitted transcript write after disposal begins.</summary>
    public Task WaitForShutdownAsync(CancellationToken cancellationToken = default)
    {
        lock (sync)
            return (shutdown ?? throw new InvalidOperationException("Transcript effects disposal has not started."))
                .Task.WaitAsync(cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Run[] pending;
        TaskCompletionSource settled;
        lock (sync)
        {
            if (disposed) return ValueTask.CompletedTask;
            disposed = true;
            recovering = true;
            pending = runs.ToArray();
            settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            shutdown = settled;
        }
        foreach (var run in pending) run.Gate.Seal();
        foreach (var run in pending) _ = run.RequestCancellationAsync();
        _ = CleanupAsync(pending, settled);
        return ValueTask.CompletedTask;
    }

    private async Task CleanupAsync(Run[] pending, TaskCompletionSource settled)
    {
        try
        {
            await ObserveAsync(Task.WhenAll(pending.Select(run => run.Task))).ConfigureAwait(false);
            await reconciliation.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref pendingCommit) is { } commit) await ObserveAsync(commit).ConfigureAwait(false);
            }
            finally { reconciliation.Release(); }
            await Task.WhenAll(pending.Select(run => run.ReleaseCancellationAsync())).ConfigureAwait(false);
            serialization.Dispose();
        }
        finally { settled.TrySetResult(); }
    }

    private sealed class Run : ICaptureLease
    {
        private readonly TranscriptCaptureBatch batch;
        private readonly TranscriptPipeline pipeline;
        private readonly Func<TranscriptPipelineUpdate, CancellationToken, ValueTask> publish;
        private readonly SemaphoreSlim serialization;
        private readonly TranscriptCaptureEffects owner;
        private readonly object cancellationSync = new();
        private readonly CancellationTokenSource cancellation = new();
        private Task? callbacks;
        private Task? cancellationRelease;
        private bool activated;
        public Run(TranscriptUploadGate gate, TranscriptCaptureBatch batch, TranscriptPipeline pipeline,
            Func<TranscriptPipelineUpdate, CancellationToken, ValueTask> publish, SemaphoreSlim serialization,
            TranscriptCaptureEffects owner)
        {
            Gate = gate;
            this.batch = batch;
            this.pipeline = pipeline;
            this.publish = publish;
            this.serialization = serialization;
            this.owner = owner;
        }
        public TranscriptUploadGate Gate { get; }
        public bool HasTerminalSpeechFailure => pipeline.HasTerminalSpeechFailure;
        public IReadOnlyList<TranscriptPipelineSource> Sources => batch.Sources;
        public Task Task { get; private set; } = Task.CompletedTask;
        public void Activate()
        {
            activated = true;
            Gate.Activate();
            Task = System.Threading.Tasks.Task.Run(() =>
                pipeline.RunAsync(batch.Sources, publish, cancellation.Token, Gate.Accept, serialization,
                    Gate.TryBeginWrite, Gate.ConfirmWrite, (item, ct) => owner.TrackPending(item, Gate, ct), owner.RejectWrite,
                    retainInterruptedWrites: false, owner.recovery.Discard, Gate.TryBeginStaging, Gate.EndStaging));
        }
        public Task RequestCancellationAsync()
        {
            lock (cancellationSync)
            {
                if (cancellationRelease is not null) return cancellationRelease;
                return callbacks ??= ObserveAsync(cancellation.CancelAsync());
            }
        }

        public bool TryRetire()
        {
            lock (cancellationSync)
            {
                if (!Task.IsCompletedSuccessfully || callbacks is { IsCompleted: false }) return false;
                _ = ReleaseCancellationAsync();
                return true;
            }
        }

        public Task ReleaseCancellationAsync()
        {
            lock (cancellationSync)
                return cancellationRelease ??= ReleaseAfterCallbacksAsync(callbacks ?? System.Threading.Tasks.Task.CompletedTask);
        }

        private async Task ReleaseAfterCallbacksAsync(Task callbackTask)
        {
            await callbackTask.ConfigureAwait(false);
            cancellation.Dispose();
        }

        public async Task StopAsync(CaptureStopReason reason, CancellationToken cancellationToken)
        {
            try
            {
                await System.Threading.Tasks.Task.WhenAll(batch.Sources.Select(
                    source => source.Capture.StopAsync(reason, cancellationToken))).ConfigureAwait(false);
            }
            finally { owner.RecordShutdownStatuses(batch.Sources); }
        }
        // An activated pipeline owns the runs until its provider drain has finished.
        public async ValueTask DisposeAsync()
        {
            if (activated) return;
            await DisposeCapturesAsync(batch.Sources).ConfigureAwait(false);
        }
    }
}
