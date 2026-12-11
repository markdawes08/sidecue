using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Application.Sessions;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Sidecue.Desktop.Sessions;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Infrastructure.Security;
using Sidecue.Windows.Audio;
using Xunit;

namespace Sidecue.Desktop.Tests;

public sealed class DesktopMeetingTests
{
    private const string AppVersion = "0.1.0";
    private const string NativePathVariable = "SIDECUE_SQLCIPHER_NATIVE_PATH";
    private const int SampleCount = 16;
    private const int FrameDuration = 1_000;
    private static readonly AudioFormat Format = new(16_000, 1, AudioSampleRepresentation.Pcm16, AudioByteOrder.LittleEndian);
    private static readonly StreamEpoch MicrophoneEpoch = new(3);
    private static readonly StreamEpoch PlaybackEpoch = new(7);

    [SqlCipherFact]
    public async Task DesktopMeetingReopensBothSourcesAndOnePendingSummary()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        CancellationToken ct = deadline.Token;
        using var directory = new DisposableDataDirectory();
        string nativePath = Environment.GetEnvironmentVariable(NativePathVariable)
            ?? throw new InvalidOperationException("Configure the reviewed SQLCipher test DLL.");
        var settings = new DesktopMeetingSettings(new ProfileVersionId(Guid.NewGuid()), "en",
            new ProviderConfigurationReference("synthetic-speech", "fixture-1"), 2, new SourceId(Guid.NewGuid()),
            new SourceId(Guid.NewGuid()));
        SessionClockAnchor anchor;
        EndReceipt receipt;
        var shown = new List<CommittedTranscriptEntry>();
        await using (DesktopSessionHost host = await DesktopSessionHost.OpenAsync(directory.Paths, nativePath, AppVersion, createNew: true, ct))
        {
            var model = new AssistanceModelSettings(
                new GenerationConfiguration(new ProviderConfigurationReference("synthetic-generator", "fixture-1"),
                    "synthetic-model", "capability-1"),
                new TokenBudget(100, 20), contextLimit: 120, outputLimit: 20);
            await host.Profiles.SaveVersionAsync(new AssistanceProfileId(Guid.NewGuid()), settings.ProfileVersionId,
                new AssistanceProfileSettings("Synthetic profile", "", "", null, model, model), ct);

            FixtureCaptureFactory? factory = null;
            await using var meeting = host.CreateMeeting(settings, clock => factory = new FixtureCaptureFactory(clock, settings));
            FixtureCaptureFactory capture = Assert.IsType<FixtureCaptureFactory>(factory);
            anchor = capture.Clock.Anchor;
            await meeting.Lifecycle.StartAsync(ct);
            Assert.Equal(SessionLifecycleState.Listening, meeting.Lifecycle.Snapshot.State);
            Assert.Equal(SessionCaptureState.Live, meeting.Lifecycle.Snapshot.Capture);

            var confirmed = new TranscriptCommitVersion(3);
            while (meeting.Presentation.ConfirmedVersion != confirmed)
            {
                Assert.Equal(SessionLifecycleState.Listening, meeting.Lifecycle.Snapshot.State);
                await Task.Delay(10, ct);
            }
            var cursor = meeting.CreatePresentationCursor();
            await cursor.CatchUpAsync(new TranscriptCutoffReadLimits(1, 4096), (entry, _) =>
            {
                shown.Add(entry);
                return ValueTask.CompletedTask;
            }, ct);
            Assert.Equal<long>([1, 2, 3], shown.Select(entry => entry.CommitVersion.Value));
            Assert.Equal(confirmed, cursor.LastApplied);
            Assert.False(cursor.CatchUpPending);

            await meeting.Lifecycle.EndAsync(ct);
            Assert.Equal(SessionLifecycleState.Completed, meeting.Lifecycle.Snapshot.State);
            Assert.Equal(SessionCaptureState.Stopped, meeting.Lifecycle.Snapshot.Capture);
            receipt = Assert.IsType<EndReceipt>(meeting.Finalization);
            Assert.Equal(confirmed, receipt.Write.TranscriptVersion);
            Assert.True(receipt.Write.Complete);
            Assert.Equal(anchor.SessionId, receipt.Write.SessionId);
            Assert.Equal(settings.ProfileVersionId, receipt.Write.ProfileVersionId);
            Assert.Equal(settings.SummaryTemplateVersion, receipt.Write.TemplateVersion);
            Assert.NotEqual(Guid.Empty, receipt.SummaryJobId);
            await meeting.DisposeAsync();
            Assert.All(capture.Runs, run =>
            {
                Assert.Equal(CaptureStopReason.End, run.StopReason);
                Assert.True(run.Disposed);
            });
            var profile = Assert.IsType<AssistanceProfileVersion>(await host.Profiles.ReadVersionAsync(settings.ProfileVersionId, ct));
            Assert.Equal(settings.ProfileVersionId, profile.Id);
        }

        var database = new EncryptedDatabaseStore(directory.Paths, nativePath);
        await using (var reopened = await SqliteSessionStore.OpenAsync(database, AppVersion, createNew: false, ct))
        {
            var history = Assert.IsType<SessionSnapshot>(await reopened.ReadExistingSessionAsync(anchor.SessionId, ct));
            Assert.Equal(receipt.Write.TranscriptVersion, history.CommitVersion);
            Assert.Equal(shown.Select(entry => entry.Write.Event.Header), history.Entries.Select(entry => entry.Write.Event.Header));
            var mic = new SourceIdentity(anchor.SessionId, settings.Microphone, MicrophoneEpoch);
            var playback = new SourceIdentity(anchor.SessionId, settings.Playback, PlaybackEpoch);
            var finals = history.Entries.Select(entry => entry.Write.Event).OfType<FinalSegment>().ToArray();
            Assert.Equal(2, finals.Length);
            Assert.Equal("Synthetic microphone final", Assert.Single(finals, item => item.Header.Source == mic).Text);
            Assert.Equal("Synthetic playback final", Assert.Single(finals, item => item.Header.Source == playback).Text);
            var gap = Assert.Single(history.Entries.Select(entry => entry.Write.Event).OfType<TranscriptGap>());
            Assert.Equal(playback, gap.Header.Source);
            Assert.Equal(GapReason.QueueOverflow, gap.Reason);
            Assert.Equal(TimingCertainty.Exact, gap.Certainty);
            Assert.Equal(anchor.Origin.TimelineEpoch, gap.Interval.TimelineEpoch);
            Assert.Equal(FrameDuration, gap.Interval.DurationMicroseconds);
            Assert.Equal(receipt, await reopened.ReadFinalizationAsync(anchor.SessionId, ct));

            var registration = Assert.IsType<SessionRegistration>(await reopened.ReadSessionRegistrationAsync(anchor.SessionId, ct));
            Assert.Equal(anchor, registration.Anchor);
            Assert.Equal(settings.ProfileVersionId, registration.ProfileVersionId);
            Assert.Equal(settings.Language, registration.Language);
            Assert.Equal(settings.SpeechConfiguration, registration.SpeechConfiguration);
        }

        // Verify stored kinds and the single job directly. Setup uses only store APIs.
        using var connection = database.OpenExisting();
        using var read = connection.CreateCommand();
        read.Parameters.AddWithValue("$session", anchor.SessionId.Value.ToByteArray(bigEndian: true));
        read.CommandText = """
            SELECT source_id, stream_epoch, timeline_epoch_id, kind FROM audio_streams
            WHERE session_id = $session ORDER BY kind
            """;
        using (var streams = read.ExecuteReader())
        {
            AssertStream(settings.Microphone, MicrophoneEpoch, "mic");
            AssertStream(settings.Playback, PlaybackEpoch, "playback");
            Assert.False(streams.Read());

            void AssertStream(SourceId id, StreamEpoch epoch, string kind)
            {
                Assert.True(streams.Read());
                Assert.Equal(id.Value, new Guid(streams.GetFieldValue<byte[]>(0), bigEndian: true));
                Assert.Equal(epoch.Value, streams.GetInt64(1));
                Assert.Equal(anchor.Origin.TimelineEpoch.Value, new Guid(streams.GetFieldValue<byte[]>(2), bigEndian: true));
                Assert.Equal(kind, streams.GetString(3));
            }
        }
        read.CommandText = """
            SELECT sessions.state, completeness, background_jobs.id, kind, background_jobs.state
            FROM sessions JOIN background_jobs ON background_jobs.session_id = sessions.id
            WHERE sessions.id = $session
            """;
        using var job = read.ExecuteReader();
        Assert.True(job.Read());
        Assert.Equal("completed", job.GetString(0));
        Assert.Equal("complete", job.GetString(1));
        Assert.Equal(receipt.SummaryJobId, new Guid(job.GetFieldValue<byte[]>(2), bigEndian: true));
        Assert.Equal("summary", job.GetString(3));
        Assert.Equal("pending", job.GetString(4));
        Assert.False(job.Read());
    }

    private sealed class FixtureCaptureFactory(QpcSessionClock clock, DesktopMeetingSettings settings) : ITranscriptCaptureFactory
    {
        public QpcSessionClock Clock => clock;
        public FixtureCaptureRun[] Runs { get; private set; } = [];

        public Task<TranscriptCaptureBatch> OpenAsync(SessionId session, TranscriptUploadGate gate, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimelinePosition start = clock.GetPosition();
            var microphone = new SourceIdentity(session, settings.Microphone, MicrophoneEpoch);
            var playback = new SourceIdentity(session, settings.Playback, PlaybackEpoch);
            Runs = [new FixtureCaptureRun(microphone, start, gate), new FixtureCaptureRun(playback, start, gate)];
            return Task.FromResult(new TranscriptCaptureBatch(
                [new(Runs[0], Request(microphone)), new(Runs[1], Request(playback))], new FixtureSpeech(gate, settings.Playback)));

            TranscriptionRequest Request(SourceIdentity source) =>
                new(ContractVersion.Current, source, settings.Language, Format, settings.SpeechConfiguration, start);
        }
    }

    private sealed class FixtureCaptureRun(SourceIdentity source, TimelinePosition start, TranscriptUploadGate gate) : IAudioCaptureRun
    {
        private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CaptureStopReason? StopReason { get; private set; }
        public bool Disposed { get; private set; }
        public CaptureStatusEvent? TerminalStatus { get; private set; }

        public async IAsyncEnumerable<OwnedAudioFrame> ReadFramesAsync([EnumeratorCancellation] CancellationToken ct)
        {
            if (!gate.IsCapturing) yield break;
            var interval = new TimelineInterval(start, new TimelinePosition(start.TimelineEpoch,
                new SessionOffset(start.Offset.Value + FrameDuration)));
            var metadata = new AudioFrameMetadata(ContractVersion.Current, source, new FrameSequence(0), interval, Format,
                SampleCount, AudioFrameAttributes.Silence);
            var buffer = MemoryPool<byte>.Shared.Rent(metadata.PayloadByteCount);
            buffer.Memory.Span[..metadata.PayloadByteCount].Clear();
            yield return new OwnedAudioFrame(metadata, buffer, metadata.PayloadByteCount);
            await stopped.Task.WaitAsync(ct);
        }

        public async IAsyncEnumerable<CaptureStatusEvent> ReadStatusAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await stopped.Task.WaitAsync(ct);
            if (TerminalStatus is { } status) yield return status;
        }

        public Task StopAsync(CaptureStopReason reason, CancellationToken ct)
        {
            StopReason = reason;
            TerminalStatus = new CaptureStatusEvent(ContractVersion.Current, source, start,
                reason == CaptureStopReason.Pause ? CaptureState.Paused : CaptureState.Stopped);
            stopped.TrySetResult();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            stopped.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FixtureSpeech(TranscriptUploadGate gate, SourceId playbackId) : IStreamingTranscriber
    {
        public async IAsyncEnumerable<TranscriptEvent> TranscribeAsync(TranscriptionRequest request,
            IAsyncEnumerable<OwnedAudioFrame> frames, [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var frame in frames.WithCancellation(ct))
            {
                AudioFrameMetadata frameMetadata = frame.Metadata;
                using (frame)
                {
                    Assert.True(gate.TryBeginUpload(frameMetadata, out var admission));
                    Assert.IsType<TranscriptUploadAdmission>(admission).Confirm();
                }
                bool playback = request.Source.SourceId == playbackId;
                yield return new FinalSegment(Header(1), new SegmentId(Guid.NewGuid()), new SegmentRevision(1),
                    [frameMetadata.Interval], TimingCertainty.Exact,
                    playback ? "Synthetic playback final" : "Synthetic microphone final");
                if (playback)
                {
                    TimelinePosition gapStart = frameMetadata.Interval.End;
                    var gapEnd = new TimelinePosition(gapStart.TimelineEpoch, new SessionOffset(gapStart.Offset.Value + FrameDuration));
                    yield return new TranscriptGap(Header(2), new TimelineInterval(gapStart, gapEnd), GapReason.QueueOverflow,
                        TimingCertainty.Exact);
                }
            }

            TranscriptEventHeader Header(long sequence) =>
                new(ContractVersion.Current, request.Source, new EventId(Guid.NewGuid()), new EventSequence(sequence));
        }
    }

    private sealed class DisposableDataDirectory : IDisposable
    {
        private readonly DirectoryInfo sandbox = Directory.CreateTempSubdirectory("sidecue-desktop-meeting-");
        public SidecueDataPaths Paths { get; }

        public DisposableDataDirectory() => Paths = SidecueDataPaths.ForRoot(Path.Combine(sandbox.FullName, "store"));

        public void Dispose()
        {
            if (Directory.Exists(Paths.RootDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(Paths.RootDirectory)) File.Delete(file);
                Directory.Delete(Paths.RootDirectory);
            }
            sandbox.Delete();
        }
    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class SqlCipherFactAttribute : FactAttribute
    {
        public SqlCipherFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
            : base(sourceFilePath, sourceLineNumber)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(NativePathVariable)))
                Skip = $"Set {NativePathVariable} to the absolute path of the reviewed SQLCipher DLL.";
        }
    }
}
