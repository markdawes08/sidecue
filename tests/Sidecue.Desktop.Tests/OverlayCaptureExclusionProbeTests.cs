using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Sidecue.Desktop.Prototypes.Overlay;
using Sidecue.Windows.ScreenCapture;
using Sidecue.Windows.Windowing;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Xunit;

namespace Sidecue.Desktop.Tests;

public sealed class OverlayCaptureExclusionProbeTests(ITestOutputHelper output)
{
    [ScreenshotNativeProbeFact]
    public Task DirectWindowCaptureOfProtectedOverlay() => ProbeSurfaceAsync(details: false);

    [ScreenshotNativeProbeFact]
    public Task DirectWindowCaptureOfProtectedDetails() => ProbeSurfaceAsync(details: true);

    [ScreenshotNativeProbeFact]
    public Task DirectWindowCaptureOfRecreatedOverlay() => ProbeSurfaceAsync(details: false, recreate: true);

    [ScreenshotNativeProbeFact]
    public Task DirectWindowCaptureOfRecreatedDetails() => ProbeSurfaceAsync(details: true, recreate: true);

    private Task ProbeSurfaceAsync(bool details, bool recreate = false) => ScreenshotNativeProbeTests.RunOnStaAsync(async (owner, token) =>
    {
        var ownerWindow = Assert.IsAssignableFrom<Window>(HwndSource.FromHwnd(owner)?.RootVisual);
        var native = new Win32WindowAffinityApi();
        var exclusion = new WindowCaptureExclusion(native);
        using var host = new OverlayHost(ownerWindow, exclusion);
        Func<Window> show = details ? host.ShowDetails : host.Show;
        Window window = show();
        if (recreate)
        {
            Window original = window;
            nint oldHandle = new WindowInteropHelper(original).Handle;
            var oldSource = Assert.IsType<HwndSource>(PresentationSource.FromVisual(original));
            Assert.True(original.IsVisible);
            AssertAffinity(oldHandle, WindowCaptureExclusion.ExcludeFromCapture);
            Assert.True(native.SetDisplayAffinity(oldHandle, 0).Succeeded);
            AssertAffinity(oldHandle, 0);

            host.Close();
            Assert.True(oldSource.IsDisposed);
            Assert.Null(host.CurrentWindow);
            Assert.Null(host.DetailsWindow);
            window = show();
            Assert.NotSame(original, window);
            output.WriteLine("Original source disposed at affinity 0. Replacement HWND value reused: {0}.",
                new WindowInteropHelper(window).Handle == oldHandle);
        }
        nint handle = new WindowInteropHelper(window).Handle;
        Assert.True(window.IsVisible);
        AssertAffinity(handle, WindowCaptureExclusion.ExcludeFromCapture);

        // Only the background changes. The test-owned production HWND and all its controls
        // remain present in every phase. The empty left/right margins expose both landmarks.
        var landmarks = new LinearGradientBrush { EndPoint = new Point(1, 0) };
        landmarks.GradientStops.Add(new GradientStop(Colors.RoyalBlue, 0.5));
        landmarks.GradientStops.Add(new GradientStop(Colors.Goldenrod, 0.5));
        window.Background = landmarks;
        window.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        Observation? before = null;
        if (!recreate)
        {
            Assert.True(native.SetDisplayAffinity(handle, 0).Succeeded);
            AssertAffinity(handle, 0);
            before = await CaptureAsync(handle, "control before", token);
            Assert.Equal(Contents.BothLandmarks, before.Pixels);
            Assert.Equal(CaptureExclusionStatus.ApiAccepted, exclusion.Apply(handle).Status);
        }
        // Exercise the replacement's startup affinity before the probe changes it.
        AssertAffinity(handle, WindowCaptureExclusion.ExcludeFromCapture);
        var protectedResult = await CaptureAsync(handle, "protected", token);

        if (protectedResult.Failure == ScreenshotCaptureFailure.TimedOut)
        {
            await ObserveAffinityChangeAsync(window, handle, native, token);
        }

        Assert.True(native.SetDisplayAffinity(handle, 0).Succeeded);
        AssertAffinity(handle, 0);
        var after = await CaptureAsync(handle, "control after", token);
        Assert.Equal(Contents.BothLandmarks, after.Pixels);
        if (before is not null) { Assert.Equal(before, after); }

        // The timeout alone is inconclusive. This path also required a verified
        // frame after releasing exclusion in the still-running native session.
        if (protectedResult.Failure == ScreenshotCaptureFailure.TimedOut) { return; }
        if (protectedResult.Pixels == Contents.Black)
        {
            Assert.Equal((after.Width, after.Height), (protectedResult.Width, protectedResult.Height));
            return;
        }

        // These results identify a refusal of the same target verified by the positive control.
        // Other COM errors, timeouts and frame acquisition failures remain inconclusive.
        const int accessDenied = unchecked((int)0x80070005);
        const int invalidArgument = unchecked((int)0x80070057);
        Assert.True(protectedResult.ItemHResult is accessDenied or invalidArgument,
            $"Protected observation: {protectedResult}. A visible landmark exposes content. Other nonblack pixels or an unrelated failure are inconclusive.");
    });

    private async Task ObserveAffinityChangeAsync(Window window, nint handle, Win32WindowAffinityApi native,
        CancellationToken token)
    {
        Marshal.ThrowExceptionForHR(ScreenshotNativeProbeTests.TryCreateItemForWindow(handle, out var item));
        Assert.NotNull(item);
        var size = item.Size;
        using var device = WindowsCaptureDevice.Create();
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, size);
        using var session = pool.CreateCaptureSession(item);
        var first = new TaskCompletionSource<WindowAffinityReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrame(Direct3D11CaptureFramePool sender, object args) =>
            first.TrySetResult(Win32WindowAffinityApi.ReadDisplayAffinity(handle));

        pool.FrameArrived += OnFrame;
        var original = window.Background;
        try
        {
            session.StartCapture();
            window.Background = Brushes.MediumSeaGreen;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Marshal.ThrowExceptionForHR(DwmFlush());
            await Task.WhenAny(first.Task, Task.Delay(TimeSpan.FromSeconds(2), token));
            token.ThrowIfCancellationRequested();
            Assert.False(first.Task.IsCompleted, "A frame event arrived during the protected repaint.");
            output.WriteLine("Live session: no FrameArrived during the two-second protected repaint.");

            Assert.True(native.SetDisplayAffinity(handle, 0).Succeeded);
            AssertAffinity(handle, 0);
            window.Background = original;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            WindowAffinityReadResult observed = await first.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.True(observed.Succeeded);
            Assert.Equal(0u, observed.Affinity);
            using var frame = pool.TryGetNextFrame();
            Assert.NotNull(frame);
            Assert.Equal((size.Width, size.Height), (frame.ContentSize.Width, frame.ContentSize.Height));
            output.WriteLine("Live session: first FrameArrived at affinity 0, frame {0}x{1}.",
                frame.ContentSize.Width, frame.ContentSize.Height);
        }
        finally
        {
            pool.FrameArrived -= OnFrame;
            window.Background = original;
        }
    }

    private async Task<Observation> CaptureAsync(nint handle, string phase, CancellationToken token)
    {
        int hresult = ScreenshotNativeProbeTests.TryCreateItemForWindow(handle, out GraphicsCaptureItem? item);
        output.WriteLine("{0}: CreateForWindow HRESULT 0x{1:X8}", phase, hresult);
        if (hresult < 0) { return new(hresult); }
        Assert.NotNull(item);
        try
        {
            using var frame = await WindowsGraphicsCaptureFrame.CaptureAsync(item, token);
            Contents contents = Classify(frame);
            output.WriteLine("{0}: frame {1}x{2}, {3}", phase, frame.Width, frame.Height, contents);
            return new(hresult, frame.Width, frame.Height, contents);
        }
        catch (ScreenshotCaptureException ex)
        {
            // The product adapter exposes a typed reason and does not retain the native HRESULT here.
            output.WriteLine("{0}: frame acquisition returned {1}", phase, ex.Reason);
            return new(hresult, Failure: ex.Reason);
        }
    }

    private static Contents Classify(OwnedScreenshotFrame frame)
    {
        ReadOnlySpan<byte> pixels = frame.Pixels.Span;
        int row = frame.Stride * (frame.Height / 2);
        int inset = Math.Max(1, frame.Width / 32);
        bool left = Matches(pixels[(row + inset * 4)..], Colors.RoyalBlue);
        bool right = Matches(pixels[(row + (frame.Width - 1 - inset) * 4)..], Colors.Goldenrod);
        if (left && right) { return Contents.BothLandmarks; }
        if (left || right) { return Contents.OneLandmark; }
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            // Inspect all RGB bytes regardless of alpha. Never persist the frame.
            if ((pixels[offset] | pixels[offset + 1] | pixels[offset + 2]) != 0) { return Contents.OtherPixels; }
        }
        return Contents.Black;
    }

    private static bool Matches(ReadOnlySpan<byte> pixel, Color color) =>
        Math.Abs(pixel[0] - color.B) <= 12 && Math.Abs(pixel[1] - color.G) <= 12 && Math.Abs(pixel[2] - color.R) <= 12;

    private static void AssertAffinity(nint handle, uint expected)
    {
        Marshal.ThrowExceptionForHR(DwmFlush());
        WindowAffinityReadResult read = Win32WindowAffinityApi.ReadDisplayAffinity(handle);
        Assert.True(read.Succeeded, read.Win32Error.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(expected, read.Affinity);
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DwmFlush();

    private enum Contents { BothLandmarks, OneLandmark, Black, OtherPixels }

    private sealed record Observation(int ItemHResult, int Width = 0, int Height = 0,
        Contents? Pixels = null, ScreenshotCaptureFailure? Failure = null);
}
