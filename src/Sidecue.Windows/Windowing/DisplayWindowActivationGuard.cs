using System.Runtime.InteropServices;

namespace Sidecue.Windows.Windowing;

/// <summary>Vetoes activation of display-only HWNDs on their owning UI thread.</summary>
public static class DisplayWindowActivationGuard
{
    private const int WhCbt = 5;
    private const int HcbtActivate = 5;
    private const int ErrorInvalidHookHandle = 1404;
    private static readonly HookProc Callback = OnWindowEvent;

    [ThreadStatic] private static HashSet<nint>? s_windows;
    [ThreadStatic] private static nint s_hook;

    public static WindowOperationResult Protect(nint window)
    {
        uint thread = GetCurrentThreadId();
        if (window == 0 || GetWindowThreadProcessId(window, 0) != thread)
        {
            return new(false, 1400); // Not a valid HWND on the calling thread.
        }

        s_windows ??= [];
        if (s_windows.Count == 0)
        {
            // Retry any earlier unhook failure before registering another callback.
            var release = RemoveHook();
            if (!release.Succeeded) { return release; }
            s_hook = SetWindowsHookExW(WhCbt, Callback, 0, thread);
            if (s_hook == 0) { return new(false, Marshal.GetLastWin32Error()); }
        }

        s_windows.Add(window);
        return new(true, 0);
    }

    /// <summary>Call on interactive entry or before the display HWND finishes destruction.</summary>
    public static void Release(nint window)
    {
        if (s_windows?.Remove(window) == true && s_windows.Count == 0)
        {
            _ = RemoveHook();
        }
    }

    private static WindowOperationResult RemoveHook()
    {
        if (s_hook != 0 && !UnhookWindowsHookEx(s_hook))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != ErrorInvalidHookHandle) { return new(false, error); }
        }
        s_hook = 0;
        return new(true, 0);
    }

    private static nint OnWindowEvent(int code, nint window, nint data)
    {
        if (code == HcbtActivate && s_windows?.Contains(window) == true) { return 1; }
        return CallNextHookEx(0, code, window, data);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint HookProc(int code, nint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint SetWindowsHookExW(int hookType, HookProc callback, nint module, uint thread);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetWindowThreadProcessId(nint window, nint processId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetCurrentThreadId();
}
