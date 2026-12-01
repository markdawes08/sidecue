using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

// Native measurements for the external probe. All coordinates are physical pixels.
public static class MixedDpiWindows
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;
        public int Width { get { return Right - Left; } }
        public int Height { get { return Bottom - Top; } }
        public override string ToString() { return string.Format("[{0},{1}..{2},{3}]", Left, Top, Right, Bottom); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Bounds, Work; public uint Flags; }
    public class Display { public IntPtr Handle; public Rect Work; public uint Dpi; public bool Primary; }

    private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, ref Rect rect, IntPtr data);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y,
        int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string className, string title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    public static Display[] Displays()
    {
        var displays = new List<Display>();
        MonitorCallback collect = delegate(IntPtr monitor, IntPtr dc, ref Rect rect, IntPtr data) {
            var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (!GetMonitorInfoW(monitor, ref info)) return false;
            displays.Add(new Display { Handle = monitor, Work = info.Work, Primary = (info.Flags & 1) != 0 });
            return true;
        };
        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, collect, IntPtr.Zero))
            throw new InvalidOperationException("Could not enumerate monitor work areas.");

        foreach (var display in displays)
        {
            // An independent, invisible PMv2 HWND supplies the expected DPI on this monitor.
            IntPtr probe = CreateWindowExW(0x08000000, "STATIC", null, 0x80000000,
                display.Work.Left + 10, display.Work.Top + 10, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (probe == IntPtr.Zero) throw new Win32Exception();
            try { display.Dpi = GetDpiForWindow(probe); }
            finally { DestroyWindow(probe); }
            if (display.Dpi == 0) throw new InvalidOperationException("The reference window has no DPI.");
        }
        return displays.ToArray();
    }

    public static IntPtr VisibleWindow(int processId, string title)
    {
        IntPtr hwnd = IntPtr.Zero;
        while ((hwnd = FindWindowExW(IntPtr.Zero, hwnd, null, title)) != IntPtr.Zero)
        {
            uint pid;
            if (GetWindowThreadProcessId(hwnd, out pid) != 0 && pid == processId && IsWindowVisible(hwnd)) return hwnd;
        }
        return IntPtr.Zero;
    }

    public static Rect Bounds(IntPtr hwnd)
    {
        Rect rect;
        if (!GetWindowRect(hwnd, out rect)) throw new Win32Exception();
        return rect;
    }

    public static uint Affinity(IntPtr hwnd)
    {
        uint affinity;
        if (!GetWindowDisplayAffinity(hwnd, out affinity)) throw new Win32Exception();
        return affinity;
    }

    public static void Move(IntPtr hwnd, int x, int y)
    {
        // NOSIZE | NOZORDER | NOACTIVATE | NOOWNERZORDER
        if (!SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, 0x0215)) throw new Win32Exception();
    }
}
