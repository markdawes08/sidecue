using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Sidecue.Desktop.Prototypes.Overlay;
using Sidecue.Windows.Windowing;
using Xunit;

namespace Sidecue.Desktop.Tests;

public sealed partial class OverlayLifecycleTests
{
    private const string PlacementProbeRequirement = "Set SIDECUE_RUN_OVERLAY_PLACEMENT_PROBE=1 on an interactive desktop.";
    public static bool PlacementProbeEnabled => Environment.GetEnvironmentVariable("SIDECUE_RUN_OVERLAY_PLACEMENT_PROBE") == "1";

    [Fact(Skip = PlacementProbeRequirement, SkipUnless = nameof(PlacementProbeEnabled))]
    public Task OffscreenPlacementRecoversWhenShowingHiddenOverlay() => CheckPlacementAsync(
        host => host.Show(),
        (host, window, display) =>
        {
            host.Hide();
            NotifyDisplayChange(window, display);
            Assert.False(window.IsVisible);
            Assert.Equal(0, MonitorFromWindow(new WindowInteropHelper(window).Handle, 0));
            Assert.Same(window, host.Show());
        });

    [Fact(Skip = PlacementProbeRequirement, SkipUnless = nameof(PlacementProbeEnabled))]
    public Task OffscreenPlacementRecoversVisibleDetailsOnDisplayChange() => CheckPlacementAsync(
        host => host.ShowDetails(),
        (_, window, display) => NotifyDisplayChange(window, display));

    private static Task CheckPlacementAsync(Func<OverlayHost, Window> show,
        Action<OverlayHost, Window, PixelRect> recover) => RunOnStaAsync(() =>
    {
        var owner = CreateOwner();
        using var host = new OverlayHost(owner, new WindowCaptureExclusion());
        try
        {
            owner.Show();
            Window window = show(host);
            DrainDispatcher();
            nint handle = new WindowInteropHelper(window).Handle;
            var affinity = Win32WindowAffinityApi.ReadDisplayAffinity(handle);
            Assert.True(affinity.Succeeded);
            Assert.Equal(WindowCaptureExclusion.ExcludeFromCapture, affinity.Affinity);
            Assert.False(window.IsActive);
            int activations = 0;
            window.Activated += (_, _) => activations++;

            window.Left = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth + 1000;
            DrainDispatcher();
            PixelRect offscreen = ReadWindowBounds(handle);
            Assert.Equal(0, MonitorFromWindow(handle, 0)); // MONITOR_DEFAULTTONULL
            nint nearest = MonitorFromWindow(handle, 2); // MONITOR_DEFAULTTONEAREST
            Assert.NotEqual(0, nearest);
            var display = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            Assert.NotEqual(0, GetMonitorInfoW(nearest, ref display));

            recover(host, window, display.Bounds);
            DrainDispatcher();
            PixelRect recovered = ReadWindowBounds(handle);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Off-screen {offscreen}; nearest work area {display.Work}; after recovery {recovered}.");
            Assert.Equal(nearest, MonitorFromWindow(handle, 0));
            Assert.Equal((offscreen.Width, offscreen.Height), (recovered.Width, recovered.Height));
            Assert.InRange(recovered.Left, display.Work.Left, Math.Max(display.Work.Left, display.Work.Right - recovered.Width));
            Assert.InRange(recovered.Top, display.Work.Top, Math.Max(display.Work.Top, display.Work.Bottom - recovered.Height));
            Assert.True(window.IsVisible);
            Assert.Equal(handle, new WindowInteropHelper(window).Handle);
            Assert.Equal(OverlayMode.Display, Assert.IsType<OverlayViewModel>(window.DataContext).Mode);
            Assert.Equal(affinity, Win32WindowAffinityApi.ReadDisplayAffinity(handle));

            // An already visible user placement survives the same notification.
            window.Left += recovered.Left == display.Work.Left ? 8 : -8;
            DrainDispatcher();
            PixelRect placed = ReadWindowBounds(handle);
            Assert.NotEqual(recovered, placed);
            NotifyDisplayChange(window, display.Bounds);
            Assert.Equal(placed, ReadWindowBounds(handle));
            Assert.Equal(0, activations);
        }
        finally { owner.Close(); }
    });

    private static void NotifyDisplayChange(Window window, PixelRect display)
    {
        const uint displayChange = 0x007E;
        int dimensions = (display.Height << 16) | (display.Width & 0xffff);
        SendMessageW(new WindowInteropHelper(window).Handle, displayChange, 32, dimensions);
        DrainDispatcher();
    }

    private static PixelRect ReadWindowBounds(nint handle)
    {
        Assert.NotEqual(0, GetWindowRect(handle, out var bounds));
        return bounds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        internal int Size;
        internal PixelRect Bounds;
        internal PixelRect Work;
        internal uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetWindowRect(nint window, out PixelRect bounds);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);
}
