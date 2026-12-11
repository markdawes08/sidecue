using Sidecue.Application.Sessions;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Windows.Audio;

namespace Sidecue.Desktop.Sessions;

/// <summary>The Desktop owner of one meeting's lifecycle, capture and presentation.</summary>
public sealed class DesktopMeeting : IAsyncDisposable
{
    private readonly SqliteSessionStore store;
    private readonly DesktopMeetingEffects durableEffects;
    private readonly TranscriptCaptureEffects captureEffects;
    private readonly object sync = new();
    private Task? shutdown;

    internal DesktopMeeting(SqliteSessionStore store, QpcSessionClock clock, DesktopMeetingSettings settings,
        ITranscriptCaptureFactory factory)
    {
        this.store = store;
        var session = clock.Anchor.SessionId;
        Presentation = new TranscriptPresentationFeed(session);
        durableEffects = new DesktopMeetingEffects(store, clock, settings, factory, Presentation);
        captureEffects = new TranscriptCaptureEffects(session, durableEffects, durableEffects, store, Presentation,
            queueCapacity: 32, projectionCapacity: 64);
        Lifecycle = new SessionLifecycleCoordinator(session, clock, captureEffects, TimeSpan.FromSeconds(5));
        durableEffects.AttachLifecycle(Lifecycle);
    }

    /// <summary>Accepts meeting commands. The meeting owner controls its disposal.</summary>
    public SessionLifecycleCoordinator Lifecycle { get; }
    public TranscriptPresentationFeed Presentation { get; }
    public EndReceipt? Finalization => durableEffects.Finalization;
    internal bool IsSettled { get { lock (sync) return shutdown is { IsCompletedSuccessfully: true }; } }

    public TranscriptPresentationCursor CreatePresentationCursor(TranscriptCommitVersion lastApplied = default) =>
        new(Presentation, store, lastApplied);

    public ValueTask DisposeAsync()
    {
        lock (sync) return new ValueTask(shutdown ??= Task.Run(CloseAsync));
    }

    private async Task CloseAsync()
    {
        try { await Lifecycle.EndAsync().ConfigureAwait(false); }
        finally
        {
            await Lifecycle.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(Lifecycle.WaitForStartSettlementAsync(), Lifecycle.WaitForFinalizationSettlementAsync(),
                Lifecycle.WaitForCaptureShutdownAsync()).ConfigureAwait(false);
            await captureEffects.DisposeAsync().ConfigureAwait(false);
            await captureEffects.WaitForShutdownAsync().ConfigureAwait(false);
        }
    }
}
