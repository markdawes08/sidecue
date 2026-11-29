using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Sidecue.Desktop.Tests;

public sealed class SyntheticMonitorProbeFactAttribute : FactAttribute
{
    public SyntheticMonitorProbeFactAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1) : base(sourceFilePath, sourceLineNumber)
    {
        if (SyntheticProbeDesktop.ExpectedName is null)
            Skip = "Run the SC-002M isolated desktop launcher to exercise whole-monitor capture.";
    }
}

internal static class SyntheticProbeDesktop
{
    private const string Prefix = "SidecueMonitorProbe-";

    internal static string? ExpectedName
    {
        get
        {
            var name = Environment.GetEnvironmentVariable("SIDECUE_MONITOR_PROBE_DESKTOP");
            return name is not null && name.StartsWith(Prefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(name.AsSpan(Prefix.Length), "N", out _) ? name : null;
        }
    }

    internal static void AssertActive()
    {
        string expected = ExpectedName ?? throw new InvalidOperationException("The synthetic desktop was not specified.");
        Assert.Equal(expected, NameOf(GetThreadDesktop(GetCurrentThreadId())));
        const uint readObjects = 0x0001;
        nint active = OpenInputDesktop(0, false, readObjects);
        Assert.NotEqual(0, active);
        try { Assert.Equal(expected, NameOf(active)); }
        finally { CloseDesktop(active); }
    }

    private static string NameOf(nint desktop)
    {
        const int nameInformation = 2;
        var buffer = new char[128];
        Assert.True(GetUserObjectInformationW(desktop, nameInformation, buffer, buffer.Length * sizeof(char), out int size));
        return new string(buffer, 0, size / sizeof(char) - 1);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetThreadDesktop(uint threadId);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CloseDesktop(nint desktop);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetUserObjectInformationW(nint desktop, int index, [Out] char[] buffer, int size, out int needed);
}
