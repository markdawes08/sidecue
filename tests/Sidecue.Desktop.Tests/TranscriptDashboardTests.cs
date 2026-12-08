using System.Buffers;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;
using Sidecue.Desktop.ViewModels;
using Sidecue.Desktop.Views.Session;
using Xunit;

namespace Sidecue.Desktop.Tests;

[Collection("Answer view WPF")]
public sealed class TranscriptDashboardTests
{
    private static readonly SessionId Session = new(new Guid("11111111-1111-1111-1111-111111111111"));
    private static readonly TimelineEpochId Timeline = new(new Guid("22222222-2222-2222-2222-222222222222"));
    private static readonly SegmentId Segment = new(new Guid("33333333-3333-3333-3333-333333333333"));
    private static readonly AudioFormat Format = new(16_000, 1, AudioSampleRepresentation.Pcm16, AudioByteOrder.LittleEndian);
    private static readonly TimelineInterval Interval = new(Position(0), Position(100_000));

    [Fact]
    public Task SyntheticPipelineUpdatesBoundTranscriptOnTheDispatcher() =>
        OnDispatcherAsync(ExerciseAsync, TestContext.Current.CancellationToken);

    [Fact]
    public async Task CallbackFailureIsPropagatedAfterDispatcherShutdown()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Dispatcher? observedDispatcher = null;
        var expected = new InvalidOperationException("Synthetic dispatcher callback failure.");

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => OnDispatcherAsync(async (dispatcher, _) =>
        {
            observedDispatcher = dispatcher;
            await Task.Yield();
            throw expected;
        }, cancellationToken));

        Assert.Same(expected, actual);
        Assert.NotNull(observedDispatcher);
        Assert.True(observedDispatcher.HasShutdownFinished);
    }

    private static async Task OnDispatcherAsync(Func<Dispatcher, CancellationToken, Task> test,
        CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Dispatcher? dispatcher = null;
            Exception? failure = null;
            bool callbackCompleted = false;
            void RecordFailure(Exception error) => failure = failure is null
                ? error : new AggregateException("The WPF test failed during execution or dispatcher shutdown.", failure, error);
            try
            {
                Dispatcher activeDispatcher = Dispatcher.CurrentDispatcher;
                dispatcher = activeDispatcher;
                activeDispatcher.BeginInvoke(async () =>
                {
                    try { await test(activeDispatcher, cancellationToken); }
                    catch (Exception error) { RecordFailure(error); }
                    finally
                    {
                        callbackCompleted = true;
                        try { activeDispatcher.BeginInvokeShutdown(DispatcherPriority.ApplicationIdle); }
                        catch (Exception error)
                        {
                            RecordFailure(error);
                            try { activeDispatcher.InvokeShutdown(); }
                            catch (Exception shutdownError) { RecordFailure(shutdownError); }
                        }
                    }
                });
                Dispatcher.Run();
            }
            catch (Exception error) { RecordFailure(error); }
            finally
            {
                try
                {
                    if (dispatcher is not null && !dispatcher.HasShutdownFinished)
                        dispatcher.InvokeShutdown();
                }
                catch (Exception error) { RecordFailure(error); }

                if (failure is OperationCanceledException cancelled)
                    completion.TrySetCanceled(cancelled.CancellationToken);
                else if (failure is not null) completion.TrySetException(failure);
                else if (!callbackCompleted)
                    completion.TrySetException(new InvalidOperationException("The WPF test dispatcher stopped before the test completed."));
                else completion.TrySetResult();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
    }

    private static async Task ExerciseAsync(Dispatcher dispatcher, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        CancellationToken ct = deadline.Token;
        SourceIdentity microphone = Source(1);
        SourceIdentity playback = Source(2);
        var viewModel = new TranscriptDashboardViewModel(dispatcher, Session, Timeline,
            new Dictionary<SourceId, CaptureSourceKind>
            {
                [microphone.SourceId] = CaptureSourceKind.Microphone,
                [playback.SourceId] = CaptureSourceKind.RemotePlayback
            });
        var view = new TranscriptView { DataContext = viewModel };
        var list = Assert.IsAssignableFrom<ItemsControl>(view.FindName("TranscriptList"));
        bool wrongThread = false;
        ((INotifyCollectionChanged)viewModel.Rows).CollectionChanged += (_, _) =>
        {
            if (!dispatcher.CheckAccess()) { wrongThread = true; }
        };

        var transcriber = new SyntheticTranscriber(dispatcher, microphone, playback);
        var store = new SyntheticStore(dispatcher);
        var micCapture = new SyntheticCapture(dispatcher, microphone);
        var playbackCapture = new SyntheticCapture(dispatcher, playback);
        var pipeline = new TranscriptPipeline(store, transcriber, capacity: 8, projectionCapacity: 8);
        Task run = Task.Run(() => pipeline.RunAsync(
            [new(micCapture, Request(microphone)), new(playbackCapture, Request(playback))],
            viewModel.ApplyAsync, ct), ct);

        try
        {
            await transcriber.SendAsync(microphone, Partial(microphone, 1, "Microphone provisional"));
            await transcriber.SendAsync(playback, Partial(playback, 1, "Playback provisional"));
            await WaitUntilAsync(() => viewModel.Rows.Count == 2, ct);
            Assert.Contains(viewModel.Rows, row => row.SourceLabel == "Microphone" && row.Text == "Microphone provisional");
            Assert.Contains(viewModel.Rows, row => row.SourceLabel == "Remote audio" && row.Text == "Playback provisional");
            Assert.All(viewModel.Rows, row => Assert.Equal("Provisional", row.StateLabel));

            await transcriber.SendAsync(playback, new PartialSegmentRetraction(Header(playback, 2), Segment, new SegmentRevision(1)));
            await WaitUntilAsync(() => viewModel.Rows.Count == 1, ct);
            Assert.Equal("Microphone provisional", Assert.Single(viewModel.Rows).Text);
            await viewModel.ApplyAsync(new TranscriptPipelineUpdate(TranscriptPipelineUpdateKind.Partial,
                Partial(playback, 1, "Stale playback provisional")), ct);
            Assert.Equal("Microphone provisional", Assert.Single(viewModel.Rows).Text);

            var nextEpoch = new SourceIdentity(Session, microphone.SourceId, new StreamEpoch(1));
            PartialSegment nextEpochPartial = Partial(nextEpoch, 7, "Microphone next epoch provisional");
            await viewModel.ApplyAsync(new TranscriptPipelineUpdate(TranscriptPipelineUpdateKind.Partial, nextEpochPartial), ct);
            Assert.Equal(2, viewModel.Rows.Count);
            await viewModel.ApplyAsync(new TranscriptPipelineUpdate(TranscriptPipelineUpdateKind.Retraction,
                new PartialSegmentRetraction(Header(nextEpoch, 8), Segment, new SegmentRevision(1))), ct);
            await viewModel.ApplyAsync(new TranscriptPipelineUpdate(TranscriptPipelineUpdateKind.Partial, nextEpochPartial), ct);
            Assert.Equal("Microphone provisional", Assert.Single(viewModel.Rows).Text);

            FinalSegment micFinal = Final(microphone, 3, "Microphone final");
            await transcriber.SendAsync(microphone, micFinal);
            await store.FirstWriteEntered.Task.WaitAsync(ct);
            var beforeReceipt = Assert.Single(viewModel.Rows);
            Assert.NotEqual("Saved", beforeReceipt.StateLabel);
            Assert.NotEqual("Committed", beforeReceipt.StateLabel);
            Assert.Empty(store.Entries);

            store.AllowWrites.TrySetResult();
            await WaitUntilAsync(() => viewModel.Rows.Any(row => row.Text == "Microphone final"), ct);
            Assert.Equal("Saved", Assert.Single(viewModel.Rows).StateLabel);
            var amendment = new FinalAmendment(Header(microphone, 4), Segment, new SegmentRevision(3),
                micFinal.Revision, [Interval], TimingCertainty.Exact, "Microphone amended");
            await transcriber.SendAsync(microphone, amendment);
            await WaitUntilAsync(() => viewModel.Rows.Any(row => row.Text == "Microphone amended"), ct);
            await transcriber.SendAsync(microphone, micFinal);
            await transcriber.SendAsync(playback, Final(playback, 5, "Playback final"));
            await transcriber.SendAsync(microphone, Final(nextEpoch, 3, "Microphone new epoch"));
            var gap = new TranscriptGap(Header(playback, 6), Interval, GapReason.TransportDisconnected, TimingCertainty.Unknown);
            await transcriber.SendAsync(playback, gap);
            transcriber.Complete();
            await run.WaitAsync(ct);

            Assert.False(wrongThread, "Bound transcript rows must change on their dispatcher.");
            Assert.Equal(4, viewModel.Rows.Count);
            var mic = Assert.Single(viewModel.Rows, row => row.SourceLabel == "Microphone" && row.Text == "Microphone amended");
            Assert.Equal("Microphone amended", mic.Text);
            Assert.Equal("Saved", mic.StateLabel);
            Assert.False(mic.IsGap);
            Assert.Contains(viewModel.Rows, row => row.SourceLabel == "Microphone" && row.Text == "Microphone new epoch" && row.StateLabel == "Saved");
            var remote = Assert.Single(viewModel.Rows, row => row.SourceLabel == "Remote audio" && !row.IsGap);
            Assert.Equal("Playback final", remote.Text);
            Assert.Equal("Saved", remote.StateLabel);
            var gapRow = Assert.Single(viewModel.Rows, row => row.IsGap);
            Assert.Equal("Remote audio", gapRow.SourceLabel);
            Assert.Equal(5, store.Entries.Count);
            Assert.True(micCapture.Disposed);
            Assert.True(playbackCapture.Disposed);
            Assert.Equal(1, micCapture.FramesDisposed);
            Assert.Equal(1, playbackCapture.FramesDisposed);

            view.Measure(new Size(720, 480));
            view.Arrange(new Rect(0, 0, 720, 480));
            view.UpdateLayout();
            await dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle, ct);
            Assert.Equal(4, list.Items.Count);
            Assert.True(VirtualizingPanel.GetIsVirtualizing(list));
            var text = Descendants(view).OfType<TextBlock>().Select(block => block.Text).ToArray();
            Assert.Contains("Microphone", text);
            Assert.Contains("Remote audio", text);
            Assert.Contains("Microphone amended", text);
            Assert.Contains("Microphone new epoch", text);
            Assert.Contains("Playback final", text);
            Assert.Contains(text, item => item.Contains("gap", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            transcriber.Complete();
            deadline.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None); }
            catch (OperationCanceledException) { }
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (DependencyObject descendant in Descendants(child)) { yield return descendant; }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition()) { await Task.Delay(10, ct); }
    }

    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
    private static SourceIdentity Source(int value) => new(Session,
        new SourceId(new Guid(value, 0, 0, new byte[8])), new StreamEpoch(0));
    private static TranscriptEventHeader Header(SourceIdentity source, int value) =>
        new(ContractVersion.Current, source, new EventId(new Guid(value, 0, 0, new byte[8])), new EventSequence(value));
    private static PartialSegment Partial(SourceIdentity source, int value, string text) =>
        new(Header(source, value), Segment, new SegmentRevision(1), Interval, text);
    private static FinalSegment Final(SourceIdentity source, int value, string text) =>
        new(Header(source, value), Segment, new SegmentRevision(2), [Interval], TimingCertainty.Exact, text);
    private static TranscriptionRequest Request(SourceIdentity source) =>
        new(ContractVersion.Current, source, "en", Format, new ProviderConfigurationReference("test", "test"), Position(0));

    private sealed class SyntheticStore(Dispatcher dispatcher) : ISessionStore
    {
        private readonly Dictionary<(SourceIdentity, EventId), CommitReceipt> receipts = [];
        public TaskCompletionSource FirstWriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowWrites { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<CommittedTranscriptEntry> Entries { get; } = [];

        public async Task<CommitReceipt> CommitTranscriptAsync(TranscriptWrite write, CancellationToken ct)
        {
            Assert.False(dispatcher.CheckAccess(), "The dispatcher must not perform storage work.");
            FirstWriteEntered.TrySetResult();
            await AllowWrites.Task.WaitAsync(ct);
            TranscriptEventHeader header = write.Event.Header;
            var key = (header.Source, header.EventId);
            if (receipts.TryGetValue(key, out CommitReceipt? previous))
            {
                return new CommitReceipt(ContractVersion.Current, header.Source, header.EventId,
                    previous.CommitVersion, TranscriptCommitDisposition.NoOp);
            }
            var version = new TranscriptCommitVersion(Entries.Count + 1);
            var receipt = new CommitReceipt(ContractVersion.Current, header.Source, header.EventId,
                version, TranscriptCommitDisposition.Applied);
            receipts.Add(key, receipt);
            Entries.Add(new CommittedTranscriptEntry(version, write));
            return receipt;
        }

        public Task<SessionSnapshot> ReadSessionAsync(SessionId session, CancellationToken ct)
        {
            CheckReadAccess(ct);
            return Task.FromResult(Snapshot(session));
        }

        public Task<SessionSnapshot?> ReadExistingSessionAsync(SessionId session, CancellationToken ct)
        {
            CheckReadAccess(ct);
            return Task.FromResult<SessionSnapshot?>(session == Session ? Snapshot(session) : null);
        }

        public Task<FinalizedSegmentLookup> LookupFinalizedSegmentAsync(SourceIdentity source, SegmentId segmentId, CancellationToken ct)
        {
            CheckReadAccess(ct);
            var session = Entries.Where(entry => entry.Write.Event.Header.Source.SessionId == source.SessionId).ToArray();
            bool finalized = session.Any(entry => entry.Write.Event.Header.Source == source && entry.Write.Event switch
            {
                FinalSegment final => final.SegmentId == segmentId,
                FinalAmendment amendment => amendment.SegmentId == segmentId,
                _ => false
            });
            return Task.FromResult(new FinalizedSegmentLookup(ContractVersion.Current, source, segmentId, finalized,
                new TranscriptCommitVersion(session.Length)));
        }

        private void CheckReadAccess(CancellationToken ct)
        {
            Assert.False(dispatcher.CheckAccess(), "The dispatcher must not perform storage work.");
            ct.ThrowIfCancellationRequested();
        }

        private SessionSnapshot Snapshot(SessionId session) =>
            new(ContractVersion.Current, session, new TranscriptCommitVersion(Entries.Count), Entries);
    }

    private sealed class SyntheticTranscriber(Dispatcher dispatcher, params SourceIdentity[] sources) : IStreamingTranscriber
    {
        private readonly Dictionary<SourceIdentity, Channel<TranscriptEvent>> scripts =
            sources.ToDictionary(source => source, _ => Channel.CreateUnbounded<TranscriptEvent>());

        public ValueTask SendAsync(SourceIdentity source, TranscriptEvent item) => scripts[source].Writer.WriteAsync(item);
        public void Complete() { foreach (var script in scripts.Values) { script.Writer.TryComplete(); } }

        public async IAsyncEnumerable<TranscriptEvent> TranscribeAsync(TranscriptionRequest request,
            IAsyncEnumerable<OwnedAudioFrame> frames, [EnumeratorCancellation] CancellationToken ct)
        {
            Assert.False(dispatcher.CheckAccess(), "The dispatcher must not run transcription.");
            await foreach (var frame in frames.WithCancellation(ct))
            {
                Assert.False(dispatcher.CheckAccess(), "The dispatcher must not consume audio.");
                using (frame) { Assert.Equal(request.Source, frame.Metadata.Source); }
            }
            await foreach (var item in scripts[request.Source].Reader.ReadAllAsync(ct))
            {
                Assert.False(dispatcher.CheckAccess(), "The dispatcher must not run transcription.");
                yield return item;
            }
        }
    }

    private sealed class SyntheticCapture(Dispatcher dispatcher, SourceIdentity source) : IAudioCaptureRun
    {
        private int framesDisposed;
        public int FramesDisposed => Volatile.Read(ref framesDisposed);
        public bool Disposed { get; private set; }
        public CaptureStatusEvent? TerminalStatus => null;

        public async IAsyncEnumerable<OwnedAudioFrame> ReadFramesAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            Assert.False(dispatcher.CheckAccess(), "The dispatcher must not capture audio.");
            ct.ThrowIfCancellationRequested();
            var metadata = new AudioFrameMetadata(ContractVersion.Current, source, new FrameSequence(0), Interval, Format, 1_600);
            yield return new OwnedAudioFrame(metadata, new FrameOwner(metadata.PayloadByteCount, () => Interlocked.Increment(ref framesDisposed)), metadata.PayloadByteCount);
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

    private sealed class FrameOwner(int size, Action onDispose) : IMemoryOwner<byte>
    {
        private byte[]? buffer = new byte[size];
        public Memory<byte> Memory => buffer ?? throw new ObjectDisposedException(nameof(FrameOwner));
        public void Dispose() { if (Interlocked.Exchange(ref buffer, null) is not null) { onDispose(); } }
    }
}
