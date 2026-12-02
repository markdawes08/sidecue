using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Sidecue.Desktop.Tests;

internal static class WindowsPickerFixture
{
    internal static Task SelectWindowAsync(string ownerTitle, string targetTitle, CancellationToken token)
    {
        const string prefix = "SidecueApproval-";
        if (!targetTitle.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(targetTitle.AsSpan(prefix.Length), "N", out _))
            throw new ArgumentException("A unique synthetic target title is required.", nameof(targetTitle));

        return RunPickerAsync(ownerTitle, targetTitle, token);
    }

    internal static Task CancelAsync(string ownerTitle, CancellationToken token) =>
        RunPickerAsync(ownerTitle, null, token);

    private static async Task RunPickerAsync(string ownerTitle, string? targetTitle, CancellationToken token)
    {
        const string prefix = "Sidecue test ";
        if (!ownerTitle.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(ownerTitle.AsSpan(prefix.Length), "N", out _))
            throw new ArgumentException("A unique synthetic shell title is required.", nameof(ownerTitle));

        // UIA clients must stay off the thread hosting Sidecue's modal windows.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await Task.Run(() => ChooseAsync(ownerTitle, targetTitle, deadline.Token), deadline.Token)
            .ConfigureAwait(false);
    }

    private static async Task ChooseAsync(string ownerTitle, string? targetTitle, CancellationToken token)
    {
        nint handle = 0;
        bool selected = false, confirmed = false, expanded = false, cancelInvoked = false;
        bool sawCaptureCaption = false, sawOwnedWindow = false;
        nint owner = FindWindowW(null, ownerTitle);
        if (owner == 0) throw new InvalidOperationException("The fixture shell does not have its expected window title.");
        string controls = "picker not observed";
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (handle != 0 && !IsWindowVisible(handle))
                {
                    if (selected || cancelInvoked) return;
                    throw new InvalidOperationException("The fixture picker closed before the requested action.");
                }
                if (handle == 0)
                {
                    var observed = FindPicker(owner, ownerTitle);
                    handle = observed.Handle;
                    sawCaptureCaption |= observed.CaptureCaption;
                    sawOwnedWindow |= observed.OwnedWindow;
                }
                if (handle != 0 && !cancelInvoked && IsWindowVisible(handle))
                {
                    var picker = AutomationElement.FromHandle(handle);
                    if (targetTitle is null)
                    {
                        cancelInvoked = TryInvokeCancel(picker, token);
                        await Task.Delay(80, token).ConfigureAwait(false);
                        continue;
                    }
                    var items = picker.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>().ToArray();
                    // Only control types are retained. The picker can list private window titles.
                    controls = string.Join(", ", items.GroupBy(i => i.Current.ControlType.ProgrammaticName)
                        .Select(g => g.Key + "=" + g.Count().ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    controls += $"; fixture label present={items.Any(i => i.Current.Name.Contains(targetTitle, StringComparison.Ordinal))}";
                    var buttons = items.Where(i => i.Current.ControlType == ControlType.Button).ToArray();
                    controls += "; static actions=" + string.Join(", ", buttons
                        .Where(b => IsConfirmation(b.Current.Name) || b.Current.Name is "Allow" or "Cancel")
                        .Select(b => $"{b.Current.Name}(enabled={b.Current.IsEnabled})"));
                    token.ThrowIfCancellationRequested();
                    if (!selected)
                    {
                        var match = items.FirstOrDefault(i => IsTargetName(i.Current.Name, targetTitle));
                        if (match is not null)
                        {
                            selected = SelectTarget(match, picker, targetTitle);
                        }
                        else if (!expanded)
                        {
                            var combos = items.Where(i => i.Current.ControlType == ControlType.ComboBox).ToArray();
                            if (combos.Length == 1 && combos[0].TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var pattern))
                            {
                                ((ExpandCollapsePattern)pattern).Expand();
                                expanded = true;
                            }
                        }
                    }
                    else if (!confirmed)
                    {
                        bool fixtureSelected = IsCurrentlySelected(items, targetTitle);
                        controls += $"; fixture selection verified={fixtureSelected}";
                        var confirm = buttons.SingleOrDefault(i => i.Current.IsEnabled && IsConfirmation(i.Current.Name));
                        if (fixtureSelected && confirm is not null && confirm.TryGetCurrentPattern(InvokePattern.Pattern, out var action))
                        {
                            token.ThrowIfCancellationRequested();
                            ((InvokePattern)action).Invoke();
                            confirmed = true;
                        }
                    }
                }
                await Task.Delay(80, token).ConfigureAwait(false);
            }
        }
        catch (ElementNotAvailableException) when (selected && handle != 0 && !IsWindowVisible(handle))
        {
            // Some picker versions dismiss immediately when the target is invoked.
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new TimeoutException($"The fixture picker timed out. Cancel invoked={cancelInvoked}, selected={selected}, confirmed={confirmed}, expanded={expanded}. " +
                $"Capture caption observed={sawCaptureCaption}, visible window owned by fixture={sawOwnedWindow}. {controls}");
        }
        finally
        {
            if (handle != 0 && FindPicker(owner, ownerTitle).Handle == handle)
                PostMessageW(handle, 0x0010, 0, 0); // Close only the test-owned picker.
        }
    }

    private static bool TryInvokeCancel(AutomationElement picker, CancellationToken token)
    {
        var buttons = picker.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, "Cancel"),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true)));
        if (buttons.Count != 1 || !buttons[0].TryGetCurrentPattern(InvokePattern.Pattern, out var action)) return false;
        token.ThrowIfCancellationRequested();
        ((InvokePattern)action).Invoke();
        return true;
    }

    private static bool IsTargetName(string name, string title) =>
        name == title || name == "Window: " + title || name == "Window, " + title;

    private static bool IsConfirmation(string name) => name is "OK" or "Share" or "Select" or "Capture" or "Start capture";

    private static bool IsCurrentlySelected(AutomationElement[] items, string title)
    {
        foreach (var item in items)
        {
            if (IsTargetName(item.Current.Name, title) &&
                item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var row) &&
                ((SelectionItemPattern)row).Current.IsSelected) return true;
            if (item.Current.ControlType != ControlType.ComboBox) continue;
            if (item.TryGetCurrentPattern(SelectionPattern.Pattern, out var choices) &&
                ((SelectionPattern)choices).Current.GetSelection() is [var chosen] && IsTargetName(chosen.Current.Name, title)) return true;
            if (item.TryGetCurrentPattern(ValuePattern.Pattern, out var value) &&
                IsTargetName(((ValuePattern)value).Current.Value, title)) return true;
        }
        return false;
    }

    private static (nint Handle, bool CaptureCaption, bool OwnedWindow) FindPicker(nint owner, string ownerTitle)
    {
        nint picker = 0;
        bool captureCaption = false, ownedWindow = false;
        EnumWindows((window, _) =>
        {
            if (window == owner || !IsWindowVisible(window)) return true;
            string name = Caption(window);
            bool owned = GetAncestor(window, 3) == owner; // GA_ROOTOWNER
            bool capture = name.StartsWith("Capture with ", StringComparison.Ordinal);
            captureCaption |= capture;
            ownedWindow |= owned;
            if (capture && (owned || name.Contains(ownerTitle, StringComparison.Ordinal)))
            {
                picker = window;
                return false;
            }
            return true;
        }, 0);
        return (picker, captureCaption, ownedWindow);
    }

    private static string Caption(nint window)
    {
        var text = new char[256];
        int length = GetWindowTextW(window, text, text.Length);
        return new string(text, 0, length);
    }

    private static bool SelectTarget(AutomationElement match, AutomationElement picker, string title)
    {
        // A XAML list item may expose its title through a nested text element.
        for (var item = match; item is not null && !Automation.Compare(item, picker); item = TreeWalker.ControlViewWalker.GetParent(item))
        {
            if (!IsTargetName(item.Current.Name, title)) continue;
            if (item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
            {
                ((SelectionItemPattern)selection).Select();
                return true;
            }
            if (item.Current.ControlType == ControlType.Button && item.TryGetCurrentPattern(InvokePattern.Pattern, out var action))
            {
                ((InvokePattern)action).Invoke();
                return true;
            }
        }
        return false;
    }

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint FindWindowW(string? className, string windowName);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool EnumWindows(EnumWindowCallback callback, nint state);

    private delegate bool EnumWindowCallback(nint window, nint state);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetWindowTextW(nint window, [Out] char[] text, int capacity);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool IsWindowVisible(nint handle);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool PostMessageW(nint handle, uint message, nint wParam, nint lParam);
}
