using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Sidecue.Windows.Windowing;

namespace Sidecue.Desktop.Prototypes.Overlay;

/// <summary>Applies the same HWND policy to the overlay and every prototype auxiliary surface.</summary>
internal sealed class OverlaySurfacePolicy(
    Window window, IWindowCaptureExclusion exclusion, IWindowActivationPolicy activation) : IDisposable
{
    private HwndSource? _source;
    private nint _handle;
    private DispatcherOperation? _placementCheck;
    private bool _interactive;

    static OverlaySurfacePolicy()
    {
        // WPF sends ToolTipOpening directly to the element that owns the tooltip.
        // Class handlers cover template children and content added after Show.
        ToolTipEventHandler handler = OnToolTipOpening;
        EventManager.RegisterClassHandler(typeof(UIElement), ToolTipService.ToolTipOpeningEvent, handler);
        EventManager.RegisterClassHandler(typeof(ContentElement), ToolTipService.ToolTipOpeningEvent, handler);
    }

    internal CaptureExclusionResult Initialize()
    {
        _handle = new WindowInteropHelper(window).Handle;
        _source = HwndSource.FromHwnd(_handle);
        _source?.AddHook(WindowMessage);
        window.ContextMenuOpening += OnContextMenuOpening;
        // A new WPF Window always reapplies affinity, even if Windows recycles a handle.
        return exclusion.Apply(_handle);
    }

    internal WindowOperationResult SetInteractive(bool interactive)
    {
        // The message guard remains non-activating if the native operation fails.
        _interactive = false;
        var guard = DisplayWindowActivationGuard.Protect(_handle);
        if (!guard.Succeeded) { return guard; }
        var result = activation.Apply(_handle, interactive);
        if (result.Succeeded && interactive)
        {
            DisplayWindowActivationGuard.Release(_handle);
            _interactive = true;
        }
        return result;
    }

    internal void Show()
    {
        window.Show();
        RecoverPlacement();
    }

    private void RecoverPlacement()
    {
        if (!window.IsVisible || _source is null) { return; }
        var result = WindowPlacement.RecoverIfOffScreen(_source.Handle);
        if (!result.Succeeded)
        {
            Trace.TraceWarning("Could not recover overlay placement (native error {0}, zero if unavailable).", result.Win32Error);
        }
    }

    public void Dispose()
    {
        _placementCheck?.Abort();
        _placementCheck = null;
        _source?.RemoveHook(WindowMessage);
        _source = null;
        DisplayWindowActivationGuard.Release(_handle);
        _handle = 0;
        window.ContextMenuOpening -= OnContextMenuOpening;
        GC.SuppressFinalize(this);
    }

    // ContextMenuOpening bubbles from descendants to this window.
    private static void OnContextMenuOpening(object sender, ContextMenuEventArgs e) => e.Handled = true;

    private static void OnToolTipOpening(object sender, ToolTipEventArgs e)
    {
        if (Window.GetWindow((DependencyObject)sender) is OverlayWindow or OverlayDetailsWindow)
        {
            e.Handled = true;
        }
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int DisplayChange = 0x007E;
        const int NonClientDestroy = 0x0082;
        const int MouseActivate = 0x0021;
        const int NoActivate = 3;
        const int SystemCommand = 0x0112;
        const int MouseMenu = 0xF090;
        const int KeyMenu = 0xF100;
        if (message == NonClientDestroy)
        {
            DisplayWindowActivationGuard.Release(hwnd);
            _handle = 0;
        }
        if (message == DisplayChange && window.IsVisible && _placementCheck is null)
        {
            // Let WPF process the layout change before reading the final HWND bounds.
            _placementCheck = window.Dispatcher.InvokeAsync(() =>
            {
                _placementCheck = null;
                RecoverPlacement();
            }, DispatcherPriority.Loaded);
        }
        // WPF retains WS_SYSMENU even with WindowStyle=None. Its native menu
        // would be another HWND without our affinity policy, so suppress it.
        if (message == SystemCommand && ((long)wParam & 0xFFF0) is MouseMenu or KeyMenu)
        {
            handled = true;
            return 0;
        }
        if (message == MouseActivate && !_interactive)
        {
            handled = true;
            return NoActivate;
        }
        return 0;
    }
}
