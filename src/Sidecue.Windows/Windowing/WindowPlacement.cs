using System.Runtime.InteropServices;

namespace Sidecue.Windows.Windowing;

public static class WindowPlacement
{
    private const uint MonitorDefaultToNull = 0;
    private const uint MonitorDefaultToNearest = 2;

    /// <summary>Brings a wholly off-screen top-level window back to the nearest monitor's work area.</summary>
    public static WindowOperationResult RecoverIfOffScreen(nint window)
    {
        if (window == 0) { return new(false, 1400); } // ERROR_INVALID_WINDOW_HANDLE
        if (MonitorFromWindow(window, MonitorDefaultToNull) != 0) { return new(true, 0); }

        var nearest = MonitorFromWindow(window, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (nearest == 0 || GetMonitorInfoW(nearest, ref info) == 0)
        {
            // Neither monitor API documents an extended error.
            return new(false, 0);
        }

        // Anchoring the move grip to the work area also handles an oversized window.
        return SetPositionWithoutActivation(window, info.WorkArea.Left, info.WorkArea.Top, 0);
    }

    internal static WindowOperationResult SetPositionWithoutActivation(nint window, int x, int y, uint additionalFlags)
    {
        // NOSIZE | NOZORDER | NOACTIVATE | NOOWNERZORDER
        const uint placementFlags = 0x0001 | 0x0004 | 0x0010 | 0x0200;
        var succeeded = SetWindowPos(window, 0, x, y, 0, 0, placementFlags | additionalFlags) != 0;
        return new(succeeded, succeeded ? 0 : Marshal.GetLastWin32Error());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        internal int Left;
        internal int Top;
        internal int Right;
        internal int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        internal uint Size;
        internal NativeRect Bounds;
        internal NativeRect WorkArea;
        internal uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
