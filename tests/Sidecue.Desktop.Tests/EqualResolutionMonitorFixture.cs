using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Xunit;

namespace Sidecue.Desktop.Tests;

internal sealed class EqualResolutionMonitorFixture : IDisposable
{
    internal sealed record Target(string Label, nint Handle, int Left, int Top, int Width, int Height,
        Color LeftColor, Color RightColor);

    private readonly List<Window> _windows = [];
    internal IReadOnlyList<Target> Targets { get; }

    private EqualResolutionMonitorFixture(Target[] targets) => Targets = targets;

    internal static async Task<EqualResolutionMonitorFixture> OpenAsync(CancellationToken token)
    {
        SyntheticProbeDesktop.AssertActive();
        var fixture = new EqualResolutionMonitorFixture(FindPair());
        try
        {
            foreach (var target in fixture.Targets)
            {
                token.ThrowIfCancellationRequested();
                var window = CreateBackdrop(target);
                fixture._windows.Add(window);
                using var coordinates = new PhysicalCoordinates();
                window.Show();
                // Move the small window first, so WPF handles any DPI transition before the full-size placement.
                var hwnd = new WindowInteropHelper(window).Handle;
                Assert.True(SetWindowPos(hwnd, 0, target.Left + 8, target.Top + 8, 0, 0,
                    KeepZOrderAndFocus | 0x0001)); // SWP_NOSIZE
            }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            using (new PhysicalCoordinates())
            {
                for (int i = 0; i < fixture.Targets.Count; i++)
                {
                    var target = fixture.Targets[i];
                    var window = fixture._windows[i];
                    var hwnd = new WindowInteropHelper(window).Handle;
                    Assert.True(SetWindowPos(hwnd, 0, target.Left, target.Top, target.Width, target.Height,
                        KeepZOrderAndFocus));
                    window.UpdateLayout();
                }
            }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Marshal.ThrowExceptionForHR(DwmFlush());
            token.ThrowIfCancellationRequested();
            fixture.AssertReady();
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    internal void AssertReady()
    {
        SyntheticProbeDesktop.AssertActive();
        using var coordinates = new PhysicalCoordinates();
        for (int i = 0; i < Targets.Count; i++)
        {
            var target = Targets[i];
            nint hwnd = new WindowInteropHelper(_windows[i]).Handle;
            Assert.NotEqual(0, hwnd);
            Assert.Equal(target.Handle, MonitorFromWindow(hwnd, 0));
            Assert.True(GetWindowRect(hwnd, out var bounds));
            Assert.Equal(new PixelRect(target.Left, target.Top, target.Left + target.Width, target.Top + target.Height), bounds);
            int y = target.Top + target.Height / 2;
            Assert.Equal(hwnd, WindowFromPoint(new PixelPoint(target.Left + target.Width / 4, y)));
            Assert.Equal(hwnd, WindowFromPoint(new PixelPoint(target.Left + 3 * target.Width / 4, y)));
        }
    }

    private static Target[] FindPair()
    {
        using var coordinates = new PhysicalCoordinates();
        var monitors = new List<(nint Handle, PixelRect Bounds)>();
        Assert.True(EnumDisplayMonitors(0, 0, (nint handle, nint dc, ref PixelRect bounds, nint state) =>
        {
            monitors.Add((handle, bounds));
            return true;
        }, 0));

        // The primary monitor's physical origin is (0,0). A different equal-sized pair is also valid.
        var pair = monitors.OrderByDescending(m => m.Bounds.Left == 0 && m.Bounds.Top == 0)
            .GroupBy(m => (m.Bounds.Width, m.Bounds.Height))
            .FirstOrDefault(group => group.Count() >= 2)?.Take(2).ToArray()
            ?? throw new InvalidOperationException("Two active monitors with equal pixel dimensions are required.");
        Assert.NotEqual(pair[0].Handle, pair[1].Handle);
        var first = pair[0].Bounds;
        var second = pair[1].Bounds;
        return [
            new("A", pair[0].Handle, first.Left, first.Top, first.Width, first.Height, Colors.RoyalBlue, Colors.Goldenrod),
            new("B", pair[1].Handle, second.Left, second.Top, second.Width, second.Height, Colors.SeaGreen, Colors.MediumVioletRed),
        ];
    }

    private static Window CreateBackdrop(Target target)
    {
        var halves = new Grid();
        halves.ColumnDefinitions.Add(new ColumnDefinition());
        halves.ColumnDefinitions.Add(new ColumnDefinition());
        halves.Children.Add(new Border { Background = new SolidColorBrush(target.LeftColor) });
        var right = new Border { Background = new SolidColorBrush(target.RightColor) };
        Grid.SetColumn(right, 1);
        halves.Children.Add(right);
        return new Window
        {
            Title = "Sidecue synthetic monitor " + target.Label, Content = halves,
            Width = 32, Height = 32, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowActivated = false, ShowInTaskbar = false,
        };
    }

    public void Dispose()
    {
        foreach (var window in _windows) { window.Close(); }
        _windows.Clear();
    }

    // Scope native pixel operations to this STA. Never hold a changed thread context across an await.
    private readonly struct PhysicalCoordinates : IDisposable
    {
        private readonly nint _previous;
        public PhysicalCoordinates()
        {
            _previous = SetThreadDpiAwarenessContext(-4); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
            Assert.NotEqual(0, _previous);
        }
        public void Dispose() => SetThreadDpiAwarenessContext(_previous);
    }

    private const uint KeepZOrderAndFocus = 0x0004 | 0x0010 | 0x0200;

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PixelPoint(int X, int Y);

    private delegate bool MonitorCallback(nint monitor, nint dc, ref PixelRect bounds, nint state);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint state);
    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint WindowFromPoint(PixelPoint point);
    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetWindowRect(nint hwnd, out PixelRect rect);
    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("dwmapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DwmFlush();
}
