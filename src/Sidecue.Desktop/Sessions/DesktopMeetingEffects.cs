using Sidecue.Application.Abstractions;
using Sidecue.Application.Sessions;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Windows.Audio;

namespace Sidecue.Desktop.Sessions;

/// <summary>Connects the meeting lifecycle and capture factory to the app-owned encrypted writer.</summary>
internal sealed class DesktopMeetingEffects : ISessionLifecycleEffects, ITranscriptCaptureFactory
{
    private readonly SqliteSessionStore store;
    private readonly QpcSessionClock clock;
    private readonly DesktopMeetingSettings settings;
    private readonly ITranscriptCaptureFactory captureFactory;
    private readonly TranscriptPresentationFeed presentation;
    private readonly SessionRegistration registration;
    private readonly SessionFinalizationFence finalizationFence;
    private SessionLifecycleCoordinator? lifecycle;
    private EndReceipt? finalization;

    internal DesktopMeetingEffects(SqliteSessionStore store, QpcSessionClock clock, DesktopMeetingSettings settings,
        ITranscriptCaptureFactory captureFactory, TranscriptPresentationFeed presentation)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(captureFactory);
        ArgumentNullException.ThrowIfNull(presentation);
        if (settings.Microphone.Value == Guid.Empty || settings.Playback.Value == Guid.Empty ||
            settings.Microphone == settings.Playback)
            throw new ArgumentException("The meeting requires distinct microphone and playback identities.", nameof(settings));
        if (settings.SummaryTemplateVersion <= 0)
            throw new ArgumentException("The meeting requires a summary template version.", nameof(settings));
        if (presentation.SessionId != clock.Anchor.SessionId)
            throw new ArgumentException("The presentation feed belongs to another meeting.", nameof(presentation));

        this.store = store;
        this.clock = clock;
        this.settings = settings;
        this.captureFactory = captureFactory;
        this.presentation = presentation;
        // The persisted QPC rate describes the 100 ns units returned by WASAPI.
        registration = new SessionRegistration(clock.Anchor, "qpc", clock.QpcAtOrigin.TicksPerSecond,
            settings.ProfileVersionId, settings.Language, settings.SpeechConfiguration);
        finalizationFence = new SessionFinalizationFence(clock.Anchor.SessionId);
    }

    public EndReceipt? Finalization => Volatile.Read(ref finalization);

    internal void AttachLifecycle(SessionLifecycleCoordinator coordinator) => lifecycle = coordinator;

    public Task PersistStartAsync(SessionId session, CancellationToken cancellationToken)
    {
        RequireSession(session);
        ThrowIfRecoveryFenced();
        return store.RegisterSessionAsync(registration, cancellationToken);
    }

    public async Task<TranscriptCaptureBatch> OpenAsync(SessionId session, TranscriptUploadGate gate,
        CancellationToken cancellationToken)
    {
        RequireSession(session);
        ThrowIfRecoveryFenced();
        var batch = await captureFactory.OpenAsync(session, gate, cancellationToken).ConfigureAwait(false);
        try
        {
            if (batch?.Sources is not { Count: 2 } || batch.Transcriber is null)
                throw new InvalidOperationException("Capture must supply two source runs and a transcriber.");

            var first = batch.Sources[0];
            var second = batch.Sources[1];
            var firstStream = PrepareRegistration(first);
            var secondStream = PrepareRegistration(second);
            if (firstStream.Kind == secondStream.Kind || ReferenceEquals(first.Capture, second.Capture))
                throw new InvalidOperationException("Capture must supply a distinct run for each configured source.");

            ThrowIfRecoveryFenced();
            await RegisterStreamAsync(firstStream, cancellationToken).ConfigureAwait(false);
            ThrowIfRecoveryFenced();
            await RegisterStreamAsync(secondStream, cancellationToken).ConfigureAwait(false);
            return new TranscriptCaptureBatch([first, second], batch.Transcriber);
        }
        catch
        {
            if (batch?.Sources is { } sources)
                await DisposeFailedBatchAsync(sources).ConfigureAwait(false);
            throw;
        }
    }

    public void FenceCapture(SessionId session, CaptureStopReason reason, TimelinePosition cutoff)
    {
        RequireSession(session);
        if (reason == CaptureStopReason.Recovery) finalizationFence.FenceRecovery();
    }

    public async Task FinalizeAndEnqueueAsync(SessionId session, DrainOutcome outcome, CancellationToken cancellationToken)
    {
        RequireSession(session);
        var version = presentation.ConfirmedVersion;
        if (version is null)
        {
            // End can win after durable Start but before capture preflight initializes the feed.
            var history = await store.ReadExistingSessionAsync(session, cancellationToken).ConfigureAwait(false);
            if (history is null || history.SessionId != session)
                throw new InvalidOperationException("End requires a verified transcript version.");
            version = history.CommitVersion;
        }
        var write = new EndSessionWrite(session, version.Value, registration.ProfileVersionId, settings.SummaryTemplateVersion,
            outcome.Complete, clock.GetUtcNow());
        var receipt = await store.EndAndEnqueueSummaryAsync(write, finalizationFence, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref finalization, receipt);
    }

    // TranscriptCaptureEffects supplies activation, lease shutdown and the drain.
    public Task<ICaptureLease> OpenCaptureAsync(SessionId session, CancellationToken cancellationToken) =>
        Task.FromException<ICaptureLease>(new InvalidOperationException("Capture opens through the transcript effects."));

    public Task<DrainOutcome> StopAndDrainAsync(SessionId session, TimelinePosition cutoff, TimeSpan deadline,
        CancellationToken cancellationToken) =>
        Task.FromException<DrainOutcome>(new InvalidOperationException("Capture drains through the transcript effects."));

    public Task PauseAsync(SessionId session, TimelinePosition cutoff, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public Task StopForRecoveryAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;

    // The meeting has no derived cache or overlay registration. The coordinator owns their local state.
    public Task ClearDerivedContextAsync(SessionId session, ContextEpoch epoch, TimelinePosition boundary,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public Task HideAsync(SessionId session, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task MarkInterruptedAsync(SessionId session, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Interrupted session recovery is not configured."));

    private async Task RegisterStreamAsync(AudioStreamRegistration stream, CancellationToken cancellationToken)
    {
        try { await store.RegisterStreamAsync(stream, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            if (lifecycle is { } owner)
            {
                try { await owner.ReportPersistenceFailureAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }
            throw;
        }
    }

    private AudioStreamRegistration PrepareRegistration(TranscriptPipelineSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(source.Capture);
        ArgumentNullException.ThrowIfNull(source.Request);
        var request = source.Request;
        RequireSession(request.Source.SessionId);
        if (request.StreamStart.TimelineEpoch != registration.Anchor.Origin.TimelineEpoch ||
            request.StreamStart.Offset.Value < registration.Anchor.Origin.Offset.Value ||
            !string.Equals(request.Language, registration.Language, StringComparison.Ordinal) ||
            request.ProviderConfiguration != registration.SpeechConfiguration)
            throw new InvalidOperationException("The capture request conflicts with the registered meeting settings.");

        var id = request.Source.SourceId;
        var kind = id == settings.Microphone ? CaptureSourceKind.Microphone :
            id == settings.Playback ? CaptureSourceKind.RemotePlayback :
            throw new InvalidOperationException("The capture request belongs to an unconfigured source.");
        return new AudioStreamRegistration(request.Source, kind, request.StreamStart);
    }

    private void RequireSession(SessionId session)
    {
        if (session != registration.Anchor.SessionId)
            throw new ArgumentException("The effect belongs to another session.", nameof(session));
    }

    private void ThrowIfRecoveryFenced()
    {
        if (finalizationFence.IsFenced) throw new InvalidOperationException("The session is in recovery.");
    }

    private static async Task DisposeFailedBatchAsync(IReadOnlyList<TranscriptPipelineSource> sources)
    {
        var disposed = new HashSet<IAudioCaptureRun>(ReferenceEqualityComparer.Instance);
        foreach (var source in sources)
        {
            if (source?.Capture is not { } capture || !disposed.Add(capture)) continue;
            try { await capture.DisposeAsync().ConfigureAwait(false); }
            catch { /* Preserve the opening failure and attempt to release every remaining run. */ }
        }
    }
}
