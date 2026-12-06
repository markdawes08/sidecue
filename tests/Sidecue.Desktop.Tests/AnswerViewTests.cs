using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Sidecue.Application.Assistance;
using Sidecue.Core.Contracts;
using Sidecue.Desktop.ViewModels;
using Sidecue.Desktop.Views.Overlay;
using Xunit;

namespace Sidecue.Desktop.Tests;

[CollectionDefinition("Answer view WPF", DisableParallelization = true)]
public sealed class AnswerViewWpfTestGroup { }

[Collection("Answer view WPF")]
public sealed class AnswerViewTests
{
    private static readonly SessionId Session = new(new Guid("11111111-1111-1111-1111-111111111111"));

    [Fact]
    public Task SyntheticStatesAndFinishReasonsAreClearlyLabelled() => OnDispatcherAsync(async (dispatcher, ct) =>
    {
        var model = new AnswerViewModel(dispatcher, Session);
        var projection = new AnswerEventProjection();
        AnswerFence fence = Fence(1);
        Assert.Equal("No answer", model.StatusText);
        await ApplyAsync(projection.Activate(1, fence).Snapshot);
        Assert.Equal("Preparing answer", model.StatusText);
        await ApplyAsync(projection.Apply(new AnswerStarted(Header(fence, 0))).Snapshot);
        Assert.Equal("Generating answer", model.StatusText);
        await ApplyAsync(projection.Apply(new AnswerTextDelta(Header(fence, 1), "Synthetic partial")).Snapshot);
        Assert.Equal("Synthetic partial", model.AnswerText);
        Assert.Equal("Usage unknown", model.UsageText);
        await ApplyAsync(projection.Apply(new AnswerCancelled(Header(fence, 2))).Snapshot);
        Assert.Equal("Answer cancelled (partial)", model.StatusText);
        Assert.Equal("Synthetic partial", model.AnswerText);

        fence = Fence(2);
        await ApplyAsync(projection.Activate(2, fence).Snapshot);
        projection.Apply(new AnswerStarted(Header(fence, 0)));
        await ApplyAsync(projection.Apply(new AnswerFailed(Header(fence, 1), EventErrorCategory.ProviderUnavailable)).Snapshot);
        Assert.Equal("Answer failed", model.StatusText);
        Assert.Empty(model.AnswerText);

        foreach ((AnswerFinishReason reason, string label) in new[]
        {
            (AnswerFinishReason.Stop, "Answer complete"),
            (AnswerFinishReason.OutputLimit, "Answer incomplete (output limit)"),
            (AnswerFinishReason.ContentFiltered, "Answer filtered"),
            (AnswerFinishReason.Unknown, "Answer finish unknown")
        })
        {
            int id = (int)reason + 3;
            fence = Fence(id);
            projection.Activate(id, fence);
            projection.Apply(new AnswerStarted(Header(fence, 0)));
            await ApplyAsync(projection.Apply(new AnswerCompleted(Header(fence, 1), "Finished", [],
                "fixture", "fixture-model", new TokenUsage(12, 3), reason)).Snapshot);
            Assert.Equal(label, model.StatusText);
            Assert.Equal("Finished", model.AnswerText);
            Assert.Equal("Input tokens: 12; output tokens: 3", model.UsageText);
        }

        fence = Fence(7);
        projection.Activate(7, fence);
        projection.Apply(new AnswerStarted(Header(fence, 0)));
        await ApplyAsync(projection.Apply(new AnswerCancelled(Header(fence, 1))).Snapshot);
        Assert.Equal("Answer cancelled", model.StatusText);
        Assert.Equal("Usage unknown", model.UsageText);
        async Task ApplyAsync(AnswerProjectionSnapshot snapshot) => await model.ApplyAsync(Session, snapshot, ct);
    });

    [Fact]
    public Task ProtocolFailureWinsAtEqualSequenceAndClearRejectsOlderSnapshots() => OnDispatcherAsync(async (dispatcher, ct) =>
    {
        var model = new AnswerViewModel(dispatcher, Session);
        var projection = new AnswerEventProjection();
        AnswerFence fence = Fence(1);
        projection.Activate(1, fence);
        projection.Apply(new AnswerStarted(Header(fence, 0)));
        var streaming = projection.Apply(new AnswerTextDelta(Header(fence, 1), "Partial")).Snapshot;
        await model.ApplyAsync(Session, streaming, ct);
        var failure = projection.Apply(new AnswerTextDelta(Header(fence, 1), "duplicate")).Snapshot;
        Assert.Equal(streaming.NextSequence, failure.NextSequence);
        Assert.Equal(AnswerProjectionState.Failed, failure.State);
        await model.ApplyAsync(Session, failure, ct);
        Assert.Equal("Answer failed (partial)", model.StatusText);
        Assert.Equal("Partial", model.AnswerText);
        await model.ApplyAsync(Session, streaming, ct);
        Assert.Equal("Answer failed (partial)", model.StatusText);

        var cleared = projection.Invalidate(2).Snapshot;
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await model.ApplyAsync(new SessionId(Guid.NewGuid()), cleared, ct));
        Assert.Equal("Answer failed (partial)", model.StatusText);
        await model.ApplyAsync(Session, projection.Snapshot, ct);
        Assert.Equal("No answer", model.StatusText);
        Assert.Empty(model.AnswerText);
        await model.ApplyAsync(Session, streaming, ct);
        Assert.Equal("No answer", model.StatusText);
        Assert.Empty(model.AnswerText);

        var foreign = new AnswerEventProjection();
        var foreignFence = new AnswerFence(new SessionId(Guid.NewGuid()), new ContextEpoch(0), new RequestId(Guid.NewGuid()));
        var foreignSnapshot = foreign.Activate(3, foreignFence).Snapshot;
        await Assert.ThrowsAsync<ArgumentException>(async () => await model.ApplyAsync(Session, foreignSnapshot, ct));
        Assert.Equal("No answer", model.StatusText);

        fence = Fence(2);
        var awaiting = projection.Activate(3, fence).Snapshot;
        await model.ApplyAsync(Session, awaiting, ct);
        Assert.Equal("Preparing answer", model.StatusText);
        var earlyFailure = projection.Apply(new AnswerTextDelta(Header(fence, 0), "bad order")).Snapshot;
        Assert.Equal(awaiting.NextSequence, earlyFailure.NextSequence);
        await model.ApplyAsync(Session, earlyFailure, ct);
        Assert.Equal("Answer failed", model.StatusText);
        await model.ApplyAsync(Session, awaiting, ct);
        Assert.Equal("Answer failed", model.StatusText);
    });

    [Fact]
    public Task BoundedTextAndScrollableAccessibleViewDoNotRequestFocus() => OnDispatcherAsync(async (dispatcher, ct) =>
    {
        var model = new AnswerViewModel(dispatcher, Session);
        var view = new AnswerView { DataContext = model };
        var body = Assert.IsType<TextBlock>(view.FindName("AnswerBody"));
        var status = Assert.IsType<TextBlock>(view.FindName("AnswerStatus"));
        var notice = Assert.IsType<TextBlock>(view.FindName("AnswerNotice"));
        var usage = Assert.IsType<TextBlock>(view.FindName("AnswerUsage"));
        var scroll = Assert.IsType<ScrollViewer>(view.FindName("AnswerScroll"));
        var paging = Assert.IsType<Grid>(view.FindName("AnswerPaging"));
        var previous = Assert.IsType<Button>(view.FindName("PreviousAnswerPage"));
        var next = Assert.IsType<Button>(view.FindName("NextAnswerPage"));
        Assert.Equal(TextWrapping.Wrap, body.TextWrapping);
        IInputElement? focusBefore = Keyboard.FocusedElement;

        var projection = new AnswerEventProjection();
        AnswerFence fence = Fence(1);
        projection.Activate(1, fence);
        projection.Apply(new AnswerStarted(Header(fence, 0)));
        string full = new string('x', 15_999) + "😀" + new string('y', 2_000);
        await model.ApplyAsync(Session, projection.Apply(new AnswerTextDelta(Header(fence, 1), full)).Snapshot, ct);
        Assert.True(model.AnswerText.Length <= 16_000);
        Assert.False(char.IsHighSurrogate(model.AnswerText[^1]));
        Assert.Equal("Page 1 of 2", model.DisplayNotice);
        Assert.Equal(focusBefore, Keyboard.FocusedElement);

        view.Measure(new Size(320, 180));
        view.Arrange(new Rect(0, 0, 320, 180));
        view.UpdateLayout();
        await dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle, ct);
        Assert.Equal(model.AnswerText, body.Text);
        Assert.Equal("Generating answer", status.Text);
        Assert.Equal(model.AnswerText, AutomationProperties.GetName(body));
        Assert.Contains(model.StatusText, AutomationProperties.GetName(status));
        Assert.Equal(model.DisplayNotice, AutomationProperties.GetName(notice));
        Assert.Equal(model.UsageText, AutomationProperties.GetName(usage));
        Assert.True(scroll.ScrollableHeight > 0);
        Assert.True(body.ActualWidth <= scroll.ViewportWidth + 1);
        Assert.Equal(Visibility.Visible, paging.Visibility);
        Assert.Equal("Previous answer page", AutomationProperties.GetName(previous));
        Assert.Equal("Next answer page", AutomationProperties.GetName(next));
        Assert.True(previous.Focusable);
        Assert.True(next.Focusable);
        Assert.Same(model.PreviousPageCommand, previous.Command);
        Assert.Same(model.NextPageCommand, next.Command);
        Assert.False(previous.IsEnabled);
        Assert.True(next.IsEnabled);
        next.Command.Execute(null);
        Assert.Equal("Page 2 of 2", model.DisplayNotice);
        Assert.True(previous.IsEnabled);
        Assert.False(next.IsEnabled);
        Assert.Equal(focusBefore, Keyboard.FocusedElement);
    });

    [Fact]
    public Task PagingReconstructsTheFullAnswerWithoutSplittingSurrogatePairs() => OnDispatcherAsync(async (dispatcher, ct) =>
    {
        var model = new AnswerViewModel(dispatcher, Session);
        var projection = new AnswerEventProjection();
        var fence = Fence(1);
        projection.Activate(1, fence);
        projection.Apply(new AnswerStarted(Header(fence, 0)));
        string full = new string('x', 15_999) + "\ud83d\ude00" + new string('y', 16_000) + "\ud83d\ude00" + new string('z', 42);
        await model.ApplyAsync(Session, projection.Apply(new AnswerTextDelta(Header(fence, 1), full)).Snapshot, ct);

        Assert.True(model.HasMultiplePages);
        Assert.Equal("Page 1 of 3", model.DisplayNotice);
        Assert.False(model.PreviousPageCommand.CanExecute(null));
        Assert.True(model.NextPageCommand.CanExecute(null));
        var pages = new List<string> { model.AnswerText };
        while (model.NextPageCommand.CanExecute(null))
        {
            model.NextPageCommand.Execute(null);
            pages.Add(model.AnswerText);
        }
        Assert.Equal(3, pages.Count);
        Assert.Equal(full, string.Concat(pages));
        Assert.All(pages, page =>
        {
            Assert.InRange(page.Length, 1, 16_000);
            Assert.False(char.IsLowSurrogate(page[0]));
            Assert.False(char.IsHighSurrogate(page[^1]));
        });
        Assert.Equal("Page 3 of 3", model.DisplayNotice);
        Assert.False(model.NextPageCommand.CanExecute(null));
        Assert.True(model.PreviousPageCommand.CanExecute(null));
        model.PreviousPageCommand.Execute(null);
        Assert.Equal("Page 2 of 3", model.DisplayNotice);
        Assert.Equal(pages[1], model.AnswerText);
    });

    [Fact]
    public Task PagingTracksStreamingAndResetsOnReplacementAndClear() => OnDispatcherAsync(async (dispatcher, ct) =>
    {
        var model = new AnswerViewModel(dispatcher, Session);
        var projection = new AnswerEventProjection();
        var first = Fence(1);
        projection.Activate(1, first);
        projection.Apply(new AnswerStarted(Header(first, 0)));
        var old = projection.Apply(new AnswerTextDelta(Header(first, 1), new string('a', 16_000) + new string('b', 8_000))).Snapshot;
        await model.ApplyAsync(Session, old, ct);
        model.NextPageCommand.Execute(null);
        Assert.Equal("Page 2 of 2", model.DisplayNotice);
        Assert.Equal(new string('b', 8_000), model.AnswerText);

        var streamed = projection.Apply(new AnswerTextDelta(Header(first, 2), new string('c', 2_000))).Snapshot;
        await model.ApplyAsync(Session, streamed, ct);
        Assert.Equal("Page 2 of 2", model.DisplayNotice);
        Assert.Equal(new string('b', 8_000) + new string('c', 2_000), model.AnswerText);
        await model.ApplyAsync(Session, old, ct);
        Assert.Equal(new string('b', 8_000) + new string('c', 2_000), model.AnswerText);

        var second = Fence(2);
        await model.ApplyAsync(Session, projection.Activate(2, second).Snapshot, ct);
        Assert.Empty(model.AnswerText);
        Assert.False(model.HasMultiplePages);
        Assert.False(model.PreviousPageCommand.CanExecute(null));
        Assert.False(model.NextPageCommand.CanExecute(null));
        await model.ApplyAsync(Session, streamed, ct);
        Assert.Empty(model.AnswerText);

        projection.Apply(new AnswerStarted(Header(second, 0)));
        var replacement = projection.Apply(new AnswerTextDelta(Header(second, 1), new string('d', 16_001))).Snapshot;
        await model.ApplyAsync(Session, replacement, ct);
        Assert.Equal("Page 1 of 2", model.DisplayNotice);
        model.NextPageCommand.Execute(null);
        Assert.Equal("d", model.AnswerText);
        await model.ApplyAsync(Session, projection.Invalidate(3).Snapshot, ct);
        Assert.Empty(model.AnswerText);
        Assert.False(model.HasMultiplePages);
        Assert.Equal(string.Empty, model.DisplayNotice);
        Assert.False(model.PreviousPageCommand.CanExecute(null));
        Assert.False(model.NextPageCommand.CanExecute(null));
        await model.ApplyAsync(Session, replacement, ct);
        Assert.Empty(model.AnswerText);
    });

    [Fact]
    public Task PendingDispatcherUpdateIsBoundedAndCancellationReleasesAdmission() => OnDispatcherAsync(async (dispatcher, ct) =>
    {
        var model = new AnswerViewModel(dispatcher, Session);
        var projection = new AnswerEventProjection();
        var snapshot = projection.Activate(1, Fence(1)).Snapshot;
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task producer = Task.Run(async () =>
        {
            await entered.Task.WaitAsync(ct);
            try
            {
                Task pending = model.ApplyAsync(Session, snapshot, cancellation.Token).AsTask();
                await Assert.ThrowsAsync<InvalidOperationException>(async () => await model.ApplyAsync(Session, snapshot, ct));
                cancellation.Cancel();
                release.Set();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
                await model.ApplyAsync(Session, snapshot, ct);
            }
            finally { release.Set(); }
        }, ct);

        entered.TrySetResult();
        release.Wait(ct); // Keep the dispatcher from processing the first update until the competing call is checked.
        await producer.WaitAsync(ct);
        Assert.Equal("Preparing answer", model.StatusText);
    });

    private static AnswerFence Fence(int request) =>
        new(Session, new ContextEpoch(0), new RequestId(new Guid(request, 0, 0, new byte[8])));
    private static AnswerEventHeader Header(AnswerFence fence, long sequence) =>
        new(ContractVersion.Current, fence, new AnswerSequence(sequence));

    private static async Task OnDispatcherAsync(Func<Dispatcher, CancellationToken, Task> test)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            Exception? failure = null;
            try
            {
                dispatcher.BeginInvoke(async () =>
                {
                    try { await test(dispatcher, ct); }
                    catch (Exception error) { failure = error; }
                    finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.ApplicationIdle); }
                });
                Dispatcher.Run();
            }
            catch (Exception error) { failure ??= error; }
            finally
            {
                if (failure is OperationCanceledException cancelled)
                    complete.TrySetCanceled(cancelled.CancellationToken);
                else if (failure is not null) complete.TrySetException(failure);
                else complete.TrySetResult();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await complete.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
    }
}
