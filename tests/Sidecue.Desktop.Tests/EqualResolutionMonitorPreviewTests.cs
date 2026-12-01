using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sidecue.Desktop.Prototypes.ScreenCapture;
using Sidecue.Windows.ScreenCapture;
using Windows.Graphics.Capture;
using Xunit;

namespace Sidecue.Desktop.Tests;

public sealed class EqualResolutionMonitorPreviewTests(ITestOutputHelper output)
{
    [SyntheticMonitorProbeFact]
    public Task EachSelectedMonitorShowsItsOwnPreview() => ScreenshotNativeProbeTests.RunOnStaAsync(async (handle, token) =>
    {
        SyntheticProbeDesktop.AssertActive();
        var owner = Assert.IsType<Window>(HwndSource.FromHwnd(handle)?.RootVisual);
        owner.Hide();
        using var fixture = await EqualResolutionMonitorFixture.OpenAsync(token);
        Assert.Equal(2, fixture.Targets.Count);
        var first = fixture.Targets[0];
        var second = fixture.Targets[1];
        Assert.NotEqual(first.Handle, second.Handle);
        Assert.Equal((first.Width, first.Height), (second.Width, second.Height));
        Assert.NotEqual(first.LeftColor, second.LeftColor);
        Assert.NotEqual(first.RightColor, second.RightColor);

        foreach (var target in fixture.Targets)
        {
            Assert.Empty(owner.OwnedWindows.OfType<ScreenshotPreviewWindow>());
            fixture.AssertReady();
            Marshal.ThrowExceptionForHR(ScreenshotNativeProbeTests.TryCreateItemForMonitor(target.Handle, out var item));
            Assert.NotNull(item);
            Assert.Equal((target.Width, target.Height), (item.Size.Width, item.Size.Height));

            OwnedScreenshotFrame? previewedFrame = null;
            var flow = new ScreenshotCaptureFlow(
                (_, ct) => WindowsScreenshotCapture.CaptureSelectedAsync(
                    _ => Task.FromResult<GraphicsCaptureItem?>(item), WindowsGraphicsCaptureFrame.CaptureAsync, ct),
                (previewOwner, frame, ct) =>
                {
                    SyntheticProbeDesktop.AssertActive();
                    previewedFrame = frame;
                    previewOwner.Show();
                    return ScreenshotPreviewWindow.ShowAsync(previewOwner, frame, cancellationToken: ct);
                });

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromSeconds(8));
            SyntheticProbeDesktop.AssertActive();
            Task<bool> request = flow.PickAndPreviewAsync(owner, attempt.Token);
            ScreenshotPreviewWindow? preview = null;
            try
            {
                while ((preview = owner.OwnedWindows.OfType<ScreenshotPreviewWindow>().SingleOrDefault(p => p.IsVisible)) is null)
                {
                    if (request.IsCompleted)
                    {
                        await request;
                        Assert.Fail("The selected monitor did not reach the preview.");
                    }
                    await Task.Delay(30, attempt.Token);
                }

                var image = Assert.IsType<Image>(preview.FindName("PreviewImage"));
                var bitmap = Assert.IsAssignableFrom<BitmapSource>(image.Source);
                Assert.Equal((target.Width, target.Height), (bitmap.PixelWidth, bitmap.PixelHeight));
                Assert.Equal(PixelFormats.Bgra32, bitmap.Format);
                int left = bitmap.PixelWidth / 4, right = 3 * bitmap.PixelWidth / 4;
                ScreenshotApprovalProbeTests.AssertMarker(bitmap, left, target.LeftColor);
                ScreenshotApprovalProbeTests.AssertMarker(bitmap, right, target.RightColor);

                var cancel = Assert.IsType<Button>(preview.FindName("CancelButton"));
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(await request.WaitAsync(attempt.Token));
                Assert.False(preview.IsVisible);
                Assert.Null(image.Source);
                Assert.NotNull(previewedFrame);
                Assert.Throws<ObjectDisposedException>(() => previewedFrame.Pixels);
                Assert.Empty(owner.OwnedWindows.OfType<ScreenshotPreviewWindow>());
                output.WriteLine("{0} at ({1},{2}) previewed {3}x{4}. Samples ({5},{6}) and ({7},{6}) matched {8} and {9}. Cancel cleared the preview and released the frame.",
                    target.Label, target.Left, target.Top, bitmap.PixelWidth, bitmap.PixelHeight, left, bitmap.PixelHeight / 2,
                    right, target.LeftColor, target.RightColor);
            }
            finally
            {
                await attempt.CancelAsync();
                if (preview?.IsVisible == true) preview.Close();
                try { await request.WaitAsync(token); }
                finally { owner.Hide(); }
            }
        }
    });
}
