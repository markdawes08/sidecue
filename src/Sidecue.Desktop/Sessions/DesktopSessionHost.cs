using Sidecue.Application.Context;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Infrastructure.Security;
using Sidecue.Windows.Audio;

namespace Sidecue.Desktop.Sessions;

/// <summary>Application-owned encrypted store and the current Desktop meeting.</summary>
public sealed class DesktopSessionHost : IAsyncDisposable
{
    private readonly SqliteSessionStore store;
    private readonly object sync = new();
    private DesktopMeeting? meeting;
    private Task? shutdown;

    private DesktopSessionHost(SqliteSessionStore store) => this.store = store;

    public static async Task<DesktopSessionHost> OpenAsync(SidecueDataPaths paths, string nativeLibraryPath,
        string appVersion, bool createNew, CancellationToken ct = default)
    {
        var database = new EncryptedDatabaseStore(paths, nativeLibraryPath);
        var store = await SqliteSessionStore.OpenAsync(database, appVersion, createNew, ct).ConfigureAwait(false);
        return new DesktopSessionHost(store);
    }

    public IAssistanceProfileStore Profiles => store;

    /// <summary>Creates a meeting with a fresh session and QPC timeline.</summary>
    /// <param name="settings">The validated configuration to pin for this meeting.</param>
    /// <param name="createCaptureFactory">Constructs the inert adapter factory using the session clock.</param>
    public DesktopMeeting CreateMeeting(DesktopMeetingSettings settings, Func<QpcSessionClock, ITranscriptCaptureFactory> createCaptureFactory)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(createCaptureFactory);
        lock (sync) EnsureAvailable();
        var clock = new QpcSessionClock(new SessionId(Guid.NewGuid()), new TimelineEpochId(Guid.NewGuid()));
        var factory = createCaptureFactory(clock);
        lock (sync)
        {
            EnsureAvailable();
            meeting = new DesktopMeeting(store, clock, settings, factory);
            return meeting;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (sync)
        {
            var current = meeting;
            return new ValueTask(shutdown ??= Task.Run(() => CloseAsync(current)));
        }
    }

    private void EnsureAvailable()
    {
        ObjectDisposedException.ThrowIf(shutdown is not null, this);
        if (meeting is { IsSettled: false })
            throw new InvalidOperationException("The prior meeting has not settled.");
    }

    private async Task CloseAsync(DesktopMeeting? current)
    {
        try
        {
            if (current is not null) await current.DisposeAsync().ConfigureAwait(false);
        }
        finally { await store.DisposeAsync().ConfigureAwait(false); }
    }
}

/// <summary>Settings and logical source identities pinned at meeting Start.</summary>
public sealed record DesktopMeetingSettings(ProfileVersionId ProfileVersionId, string Language,
    ProviderConfigurationReference SpeechConfiguration, int SummaryTemplateVersion, SourceId Microphone, SourceId Playback);
