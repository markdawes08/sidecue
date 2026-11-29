using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Sidecue.Desktop.Prototypes.Overlay;
using Sidecue.Windows.ScreenCapture;
using Sidecue.Windows.Windowing;
using Windows.Graphics.Capture;
using Xunit;

namespace Sidecue.Desktop.Tests;

public sealed class OverlayMonitorCaptureProbeTests(ITestOutputHelper output)
{
    [SyntheticMonitorProbeFact]
    public Task WholeMonitorCaptureOfOverlayAndDetails() => ScreenshotNativeProbeTests.RunOnStaAsync(async (handle, token) =>
    {
        SyntheticProbeDesktop.AssertActive();
        var backdrop = Assert.IsType<Window>(HwndSource.FromHwnd(handle)?.RootVisual);
        backdrop.Content = null;
        backdrop.Background = Brushes.DarkGreen;
        backdrop.Left = 0;
        backdrop.Top = 0;
        backdrop.Width = SystemParameters.PrimaryScreenWidth;
        backdrop.Height = SystemParameters.PrimaryScreenHeight;
        await PresentAsync(backdrop);

        nint monitor = MonitorFromWindow(handle, 0);
        Assert.NotEqual(0, monitor);
        int hr = ScreenshotNativeProbeTests.TryCreateItemForMonitor(monitor, out var item);
        output.WriteLine("CreateForMonitor HRESULT 0x{0:X8}", hr);
        Marshal.ThrowExceptionForHR(hr);
        Assert.NotNull(item);
        // On the primary monitor physical screen and frame coordinates share the origin.
        Rect fullScreen = Bounds(backdrop);
        Assert.Equal(new Point(0, 0), fullScreen.TopLeft);
        Assert.InRange(Math.Abs(fullScreen.Width - item.Size.Width), 0, 1);
        Assert.InRange(Math.Abs(fullScreen.Height - item.Size.Height), 0, 1);

        var native = new Win32WindowAffinityApi();
        using var host = new OverlayHost(backdrop, new WindowCaptureExclusion(native));
        var overlay = host.Show();
        var details = host.ShowDetails();
        await CheckPairAsync("Initial", backdrop, overlay, details, item, native, token);

        var oldOverlaySource = Assert.IsType<HwndSource>(PresentationSource.FromVisual(overlay));
        var oldDetailsSource = Assert.IsType<HwndSource>(PresentationSource.FromVisual(details));
        host.Close();
        Assert.True(oldOverlaySource.IsDisposed);
        Assert.True(oldDetailsSource.IsDisposed);
        var reopenedOverlay = host.Show();
        var reopenedDetails = host.ShowDetails();
        Assert.NotSame(overlay, reopenedOverlay);
        Assert.NotSame(details, reopenedDetails);
        await CheckPairAsync("Recreated", backdrop, reopenedOverlay, reopenedDetails, item, native, token);
    });

    private async Task CheckPairAsync(string lifetime, Window backdrop, Window overlay, Window details,
        GraphicsCaptureItem item, Win32WindowAffinityApi native, CancellationToken token)
    {
        // Keep the real controls. The left margin of each production surface exposes its background.
        overlay.Background = Brushes.RoyalBlue;
        details.Background = Brushes.Goldenrod;
        overlay.Left = 32;
        details.Left = backdrop.ActualWidth - details.ActualWidth - 32;
        overlay.Top = details.Top = 40;
        backdrop.Background = Brushes.DarkGreen;
        await PresentAsync(backdrop);
        Rect overlayBounds = Bounds(overlay), detailsBounds = Bounds(details);
        Assert.True(Bounds(backdrop).Contains(overlayBounds) && Bounds(backdrop).Contains(detailsBounds));
        Assert.False(overlayBounds.IntersectsWith(detailsBounds), "Both surfaces must have independent visible locations.");
        Point overlayMarker = overlay.PointToScreen(new Point(12, overlay.ActualHeight / 2));
        Point detailsMarker = details.PointToScreen(new Point(12, details.ActualHeight / 2));
        Point outside = backdrop.PointToScreen(new Point(16, backdrop.ActualHeight - 16));
        Assert.False(overlayBounds.Contains(outside) || detailsBounds.Contains(outside));

        nint overlayHandle = new WindowInteropHelper(overlay).Handle;
        nint detailsHandle = new WindowInteropHelper(details).Handle;
        AssertAffinity(overlayHandle, WindowCaptureExclusion.ExcludeFromCapture);
        AssertAffinity(detailsHandle, WindowCaptureExclusion.ExcludeFromCapture);
        SyntheticProbeDesktop.AssertActive();
        using (var frame = await WindowsGraphicsCaptureFrame.CaptureAsync(item, token))
        {
            SyntheticProbeDesktop.AssertActive();
            Assert.Equal((item.Size.Width, item.Size.Height), (frame.Width, frame.Height));
            Assert.True(Matches(frame, outside, Colors.DarkGreen), "The protected frame must show the synthetic backdrop.");
            Assert.True(Matches(frame, overlayMarker, Colors.DarkGreen) && Matches(frame, detailsMarker, Colors.DarkGreen),
                "The protected frame must show the backdrop at both window landmarks.");
            int overlayDifferences = CountInteriorDifferences(frame, overlayBounds, Colors.DarkGreen);
            int detailsDifferences = CountInteriorDifferences(frame, detailsBounds, Colors.DarkGreen);
            output.WriteLine("{0}: protected {1}x{2}; interior samples differing from backdrop: overlay {3}, details {4}.",
                lifetime, frame.Width, frame.Height, overlayDifferences, detailsDifferences);
            Assert.Equal((0, 0), (overlayDifferences, detailsDifferences));
        }

        Assert.True(native.SetDisplayAffinity(overlayHandle, 0).Succeeded);
        Assert.True(native.SetDisplayAffinity(detailsHandle, 0).Succeeded);
        // A second backdrop color detects a stale frame from the protected observation.
        backdrop.Background = Brushes.DarkRed;
        await PresentAsync(backdrop);
        AssertAffinity(overlayHandle, 0);
        AssertAffinity(detailsHandle, 0);
        SyntheticProbeDesktop.AssertActive();
        using (var frame = await WindowsGraphicsCaptureFrame.CaptureAsync(item, token))
        {
            SyntheticProbeDesktop.AssertActive();
            Assert.Equal((item.Size.Width, item.Size.Height), (frame.Width, frame.Height));
            bool outsideVisible = Matches(frame, outside, Colors.DarkRed);
            bool overlayVisible = Matches(frame, overlayMarker, Colors.RoyalBlue);
            bool detailsVisible = Matches(frame, detailsMarker, Colors.Goldenrod);
            output.WriteLine("{0}: exposed {1}x{2}; changed backdrop {3}, overlay landmark {4}, details landmark {5}.",
                lifetime, frame.Width, frame.Height, outsideVisible, overlayVisible, detailsVisible);
            Assert.True(outsideVisible && overlayVisible && detailsVisible, "All three positive-control landmarks must be visible.");
        }
    }

    private static async Task PresentAsync(Window window)
    {
        window.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Marshal.ThrowExceptionForHR(DwmFlush());
    }

    private static Rect Bounds(Window window) => new(window.PointToScreen(new Point()),
        window.PointToScreen(new Point(window.ActualWidth, window.ActualHeight)));

    private static void AssertAffinity(nint handle, uint expected)
    {
        var read = Win32WindowAffinityApi.ReadDisplayAffinity(handle);
        Assert.True(read.Succeeded);
        Assert.Equal(expected, read.Affinity);
    }

    private static int CountInteriorDifferences(OwnedScreenshotFrame frame, Rect bounds, Color expected)
    {
        int differences = 0;
        for (int y = (int)bounds.Top + 16; y < bounds.Bottom - 16; y += 16)
        {
            for (int x = (int)bounds.Left + 16; x < bounds.Right - 16; x += 16)
            {
                if (!Matches(frame, new Point(x, y), expected)) differences++;
            }
        }
        return differences;
    }

    private static bool Matches(OwnedScreenshotFrame frame, Point location, Color expected)
    {
        int offset = (int)location.Y * frame.Stride + (int)location.X * 4;
        ReadOnlySpan<byte> pixel = frame.Pixels.Span.Slice(offset, 3);
        return Math.Abs(pixel[0] - expected.B) <= 12 && Math.Abs(pixel[1] - expected.G) <= 12 &&
            Math.Abs(pixel[2] - expected.R) <= 12;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DwmFlush();
}
