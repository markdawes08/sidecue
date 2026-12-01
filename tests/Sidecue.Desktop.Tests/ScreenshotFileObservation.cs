using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Sidecue.Infrastructure.Security;

namespace Sidecue.Desktop.Tests;

internal sealed class ScreenshotFileObservation : IDisposable
{
    private const uint DirectoryNames = 0x02;
    private const uint FileChanges = 0x01 | DirectoryNames | 0x08 | 0x10; // Names, size and last write.
    private readonly List<(ChangeHandle Handle, string Failure)> _locations = [];

    internal bool DataRootExisted { get; private set; }

    internal static ScreenshotFileObservation Start(string expectedTempPath)
    {
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!Path.IsPathFullyQualified(expectedTempPath) ||
            !string.Equals(temp, Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedTempPath)),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The capture process is not using the fixture's temporary directory.");
        }

        CheckShortLivedWrite(temp);
        var observation = new ScreenshotFileObservation();
        try
        {
            string data = SidecueDataPaths.ForCurrentUser().RootDirectory;
            // Arm the parent before checking existence. A transient creation or rename invalidates the run,
            // even if the data root is absent again at the end. No sibling names are collected.
            observation.Watch(Path.GetDirectoryName(data)!, false, DirectoryNames,
                "A directory entry changed under LocalApplicationData. Data-root coverage is inconclusive.");
            try
            {
                observation.Watch(data, true, FileChanges, "The Sidecue data directory changed during observation.");
                observation.DataRootExisted = true;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
            {
                // FILE_NOT_FOUND or PATH_NOT_FOUND. Access errors must fail the run.
            }
            observation.Watch(temp, true, FileChanges, "The capture process's temporary directory changed during observation.");
            observation.AssertUnchanged();
            return observation;
        }
        catch
        {
            observation.Dispose();
            throw;
        }
    }

    private static void CheckShortLivedWrite(string temp)
    {
        using ChangeHandle control = Open(temp, true, FileChanges);
        string file = Path.Combine(temp, $"sidecue-observation-{Guid.NewGuid():N}.tmp");
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
        {
            stream.WriteByte(1);
        }
        if (File.Exists(file) || !Changed(control, 1000))
        {
            throw new InvalidOperationException("The short-lived file control did not confirm directory-change detection.");
        }
    }

    private void Watch(string path, bool subtree, uint filter, string failure) =>
        _locations.Add((Open(path, subtree, filter), failure));

    internal void AssertUnchanged()
    {
        ObjectDisposedException.ThrowIf(_locations.Count == 0, this);
        foreach (var (handle, failure) in _locations)
        {
            if (Changed(handle, 0)) { throw new InvalidOperationException(failure); }
        }
    }

    public void Dispose()
    {
        foreach (var (handle, _) in _locations) { handle.Dispose(); }
        _locations.Clear();
    }

    private static ChangeHandle Open(string path, bool subtree, uint filter)
    {
        var handle = FindFirstChangeNotificationW(path, subtree, filter);
        if (!handle.IsInvalid) { return handle; }
        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error);
    }

    // The first matching change stays signaled until the handle is rearmed or closed.
    private static bool Changed(ChangeHandle handle, uint timeout) => WaitForSingleObject(handle, timeout) switch
    {
        0 => true,      // WAIT_OBJECT_0
        258 => false,   // WAIT_TIMEOUT
        uint.MaxValue => throw new Win32Exception(Marshal.GetLastWin32Error()),
        _ => throw new InvalidOperationException("Unexpected directory notification wait result.")
    };

    private sealed class ChangeHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => FindCloseChangeNotification(handle);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ChangeHandle FindFirstChangeNotificationW(string path, bool subtree, uint filter);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(ChangeHandle handle, uint timeout);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool FindCloseChangeNotification(nint handle);
}
