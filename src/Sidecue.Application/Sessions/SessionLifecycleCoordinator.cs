using System.Collections.Immutable;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Assistance;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Sessions;

/// <summary>Serializes lifecycle effects and fences capture and foreground generation.</summary>
/// <remarks>
/// The effect implementations own actual persistence, transport and device resources. This class
/// must run off the UI dispatcher. A coordinator owns one session and is not reused after End.
/// </remarks>
public sealed class SessionLifecycleCoordinator : IAsyncDisposable
{
    private readonly object sync = new();
    private readonly object activation = new();
    private readonly SemaphoreSlim commands = new(1, 1);
    private readonly SemaphoreSlim clears = new(1, 1);
    private readonly CancellationTokenSource admissionClosed = new();
    private readonly HashSet<RequestId> usedRequestIds = [];
    private readonly AnswerEventProjection answerProjection = new();
    private AnswerStreamPump? answerPump;
    private long answerControlVersion = -1;
    private bool answerPresent;
    private const int MaximumRequestIds = 4096;
    private readonly SessionId session;
    private readonly ISessionClock clock;
    private readonly ISessionLifecycleEffects effects;
    private readonly TimeSpan drainTimeout;
    private readonly TimeSpan startTimeout;
    private readonly TimeSpan finalizationTimeout;
    private LifecycleSnapshot snapshot;
    private Task startSettlement = Task.CompletedTask;
    private Task finalizationSettlement = Task.CompletedTask;
    private Task recoveryStopSettlement = Task.CompletedTask;
    private TaskCompletionSource? captureShutdown;
    private ICaptureLease? capture;
    private GenerationPermit? generation;
    private Task contextReady = Task.CompletedTask;
    private CancellationTokenSource? openingCancellation;
    private Task<bool>? lateOpenCleanup;
    private Task<bool>? captureStopResult;
    private TaskCompletionSource? pauseCompletion;
    private TaskCompletionSource? endCompletion;
    private bool pauseRequested;
    private bool endRequested;
    private bool recoveryRequested;
    private bool disposed;

    public SessionLifecycleCoordinator(SessionId session, ISessionClock clock, ISessionLifecycleEffects effects, TimeSpan drainTimeout)
        : this(session, clock, effects, drainTimeout, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10))
    {
    }

    public SessionLifecycleCoordinator(SessionId session, ISessionClock clock, ISessionLifecycleEffects effects,
        TimeSpan drainTimeout, TimeSpan startTimeout)
        : this(session, clock, effects, drainTimeout, startTimeout, TimeSpan.FromSeconds(10))
    {
    }

    public SessionLifecycleCoordinator(SessionId session, ISessionClock clock, ISessionLifecycleEffects effects,
        TimeSpan drainTimeout, TimeSpan startTimeout, TimeSpan finalizationTimeout)
    {
        if (session.Value == Guid.Empty) throw new ArgumentException("A session identity is required.", nameof(session));
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        this.effects = effects ?? throw new ArgumentNullException(nameof(effects));
        if (clock.Anchor.SessionId != session) throw new ArgumentException("The clock must belong to the session.", nameof(clock));
        if (drainTimeout <= TimeSpan.Zero || drainTimeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(drainTimeout));
        if (startTimeout <= TimeSpan.Zero || startTimeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(startTimeout));
        if (finalizationTimeout <= TimeSpan.Zero || finalizationTimeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(finalizationTimeout));
        this.session = session;
        this.drainTimeout = drainTimeout;
        this.startTimeout = startTimeout;
        this.finalizationTimeout = finalizationTimeout;
        snapshot = new LifecycleSnapshot(session, SessionLifecycleState.Idle, SessionCaptureState.Stopped,
            SessionGenerationState.Idle, new ContextEpoch(0), clock.Anchor.Origin, true, null, null);
        if (effects is ISessionLifecycleBinding binding) binding.AttachLifecycle(this);
    }

    public LifecycleSnapshot Snapshot { get { lock (sync) return snapshot; } }

    /// <summary>Waits until the accepted durable-start attempt, if any, has settled.</summary>
    /// <remarks>
    /// Obtain this signal after Start has been accepted. It reports settlement only, not whether
    /// the start committed. The effect owner must retain its resources until settlement and
    /// reconcile the durable state before retry or interruption recovery. Settlement alone is
    /// not sufficient to dispose storage: the owner must also await lifecycle shutdown and any
    /// other effects. A successful start may settle before capture opening begins. The caller's
    /// cancellation stops only this wait, not the durable operation.
    /// </remarks>
    public Task WaitForStartSettlementAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task pending;
        lock (sync) pending = startSettlement;
        return pending.WaitAsync(cancellationToken);
    }

    /// <summary>Waits until an accepted End can no longer initiate finalization or its finalization has settled.</summary>
    /// <remarks>
    /// Obtain this signal after End has been accepted. Settlement does not report whether a
    /// write committed and is not sufficient to dispose storage; the owner must also await
    /// lifecycle shutdown and all other effects, and reread durable state before reconciliation.
    /// Cancelling this wait does not cancel or resolve a finalization operation.
    /// </remarks>
    public Task WaitForFinalizationSettlementAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task pending;
        lock (sync) pending = finalizationSettlement;
        return pending.WaitAsync(cancellationToken);
    }

    /// <summary>Waits for capture stops and late-open cleanup after coordinator disposal begins.</summary>
    /// <remarks>The owner separately waits for durable Start, End and transcript effects before releasing the store.</remarks>
    public Task WaitForCaptureShutdownAsync(CancellationToken cancellationToken = default)
    {
        lock (sync)
            return (captureShutdown ?? throw new InvalidOperationException("Coordinator disposal has not started."))
                .Task.WaitAsync(cancellationToken);
    }

    // Internal until SC-016 supplies authoritative UI publication and provider send admission.
    internal AnswerProjectionSnapshot AnswerSnapshot { get { lock (sync) return answerProjection.Snapshot; } }

    internal void ConfigureAnswerProvider(IAssistanceProvider provider, TimeSpan? cleanupTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (sync)
        {
            ThrowIfDisposed();
            if (answerPump is not null) throw new InvalidOperationException("An answer provider is already configured.");
            answerPump = new AnswerStreamPump(provider, new LifecycleAnswerProjection(this), cleanupTimeout);
        }
    }

    /// <summary>The caller must keep the permit alive until this operation has stopped.</summary>
    internal async Task<AnswerStreamPumpResult> RunAnswerAsync(GenerationPermit permit, ContextSnapshot context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(permit);
        ArgumentNullException.ThrowIfNull(context);
        AnswerStreamPump pump;
        lock (sync)
        {
            ThrowIfDisposed();
            pump = answerPump ?? throw new InvalidOperationException("No answer provider is configured.");
            if (!ReferenceEquals(generation, permit) || context.Fence != permit.Fence || endRequested || recoveryRequested)
                return new AnswerStreamPumpResult(AnswerStreamPumpOutcome.Stale);
        }
        // Token registration and provider invocation occur outside the lifecycle lock. A clear
        // racing this admission is still rejected by the bound projection before every apply.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(permit.CancellationToken, cancellationToken);
        return await pump.RunAsync(context, linked.Token).ConfigureAwait(false);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TaskCompletionSource settlement;
            lock (sync)
            {
                ThrowIfDisposed();
                if (snapshot.State != SessionLifecycleState.Idle || endRequested || recoveryRequested) return;
                settlement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                startSettlement = settlement.Task;
                snapshot = snapshot with { State = SessionLifecycleState.Starting, Capture = SessionCaptureState.Connecting, Error = null };
            }
            // Retain one settlement signal even when invocation blocks or ignores cancellation.
            // Starting the effect on a worker also prevents synchronous effect code from blocking
            // the caller or escaping the deadline. A timed-out write can still commit later.
            Task<bool> start;
            try { start = Task.Run(() => PersistStartAttemptAsync(settlement), CancellationToken.None); }
            catch
            {
                settlement.TrySetResult();
                await EnterStartRecoveryAsync().ConfigureAwait(false);
                return;
            }
            bool committed;
            try { committed = await start.WaitAsync(startTimeout, CancellationToken.None).ConfigureAwait(false); }
            catch (TimeoutException) { await EnterStartRecoveryAsync().ConfigureAwait(false); return; }
            if (!committed) { await EnterStartRecoveryAsync().ConfigureAwait(false); return; }
            lock (sync) { if (disposed || pauseRequested || endRequested || recoveryRequested) return; }
            await OpenAsync().ConfigureAwait(false);
        }
        finally { commands.Release(); }
    }

    private async Task<bool> PersistStartAttemptAsync(TaskCompletionSource settlement)
    {
        try
        {
            // This is a local recheck, not an atomic store-write admission fence. The effect
            // implementation must enforce recovery fencing at its actual write boundary.
            lock (sync) { if (disposed || recoveryRequested) return false; }
            await effects.PersistStartAsync(session, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch { return false; }
        finally { settlement.TrySetResult(); }
    }

    private async Task EnterStartRecoveryAsync()
    {
        await EnterRecoveryUnlessDisposedAsync(EventErrorCategory.StorageUnavailable).ConfigureAwait(false);
    }

    private async Task EnterRecoveryUnlessDisposedAsync(EventErrorCategory category)
    {
        try { await EnterRecoveryAsync(category).ConfigureAwait(false); }
        catch (ObjectDisposedException)
        {
            // Disposal may have fenced recovery after a deadline was observed.
            lock (sync) { if (!disposed) throw; }
        }
    }

    public async Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            lock (sync)
            {
                if (snapshot.State != SessionLifecycleState.Paused || endRequested || recoveryRequested) return;
                if (lateOpenCleanup is { IsCompleted: false })
                    throw new InvalidOperationException("A prior capture open is still being cleaned up.");
                if (lateOpenCleanup is { IsCompletedSuccessfully: true } && !lateOpenCleanup.Result)
                    throw new InvalidOperationException("A prior capture open could not be safely cleaned up.");
                pauseRequested = false;
                pauseCompletion = null;
                snapshot = snapshot with { State = SessionLifecycleState.Starting, Capture = SessionCaptureState.Connecting, Error = null };
            }
            await OpenAsync().ConfigureAwait(false);
        }
        finally { commands.Release(); }
    }

    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TimelinePosition? cutoff = null;
        CancellationTokenSource? opening = null;
        TaskCompletionSource? completion = null;
        Task? previous = null;
        bool fenceFailed = false;
        lock (activation)
        {
            lock (sync)
            {
                ThrowIfDisposed();
                if (snapshot.State is not (SessionLifecycleState.Starting or SessionLifecycleState.Listening)) return;
                if (pauseRequested) previous = pauseCompletion?.Task;
                else
                {
                    cutoff = Position();
                    pauseRequested = true;
                    completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    pauseCompletion = completion;
                    opening = openingCancellation;
                }
            }
            if (previous is null)
            {
                try { effects.FenceCapture(session, CaptureStopReason.Pause, cutoff!); }
                catch { fenceFailed = true; }
            }
        }
        if (previous is not null) { await previous.WaitAsync(cancellationToken).ConfigureAwait(false); return; }
        try
        {
            Cancel(opening);
            if (fenceFailed) { await EnterRecoveryAsync(EventErrorCategory.DeviceUnavailable).ConfigureAwait(false); return; }
            await commands.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                lock (sync)
                {
                    if (endRequested || recoveryRequested || snapshot.State is SessionLifecycleState.Paused or SessionLifecycleState.Completed or SessionLifecycleState.Interrupted) return;
                }
                bool stopPending = false;
                try
                {
                    Task stop = StopCaptureAsync(CaptureStopReason.Pause);
                    try { await stop.WaitAsync(drainTimeout, CancellationToken.None).ConfigureAwait(false); }
                    catch (TimeoutException) { stopPending = true; _ = ObserveStopAsync(stop); throw; }
                    await effects.PauseAsync(session, cutoff!, CancellationToken.None).ConfigureAwait(false);
                    lock (sync)
                    {
                        if (!endRequested && !recoveryRequested)
                            snapshot = snapshot with { State = SessionLifecycleState.Paused, Capture = SessionCaptureState.Paused };
                    }
                }
                catch
                {
                    await EnterRecoveryAsync(EventErrorCategory.DeviceUnavailable).ConfigureAwait(false);
                    if (stopPending) lock (sync) snapshot = snapshot with { Capture = SessionCaptureState.Failed };
                }
            }
            finally { commands.Release(); }
        }
        finally { completion!.TrySetResult(); }
    }

    public async Task HideAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync) { ThrowIfDisposed(); if (!snapshot.OverlayVisible) return; }
        await effects.HideAsync(session, cancellationToken).ConfigureAwait(false);
        lock (sync) snapshot = snapshot with { OverlayVisible = false };
    }

    public async Task ClearContextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var boundary = Position();
        GenerationPermit? old;
        ContextEpoch epoch;
        TaskCompletionSource ready;
        lock (sync)
        {
            ThrowIfDisposed();
            if (endRequested || recoveryRequested || snapshot.State is SessionLifecycleState.Idle or SessionLifecycleState.Completed or SessionLifecycleState.Interrupted) return;
            if (boundary.Offset.Value < snapshot.ContextStart.Offset.Value) boundary = snapshot.ContextStart;
            epoch = new ContextEpoch(checked(snapshot.ContextEpoch.Value + 1));
            ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            contextReady = ready.Task;
            old = generation;
            generation = null;
            InvalidateAnswer();
            snapshot = snapshot with { ContextEpoch = epoch, ContextStart = boundary, ActiveRequest = null,
                Generation = old is null ? snapshot.Generation : SessionGenerationState.Cancelled };
        }
        old?.RequestCancellation();
        await clears.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            lock (sync) { if (snapshot.ContextEpoch != epoch || recoveryRequested || endRequested) return; }
            try { await effects.ClearDerivedContextAsync(session, epoch, boundary, CancellationToken.None).ConfigureAwait(false); }
            catch { await EnterRecoveryAsync(EventErrorCategory.Unknown).ConfigureAwait(false); }
        }
        finally { ready.TrySetResult(); clears.Release(); }
    }

    public async Task<GenerationPermit> BeginGenerationAsync(RequestId request, CancellationToken cancellationToken = default)
    {
        if (request.Value == Guid.Empty) throw new ArgumentException("A request identity is required.", nameof(request));
        cancellationToken.ThrowIfCancellationRequested();
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, admissionClosed.Token);
        while (true)
        {
            Task ready;
            lock (sync)
            {
                ThrowIfDisposed();
                if (endRequested || recoveryRequested || snapshot.State is not (SessionLifecycleState.Listening or SessionLifecycleState.Paused))
                    throw new InvalidOperationException("The session is not accepting foreground requests.");
                ready = contextReady;
            }
            try
            {
                await ready.WaitAsync(admission.Token).ConfigureAwait(false);
                await commands.WaitAsync(admission.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (admissionClosed.IsCancellationRequested)
            {
                throw new InvalidOperationException("The session is not accepting foreground requests.");
            }
            GenerationPermit? previous = null;
            try
            {
                GenerationPermit? next = null;
                bool activationFailed = false;
                lock (sync)
                {
                    ThrowIfDisposed();
                    if (endRequested || recoveryRequested || snapshot.State is not (SessionLifecycleState.Listening or SessionLifecycleState.Paused))
                        throw new InvalidOperationException("The session is not accepting foreground requests.");
                    if (!ReferenceEquals(ready, contextReady)) continue;
                    if (usedRequestIds.Contains(request))
                        throw new ArgumentException("A foreground request ID cannot be reused.", nameof(request));
                    if (usedRequestIds.Count >= MaximumRequestIds)
                        throw new InvalidOperationException("The session request identity limit was reached.");
                    // Reserve a later control version for Clear/End even if activation succeeds.
                    if (answerControlVersion >= long.MaxValue - 1)
                        throw new InvalidOperationException("The answer control version limit was reached.");
                    var fence = new AnswerFence(session, snapshot.ContextEpoch, request);
                    // Activation consumes its version even on failure. Do not expose a permit
                    // or retain the superseded generation if the projection rejects it.
                    AnswerProjectionResult activated = answerProjection.Activate(++answerControlVersion, fence);
                    previous = generation;
                    if (activated.Outcome != AnswerProjectionOutcome.Applied)
                    {
                        generation = null;
                        answerPresent = false;
                        snapshot = snapshot with { ActiveRequest = null, Generation = SessionGenerationState.Failed };
                        activationFailed = true;
                    }
                    else
                    {
                        answerPresent = true;
                        usedRequestIds.Add(request);
                        next = new GenerationPermit(fence);
                        generation = next;
                        snapshot = snapshot with { ActiveRequest = fence, Generation = SessionGenerationState.BuildingContext };
                    }
                }
                if (activationFailed) throw new InvalidOperationException("Answer projection activation failed.");
                return next!;
            }
            finally
            {
                commands.Release();
                previous?.RequestCancellation();
            }
        }
    }

    public bool IsCurrent(AnswerFence fence)
    {
        ArgumentNullException.ThrowIfNull(fence);
        lock (sync) return !endRequested && !recoveryRequested && generation?.Fence == fence &&
            snapshot.Generation is SessionGenerationState.BuildingContext or SessionGenerationState.Streaming;
    }

    public bool MarkGenerationStreaming(AnswerFence fence)
    {
        ArgumentNullException.ThrowIfNull(fence);
        lock (sync)
        {
            // A bound pump owns the Started transition as part of projection application.
            if (answerPump is not null) return false;
            if (endRequested || recoveryRequested || generation?.Fence != fence || snapshot.Generation != SessionGenerationState.BuildingContext) return false;
            snapshot = snapshot with { Generation = SessionGenerationState.Streaming };
            return true;
        }
    }

    public bool FailGeneration(AnswerFence fence)
    {
        ArgumentNullException.ThrowIfNull(fence);
        GenerationPermit? previous;
        lock (sync)
        {
            if (endRequested || recoveryRequested || generation?.Fence != fence ||
                snapshot.Generation is not (SessionGenerationState.BuildingContext or SessionGenerationState.Streaming)) return false;
            previous = generation;
            generation = null;
            InvalidateAnswer();
            snapshot = snapshot with { ActiveRequest = null, Generation = SessionGenerationState.Failed };
        }
        previous?.RequestCancellation();
        return true;
    }

    public bool CompleteGeneration(AnswerFence fence)
    {
        ArgumentNullException.ThrowIfNull(fence);
        lock (sync)
        {
            // Bound requests can complete only through an accepted provider terminal.
            if (answerPump is not null) return false;
            if (endRequested || recoveryRequested || generation?.Fence != fence ||
                snapshot.Generation is not (SessionGenerationState.BuildingContext or SessionGenerationState.Streaming)) return false;
            generation = null;
            InvalidateAnswer();
            snapshot = snapshot with { ActiveRequest = null, Generation = SessionGenerationState.Completed };
            return true;
        }
    }

    public async Task EndAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TimelinePosition? cutoff = null;
        CancellationTokenSource? opening = null;
        GenerationPermit? old = null;
        TaskCompletionSource? completion = null;
        TaskCompletionSource? settlement = null;
        Task? previous = null;
        bool fenceFailed = false;
        bool finalizationObserved = false;
        lock (activation)
        {
            lock (sync)
            {
                ThrowIfDisposed();
                if (snapshot.State is SessionLifecycleState.Idle or SessionLifecycleState.Completed or SessionLifecycleState.Interrupted or SessionLifecycleState.RecoveryRequired) return;
                if (endRequested) previous = endCompletion?.Task;
                else
                {
                    cutoff = Position();
                    endRequested = true;
                    completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    endCompletion = completion;
                    settlement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    finalizationSettlement = settlement.Task;
                    opening = openingCancellation;
                    old = generation;
                    generation = null;
                    InvalidateAnswer();
                    snapshot = snapshot with { State = SessionLifecycleState.Stopping, ActiveRequest = null,
                        Generation = old is null ? snapshot.Generation : SessionGenerationState.Cancelled };
                }
            }
            if (previous is null)
            {
                try { effects.FenceCapture(session, CaptureStopReason.End, cutoff!); }
                catch { fenceFailed = true; }
            }
        }
        if (previous is not null) { await previous.WaitAsync(cancellationToken).ConfigureAwait(false); return; }
        try
        {
            Cancel(admissionClosed);
            Cancel(opening);
            old?.RequestCancellation();
            if (fenceFailed) { await EnterRecoveryUnlessDisposedAsync(EventErrorCategory.DeviceUnavailable).ConfigureAwait(false); return; }
            await commands.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                lock (sync) { if (disposed || recoveryRequested || snapshot.State == SessionLifecycleState.Completed) return; }
                bool stopPending = false;
                EventErrorCategory failure = EventErrorCategory.DeviceUnavailable;
                try
                {
                    Task stop = StopCaptureAsync(CaptureStopReason.End);
                    try { await stop.WaitAsync(drainTimeout, CancellationToken.None).ConfigureAwait(false); }
                    catch (TimeoutException) { stopPending = true; _ = ObserveStopAsync(stop); throw; }
                    failure = EventErrorCategory.ProviderUnavailable;
                    using var drainCancellation = new CancellationTokenSource();
                    Task<DrainOutcome> draining = effects.StopAndDrainAsync(session, cutoff!, drainTimeout, drainCancellation.Token);
                    DrainOutcome outcome;
                    // Give a cooperative effect a short scheduling grace to report its already-expired
                    // deadline. The effect must fence results at the deadline itself.
                    try { outcome = await draining.WaitAsync(drainTimeout + TimeSpan.FromMilliseconds(50), CancellationToken.None).ConfigureAwait(false); }
                    catch (TimeoutException) { Cancel(drainCancellation); _ = ObserveDrainAsync(draining); throw; }
                    catch (TranscriptWriteUnresolvedException) { failure = EventErrorCategory.StorageUnavailable; throw; }
                    failure = EventErrorCategory.StorageUnavailable;
                    Task finalization;
                    lock (activation)
                    {
                        lock (sync) { if (disposed || recoveryRequested) return; }
                        finalization = effects.FinalizeAndEnqueueAsync(session, outcome, CancellationToken.None);
                    }
                    if (finalization is null) throw new InvalidOperationException("Finalization did not return a task.");
                    _ = ObserveSettlementAsync(finalization, settlement!);
                    finalizationObserved = true;
                    await finalization.WaitAsync(finalizationTimeout, CancellationToken.None).ConfigureAwait(false);
                    lock (sync)
                    {
                        if (!recoveryRequested) snapshot = snapshot with { State = SessionLifecycleState.Completed, Capture = SessionCaptureState.Stopped };
                    }
                }
                catch
                {
                    await EnterRecoveryUnlessDisposedAsync(failure).ConfigureAwait(false);
                    if (stopPending) lock (sync) { if (!disposed) snapshot = snapshot with { Capture = SessionCaptureState.Failed }; }
                }
            }
            finally { commands.Release(); }
        }
        finally
        {
            // If no task was returned, the effect contract requires that no finalization work
            // was admitted. Otherwise its observer resolves the signal only when it settles.
            if (!finalizationObserved) settlement!.TrySetResult();
            completion!.TrySetResult();
        }
    }

    public Task ReportPersistenceFailureAsync(CancellationToken cancellationToken = default) =>
        EnterRecoveryCoreAsync(EventErrorCategory.StorageUnavailable, cancellationToken);

    internal Task ReportTranscriptFailureAsync(EventErrorCategory category) =>
        EnterRecoveryCoreAsync(category, CancellationToken.None);

    private Task EnterRecoveryAsync(EventErrorCategory category = EventErrorCategory.StorageUnavailable) =>
        EnterRecoveryCoreAsync(category, CancellationToken.None);

    private async Task EnterRecoveryCoreAsync(EventErrorCategory category, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CancellationTokenSource? opening;
        GenerationPermit? old;
        ICaptureLease? lease;
        Task<bool>? inFlightStop;
        TaskCompletionSource settlement;
        bool fenced = true;
        lock (activation)
        {
            lock (sync)
            {
                ThrowIfDisposed();
                if (recoveryRequested) return;
                recoveryRequested = true;
                settlement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                recoveryStopSettlement = settlement.Task;
                opening = openingCancellation;
                old = generation;
                generation = null;
                InvalidateAnswer();
                snapshot = snapshot with { State = SessionLifecycleState.RecoveryRequired, ActiveRequest = null,
                    Generation = old is null ? snapshot.Generation : SessionGenerationState.Cancelled, Error = category };
            }
            lease = Interlocked.Exchange(ref capture, null);
            inFlightStop = captureStopResult;
            try { effects.FenceCapture(session, CaptureStopReason.Recovery, Position()); }
            catch { fenced = false; }
        }
        Cancel(admissionClosed);
        Cancel(opening);
        old?.RequestCancellation();
        Task effectStop;
        try { effectStop = effects.StopForRecoveryAsync(session, CancellationToken.None); }
        catch { effectStop = Task.FromException(new InvalidOperationException("Recovery stop failed.")); }
        bool stopped = fenced;
        try
        {
            Task leaseStop = lease is null ? Task.CompletedTask : StopLeaseAsync(lease, CaptureStopReason.Recovery);
            Task all = Task.WhenAll(effectStop, leaseStop, inFlightStop ?? Task.FromResult(true));
            _ = ObserveSettlementAsync(all, settlement);
            await all.WaitAsync(drainTimeout, CancellationToken.None).ConfigureAwait(false);
            if (inFlightStop is not null && !await inFlightStop.ConfigureAwait(false)) stopped = false;
        }
        catch { stopped = false; }
        lock (sync) { if (!disposed) snapshot = snapshot with { Capture = stopped ? SessionCaptureState.Stopped : SessionCaptureState.Failed }; }
    }

    public async Task MarkInterruptedAsync(CancellationToken cancellationToken = default)
    {
        await commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (Snapshot.State != SessionLifecycleState.Idle) return;
            try
            {
                await effects.MarkInterruptedAsync(session, CancellationToken.None).ConfigureAwait(false);
                lock (sync)
                {
                    if (!recoveryRequested)
                        snapshot = snapshot with { State = SessionLifecycleState.Interrupted, Capture = SessionCaptureState.Stopped };
                }
            }
            catch { await EnterRecoveryAsync().ConfigureAwait(false); }
        }
        finally { commands.Release(); }
    }

    private async Task OpenAsync()
    {
        using var opening = new CancellationTokenSource();
        lock (sync)
        {
            if (disposed || pauseRequested || endRequested || recoveryRequested) return;
            openingCancellation = opening;
        }
        Task<ICaptureLease>? task = null;
        try
        {
            task = effects.OpenCaptureAsync(session, opening.Token);
            ICaptureLease opened = await task.WaitAsync(opening.Token).ConfigureAwait(false);
            bool stop;
            lock (activation)
            {
                lock (sync) stop = disposed || pauseRequested || endRequested || recoveryRequested;
                if (!stop)
                {
                    capture = opened;
                    opened.Activate();
                    lock (sync) snapshot = snapshot with { State = SessionLifecycleState.Listening, Capture = SessionCaptureState.Live };
                }
            }
            if (stop)
            {
                try { await StopLeaseAsync(opened, CaptureStopReason.Pause).ConfigureAwait(false); }
                catch
                {
                    await EnterRecoveryAsync(EventErrorCategory.DeviceUnavailable).ConfigureAwait(false);
                    lock (sync) snapshot = snapshot with { Capture = SessionCaptureState.Failed };
                }
                return;
            }
        }
        catch (OperationCanceledException) when (opening.IsCancellationRequested)
        {
            if (task is not null) lateOpenCleanup = CleanupLateOpenAsync(task);
        }
        catch
        {
            bool cleanupFailed = false;
            if (capture is not null)
            {
                try { await StopCaptureAsync(CaptureStopReason.Recovery).ConfigureAwait(false); } catch { cleanupFailed = true; }
            }
            if (cleanupFailed)
            {
                await EnterRecoveryAsync(EventErrorCategory.DeviceUnavailable).ConfigureAwait(false);
                lock (sync) snapshot = snapshot with { Capture = SessionCaptureState.Failed };
                return;
            }
            lock (sync)
            {
                if (!pauseRequested && !endRequested && !recoveryRequested)
                    snapshot = snapshot with { State = SessionLifecycleState.Interrupted, Capture = SessionCaptureState.Stopped, Error = EventErrorCategory.DeviceUnavailable };
            }
        }
        finally
        {
            lock (sync) { if (ReferenceEquals(openingCancellation, opening)) openingCancellation = null; }
        }
    }

    private static async Task<bool> CleanupLateOpenAsync(Task<ICaptureLease> task)
    {
        ICaptureLease lease;
        try { lease = await task.ConfigureAwait(false); }
        catch { return true; } // Opening owns and releases resources on failure.
        try { await StopLeaseAsync(lease, CaptureStopReason.Pause).ConfigureAwait(false); return true; }
        catch { return false; }
    }

    private static async Task ObserveDrainAsync(Task<DrainOutcome> task)
    {
        try { _ = await task.ConfigureAwait(false); } catch { }
    }

    private static async Task ObserveSettlementAsync(Task task, TaskCompletionSource settlement)
    {
        try { await task.ConfigureAwait(false); }
        catch { /* The settlement signal does not report the operation outcome. */ }
        finally { settlement.TrySetResult(); }
    }

    private static async Task ObserveStopAsync(Task task)
    {
        try { await task.ConfigureAwait(false); } catch { }
    }

    private async Task StopCaptureAsync(CaptureStopReason reason)
    {
        ICaptureLease? current;
        TaskCompletionSource<bool>? result = null;
        lock (activation)
        {
            current = Interlocked.Exchange(ref capture, null);
            if (current is not null)
            {
                result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                captureStopResult = result.Task;
            }
        }
        if (current is null) return;
        try { await StopLeaseAsync(current, reason).ConfigureAwait(false); result!.TrySetResult(true); }
        catch { result!.TrySetResult(false); throw; }
    }

    private static async Task StopLeaseAsync(ICaptureLease lease, CaptureStopReason reason)
    {
        try { await lease.StopAsync(reason, CancellationToken.None).ConfigureAwait(false); }
        finally { await lease.DisposeAsync().ConfigureAwait(false); }
    }

    private TimelinePosition Position()
    {
        TimelinePosition position = clock.GetPosition();
        if (position.TimelineEpoch != clock.Anchor.Origin.TimelineEpoch || position.Offset.Value < clock.Anchor.Origin.Offset.Value)
            throw new InvalidOperationException("The session clock returned an invalid position.");
        return position;
    }

    private static void Cancel(CancellationTokenSource? source)
    {
        try { source?.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { }
    }

    // Called only under sync. Each invalidation consumes a version only when an answer
    // exists; there can be at most one per successfully admitted, bounded request ID.
    private void InvalidateAnswer()
    {
        if (!answerPresent) return;
        answerProjection.Invalidate(++answerControlVersion);
        answerPresent = false;
    }

    private sealed class LifecycleAnswerProjection(SessionLifecycleCoordinator owner) : IAnswerProjectionPort
    {
        public AnswerProjectionSnapshot Snapshot
        {
            get { lock (owner.sync) return owner.answerProjection.Snapshot; }
        }

        public bool IsActiveFence(AnswerFence fence)
        {
            lock (owner.sync)
                return owner.IsCurrentAnswer(fence) && owner.answerProjection.IsActiveFence(fence);
        }

        public bool CanRetainCitations(ImmutableArray<CitationId> citations) => owner.answerProjection.CanRetainCitations(citations);
        public bool CanRetainTerminal(AnswerCompleted completed) => owner.answerProjection.CanRetainTerminal(completed);

        public AnswerProjectionResult Apply(AnswerEvent answerEvent)
        {
            lock (owner.sync)
            {
                if (!owner.IsCurrentAnswer(answerEvent.Header.Fence))
                    return new AnswerProjectionResult(AnswerProjectionOutcome.Stale, owner.answerProjection.Snapshot);

                AnswerProjectionResult result = owner.answerProjection.Apply(answerEvent);
                if (result.Outcome == AnswerProjectionOutcome.ProtocolFailure)
                {
                    owner.generation = null;
                    owner.snapshot = owner.snapshot with { ActiveRequest = null, Generation = SessionGenerationState.Failed };
                }
                else if (result.Outcome == AnswerProjectionOutcome.Applied)
                {
                    SessionGenerationState? state = result.Snapshot.State switch
                    {
                        AnswerProjectionState.Streaming => SessionGenerationState.Streaming,
                        AnswerProjectionState.Completed => SessionGenerationState.Completed,
                        AnswerProjectionState.Cancelled => SessionGenerationState.Cancelled,
                        AnswerProjectionState.Failed => SessionGenerationState.Failed,
                        _ => null
                    };
                    if (state is { } current)
                    {
                        if (current != SessionGenerationState.Streaming) owner.generation = null;
                        owner.snapshot = owner.snapshot with
                        {
                            Generation = current,
                            ActiveRequest = current == SessionGenerationState.Streaming ? owner.generation?.Fence : null
                        };
                    }
                }
                return result;
            }
        }
    }

    // The caller holds sync. The projection then takes its own lock, preserving the
    // pump -> lifecycle -> projection order without calling pump or provider code.
    private bool IsCurrentAnswer(AnswerFence fence) => !disposed && !endRequested && !recoveryRequested &&
        generation?.Fence == fence && snapshot.Generation is SessionGenerationState.BuildingContext or SessionGenerationState.Streaming;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);

    public async ValueTask DisposeAsync()
    {
        bool shouldStop;
        lock (sync) shouldStop = !disposed && snapshot.State is not (SessionLifecycleState.Idle or SessionLifecycleState.Completed or SessionLifecycleState.Interrupted or SessionLifecycleState.RecoveryRequired);
        if (shouldStop) await EnterRecoveryUnlessDisposedAsync(EventErrorCategory.Cancelled).ConfigureAwait(false);
        CancellationTokenSource? opening;
        GenerationPermit? old;
        TaskCompletionSource shutdown;
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            captureShutdown = shutdown;
            opening = openingCancellation;
            old = generation;
            generation = null;
            InvalidateAnswer();
        }
        Cancel(admissionClosed);
        Cancel(opening);
        old?.RequestCancellation();
        if (!await commands.WaitAsync(drainTimeout).ConfigureAwait(false))
        {
            // One outstanding operation can still hold the gate (for example, an
            // ambiguous durable start). Acquisition is already fenced. Cleanup is
            // deferred rather than claiming that pending work was cancelled.
            _ = CleanupWhenAvailableAsync(shutdown);
            return;
        }
        await StopForDisposalAsync(shutdown).ConfigureAwait(false);
    }

    private async Task CleanupWhenAvailableAsync(TaskCompletionSource shutdown)
    {
        await commands.WaitAsync().ConfigureAwait(false);
        await StopForDisposalAsync(shutdown).ConfigureAwait(false);
    }

    private async Task StopForDisposalAsync(TaskCompletionSource shutdown)
    {
        try
        {
            try { await StopCaptureAsync(CaptureStopReason.Recovery).ConfigureAwait(false); }
            catch { lock (sync) snapshot = snapshot with { Capture = SessionCaptureState.Failed }; }
        }
        finally
        {
            // The command gate has drained any in-progress open. Disposal has closed new
            // admission, so these are the last capture operations that can hold resources.
            Task lateOpen = (Task?)lateOpenCleanup ?? Task.CompletedTask;
            Task stopping;
            lock (activation) stopping = (Task?)captureStopResult ?? Task.CompletedTask;
            Task recoveryStop;
            lock (sync) recoveryStop = recoveryStopSettlement;
            commands.Release();
            _ = ObserveSettlementAsync(Task.WhenAll(lateOpen, stopping, recoveryStop), shutdown);
        }
    }
}
