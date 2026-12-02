using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Sidecue.Desktop.Prototypes.ScreenCapture;
using Xunit;

namespace Sidecue.Desktop.Tests;

public sealed class ScreenshotApprovalProbeTests(ITestOutputHelper output)
{
    [ScreenshotApprovalProbeFact]
    public Task HonorsScreenshotDecisionsInTheShell() =>
        ScreenshotNativeProbeTests.RunOnStaAsync(async (host, token) =>
        {
            // The STA helper supplies a temporary owner. Only the external fixture is a selection candidate for this test.
            Assert.IsType<Window>(HwndSource.FromHwnd(host)?.RootVisual).Hide();
            string target = Assert.IsType<string>(ScreenshotApprovalProbeFactAttribute.Target);
            nint targetHandle = FindWindowW(null, target);
            Assert.NotEqual(0, targetHandle);
            Assert.True(GetClientRect(targetHandle, out var targetSize));

            var shell = new MainWindow { Title = "Sidecue test " + target[ScreenshotApprovalProbeFactAttribute.Prefix.Length..] };
            string? temp = Environment.GetEnvironmentVariable("SIDECUE_APPROVAL_PROBE_TEMP");
            using var files = temp is null ? null : ScreenshotFileObservation.Start(temp);
            bool cancelPicker = Environment.GetEnvironmentVariable("SIDECUE_APPROVAL_PROBE_PICKER_CANCEL") == "1";
            try
            {
                shell.Show();
                if (cancelPicker)
                {
                    Assert.NotNull(files);
                    await CancelBeforeSelectionAsync(shell, token);
                }
                else
                {
                    await ExerciseDecisionAsync(shell, target, targetSize, include: false, token);
                }
                files?.AssertUnchanged();
                await ExerciseDecisionAsync(shell, target, targetSize, include: true, token);
                if (cancelPicker) output.WriteLine("Picker cancellation and retry passed.");
            }
            finally
            {
                foreach (var preview in shell.OwnedWindows.OfType<ScreenshotPreviewWindow>().ToArray()) preview.Close();
                shell.Close();
            }
            if (files is not null)
            {
                files.AssertUnchanged();
                output.WriteLine("Transient write control detected. Sidecue data root initially present: {0}. " +
                    "File observation passed through shell close.", files.DataRootExisted);
            }
        });

    private async Task CancelBeforeSelectionAsync(MainWindow shell, CancellationToken token)
    {
        shell.Activate();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var choose = Assert.IsType<Button>(shell.FindName("CaptureScreenshotButton"));
        var status = Assert.IsType<TextBlock>(shell.FindName("ScreenshotStatusText"));
        Assert.True(choose.IsEnabled);
        await ClickShellButtonAsync(shell, choose, token);
        Assert.Equal("Choose a window or display.", status.Text);
        await WindowsPickerFixture.CancelAsync(shell.Title, token);

        // An unexpected modal preview would keep the capture button disabled until a decision.
        while (!choose.IsEnabled)
        {
            Assert.Empty(shell.OwnedWindows.OfType<ScreenshotPreviewWindow>());
            await Task.Delay(30, token);
        }
        Assert.Empty(shell.OwnedWindows.OfType<ScreenshotPreviewWindow>());
        Assert.Equal("Screenshot canceled.", status.Text);
        output.WriteLine("Picker Cancel returned the shell to ready without a preview.");
    }

    private async Task ExerciseDecisionAsync(MainWindow shell, string target, NativeRect size, bool include,
        CancellationToken token)
    {
        shell.Activate();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var choose = Assert.IsType<Button>(shell.FindName("CaptureScreenshotButton"));
        var status = Assert.IsType<TextBlock>(shell.FindName("ScreenshotStatusText"));
        Assert.True(choose.IsEnabled);
        string ownerTitle = shell.Title;
        using var selecting = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task select = WindowsPickerFixture.SelectWindowAsync(ownerTitle, target, selecting.Token);
        try
        {
            await ClickShellButtonAsync(shell, choose, token);
            try { await select.WaitAsync(token); }
            catch (Exception)
            {
                output.WriteLine("Picker stage: shell status {0}, capture button enabled {1}.", status.Text, choose.IsEnabled);
                throw;
            }
        }
        finally { await selecting.CancelAsync(); }

        ScreenshotPreviewWindow? preview;
        while ((preview = shell.OwnedWindows.OfType<ScreenshotPreviewWindow>().SingleOrDefault(window => window.IsVisible)) is null)
        {
            Assert.False(choose.IsEnabled, $"The screenshot operation finished before its preview opened. {status.Text}");
            await Task.Delay(50, token);
        }

        var image = Assert.IsType<Image>(preview.FindName("PreviewImage"));
        var bitmap = Assert.IsAssignableFrom<BitmapSource>(image.Source);
        Assert.Equal((size.Right - size.Left, size.Bottom - size.Top), (bitmap.PixelWidth, bitmap.PixelHeight));
        Assert.Equal(PixelFormats.Bgra32, bitmap.Format);
        AssertMarker(bitmap, bitmap.PixelWidth / 4, Colors.RoyalBlue);
        AssertMarker(bitmap, 3 * bitmap.PixelWidth / 4, Colors.Goldenrod);
        var decision = Assert.IsType<Button>(preview.FindName(include ? "IncludeButton" : "CancelButton"));
        Assert.True(decision.IsEnabled);
        decision.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (!choose.IsEnabled) await Task.Delay(50, token);

        Assert.Equal(include ? "Screenshot included in the preview test." : "Screenshot canceled.", status.Text);
        Assert.False(preview.IsVisible);
        Assert.Null(image.Source);
        Assert.Empty(shell.OwnedWindows.OfType<ScreenshotPreviewWindow>());
        output.WriteLine("{0} preview {1}x{2}. Both landmarks matched. Preview released, capture ready. {3}",
            include ? "Include" : "Cancel", bitmap.PixelWidth, bitmap.PixelHeight, status.Text);
    }

    internal static void AssertMarker(BitmapSource bitmap, int x, Color expected)
    {
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, bitmap.PixelHeight / 2, 1, 1), pixel, 4, 0);
        Assert.InRange(Math.Abs(pixel[0] - expected.B), 0, 12);
        Assert.InRange(Math.Abs(pixel[1] - expected.G), 0, 12);
        Assert.InRange(Math.Abs(pixel[2] - expected.R), 0, 12);
    }

    private static async Task ClickShellButtonAsync(Window shell, Button button, CancellationToken token)
    {
        // A real input click foregrounds the owner before Windows opens its modal picker.
        shell.Topmost = true;
        try
        {
            button.BringIntoView();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Point center = button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2));
            var click = new NativePoint((int)center.X, (int)center.Y);
            nint shellHandle = new WindowInteropHelper(shell).Handle;
            Assert.Equal(shellHandle, WindowFromPoint(click));
            Assert.True(GetCursorPos(out var original));
            MoveCursor(click);
            NativePoint? pressedAt = null;
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(GetCursorPos(out var at));
                Assert.Equal(shellHandle, WindowFromPoint(at));
                var position = button.PointFromScreen(new Point(at.X, at.Y));
                Assert.True(button.InputHitTest(position) is not null, "The pointer missed the capture button.");
                pressedAt = at;
                var inputs = new[] { new MouseInput { Flags = 2 }, new MouseInput { Flags = 4 } };
                Assert.Equal(2u, SendInput(2, inputs, Marshal.SizeOf<MouseInput>()));
                while (button.IsEnabled) await Task.Delay(30, token);
            }
            finally
            {
                if (GetCursorPos(out var current) && current == pressedAt) MoveCursor(original);
            }
        }
        finally { shell.Topmost = false; }
    }

    private static void MoveCursor(NativePoint point)
    {
        const int virtualLeft = 76, virtualTop = 77, virtualWidth = 78, virtualHeight = 79;
        // Absolute input addresses the entire virtual desktop in 65,536 steps per axis.
        // Aim at the middle of the physical pixel, including monitors left of the primary.
        static int Normalize(int coordinate, int origin, int extent) =>
            checked((int)(((long)(coordinate - origin) * 65536 + 32768) / extent));
        var move = new MouseInput
        {
            X = Normalize(point.X, GetSystemMetrics(virtualLeft), GetSystemMetrics(virtualWidth)),
            Y = Normalize(point.Y, GetSystemMetrics(virtualTop), GetSystemMetrics(virtualHeight)),
            Flags = 0x8000 | 0x4000 | 0x0001 // ABSOLUTE | VIRTUALDESK | MOVE
        };
        uint sent = SendInput(1, [move], Marshal.SizeOf<MouseInput>());
        Assert.True(sent == 1, $"Windows did not accept pointer movement (error {Marshal.GetLastWin32Error()}).");
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X, int Y);

    // INPUT_MOUSE in the x64 desktop test host.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct MouseInput
    {
        [FieldOffset(8)] public int X;
        [FieldOffset(12)] public int Y;
        [FieldOffset(20)] public uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint SendInput(uint count, [In] MouseInput[] inputs, int size);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativeRect(int Left, int Top, int Right, int Bottom);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint FindWindowW(string? className, string title);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetClientRect(nint window, out NativeRect rect);

}

public sealed class ScreenshotApprovalProbeFactAttribute : FactAttribute
{
    internal const string Prefix = "SidecueApproval-";
    internal static string? Target
    {
        get
        {
            var title = Environment.GetEnvironmentVariable("SIDECUE_APPROVAL_PROBE_TARGET");
            return title is not null && title.StartsWith(Prefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(title.AsSpan(Prefix.Length), "N", out _) ? title : null;
        }
    }

    public ScreenshotApprovalProbeFactAttribute([CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1) : base(sourceFilePath, sourceLineNumber)
    {
        if (Target is null) Skip = "Run the SC-005H synthetic screenshot approval fixture.";
    }
}
