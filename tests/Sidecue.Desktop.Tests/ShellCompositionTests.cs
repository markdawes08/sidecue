using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Sidecue.Desktop.ViewModels;
using Xunit;

namespace Sidecue.Desktop.Tests;

[Collection("Answer view WPF")]
public sealed class ShellCompositionTests
{
    [Fact]
    public Task ShellLoadsCompiledXamlAndResolvesItsViewModelBinding() => RunOnStaAsync(dispatcher =>
    {
        var window = new MainWindow();
        try
        {
            // An unshown Window is collapsed, so lay out its real content
            // directly and drain WPF's queued binding work on this STA.
            var content = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
            content.Measure(new Size(640, 480));
            content.Arrange(new Rect(0, 0, 640, 480));
            content.UpdateLayout();
            dispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);

            var viewModel = Assert.IsType<MainWindowViewModel>(window.DataContext);
            var status = Assert.IsType<TextBlock>(window.FindName("StatusText"));
            var binding = status.GetBindingExpression(TextBlock.TextProperty);
            Assert.NotNull(binding);
            binding.UpdateTarget();

            Assert.Equal(BindingStatus.Active, binding.Status);
            Assert.Same(viewModel, binding.DataItem);
            Assert.Equal(viewModel.Status, status.Text);
            Assert.True(status.ActualHeight > 0, "The status text must participate in the shell layout.");
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public async Task HostPropagatesCallbackFailureAfterDispatcherShutdown()
    {
        bool shutdownFinished = false;
        var expected = new InvalidOperationException("Synthetic callback failure");

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => RunOnStaAsync(dispatcher =>
        {
            dispatcher.ShutdownFinished += (_, _) => shutdownFinished = true;
            throw expected;
        }));

        Assert.Same(expected, actual);
        Assert.True(shutdownFinished);
    }

    private static async Task RunOnStaAsync(Action<Dispatcher> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Exception? failure = null;
            Dispatcher? dispatcher = null;
            try
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                action(dispatcher);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                try
                {
                    dispatcher?.InvokeShutdown();
                }
                catch (Exception exception)
                {
                    failure = failure is null ? exception : new AggregateException(failure, exception);
                }

                if (failure is null) completion.TrySetResult();
                else completion.TrySetException(failure);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }
}
