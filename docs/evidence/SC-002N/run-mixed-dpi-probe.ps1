#requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][switch] $Run)

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
. (Join-Path $root 'tools\common.ps1')
Assert-SidecueSdk
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $Run -or -not [Environment]::UserInteractive -or
    $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Use -Run from an ordinary interactive Windows PowerShell session.'
}
Add-Type -Path (Join-Path $PSScriptRoot 'MixedDpiWindows.cs')
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

function Wait-VisibleWindow([Diagnostics.Process] $App, [string] $Title) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $handle = [MixedDpiWindows]::VisibleWindow($App.Id, $Title)
        if ($handle -ne [IntPtr]::Zero) { return $handle }
        if ($App.HasExited) { throw "The test app exited before showing '$Title'." }
        Start-Sleep -Milliseconds 50
    } while ($timer.Elapsed.TotalSeconds -lt 8)
    throw "Timed out waiting for '$Title' in the test app."
}

function Invoke-ShellButton([IntPtr] $Shell, [string] $Name) {
    $element = [Windows.Automation.AutomationElement]::FromHandle($Shell)
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    $button = $element.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
    if ($null -eq $button) { throw "Shell button '$Name' was unavailable." }
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Wait-StableForeground($Overlay, $Details) {
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    $stable = [Diagnostics.Stopwatch]::StartNew()
    $previous = [IntPtr]::Zero
    do {
        $current = [MixedDpiWindows]::GetForegroundWindow()
        if ($current -ne $previous -or $current -in @([IntPtr]::Zero, $Overlay, $Details)) {
            $stable.Restart()
        } elseif ($stable.ElapsedMilliseconds -ge 500) {
            return $current
        }
        $previous = $current
        Start-Sleep -Milliseconds 50
    } while ($deadline.Elapsed.TotalSeconds -lt 5)
    throw 'The foreground window did not settle before the first move.'
}

$oldContext = [MixedDpiWindows]::SetThreadDpiAwarenessContext([IntPtr](-4)) # Per-monitor v2
if ($oldContext -eq [IntPtr]::Zero) { throw 'Could not set the observer thread DPI context.' }
$app = $null
try {
    $displays = [MixedDpiWindows]::Displays()
    $low = $displays | Where-Object Dpi -eq 96 | Sort-Object Primary -Descending | Select-Object -First 1
    $high = $displays | Where-Object Dpi -eq 144 | Select-Object -First 1
    if (-not $low -or -not $high) { throw 'This probe requires active 100% and 150% displays.' }

    $exe = Join-Path $root 'src\Sidecue.Desktop\bin\Release\net10.0-windows10.0.26100.0\Sidecue.Desktop.exe'
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $root
    $app = [Diagnostics.Process]::Start($start)
    $shell = Wait-VisibleWindow $app 'Sidecue'
    Invoke-ShellButton $shell 'Show display'
    $overlay = Wait-VisibleWindow $app 'Sidecue overlay prototype'
    Invoke-ShellButton $shell 'Window details'
    $details = Wait-VisibleWindow $app 'Sidecue overlay details'
    # Shell startup and UI Automation can change foreground asynchronously before movement begins.
    $foreground = Wait-StableForeground $overlay $details
    function Get-FocusRole([IntPtr] $Handle) {
        if ($Handle -eq $shell) { return 'shell' }
        if ($Handle -eq $overlay) { return 'overlay' }
        if ($Handle -eq $details) { return 'details' }
        if ($Handle -eq [IntPtr]::Zero) { return 'none' }
        return 'other'
    }
    "Foreground before route: $(Get-FocusRole $foreground)."
    $surfaces = @(
        @{Title='Sidecue overlay prototype'; Hwnd=$overlay; Width=480; Height=540; XFraction=0.15}
        @{Title='Sidecue overlay details'; Hwnd=$details; Width=420; Height=350; XFraction=0.57}
    )

    $failures = 0
    foreach ($display in @($low, $high, $low)) {
        $work = $display.Work
        foreach ($surface in $surfaces) {
            $hwnd = $surface.Hwnd
            if ([MixedDpiWindows]::VisibleWindow($app.Id, $surface.Title) -ne $hwnd) {
                throw 'The target window was replaced or hidden before the move.'
            }
            $before = [MixedDpiWindows]::GetForegroundWindow()
            [MixedDpiWindows]::Move($hwnd, ($work.Left + $work.Width * $surface.XFraction), ($work.Top + $work.Height / 5))
            $width = [int]($surface.Width * $display.Dpi / 96)
            $height = [int]($surface.Height * $display.Dpi / 96)
            $timer = [Diagnostics.Stopwatch]::StartNew()
            do {
                $bounds = [MixedDpiWindows]::Bounds($hwnd)
                $dpi = [MixedDpiWindows]::GetDpiForWindow($hwnd)
                $matches = $dpi -eq $display.Dpi -and $bounds.Width -eq $width -and $bounds.Height -eq $height
                $inside = $bounds.Left -ge $work.Left -and $bounds.Top -ge $work.Top -and
                    $bounds.Right -le $work.Right -and $bounds.Bottom -le $work.Bottom
                if ($matches -and $inside) { break }
                Start-Sleep -Milliseconds 50
            } while ($timer.Elapsed.TotalSeconds -lt 2)
            $affinity = [MixedDpiWindows]::Affinity($hwnd)
            $same = [MixedDpiWindows]::VisibleWindow($app.Id, $surface.Title) -eq $hwnd
            $after = [MixedDpiWindows]::GetForegroundWindow()
            $focus = $before -eq $foreground -and $after -eq $foreground
            if (-not $focus) { "Focus around move: $(Get-FocusRole $before) -> $(Get-FocusRole $after)." }
            $passed = $matches -and $inside -and $same -and $focus -and $affinity -eq 0x11
            if (-not $passed) { $failures++ }
            '{0}: expected {1} DPI {2}x{3}; observed {4} DPI {5}x{6}; bounds {7}; work {8}; same HWND {9}; affinity 0x{10:X}; foreground retained {11}; pass {12}' -f
                $surface.Title, $display.Dpi, $width, $height, $dpi, $bounds.Width, $bounds.Height,
                $bounds, $work, $same, $affinity, $focus, $passed
        }
    }
    Invoke-ShellButton $shell 'Hide overlay'
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (([MixedDpiWindows]::IsWindowVisible($overlay) -or [MixedDpiWindows]::IsWindowVisible($details)) -and
        $timer.Elapsed.TotalSeconds -lt 2) { Start-Sleep -Milliseconds 50 }
    if ([MixedDpiWindows]::IsWindowVisible($overlay) -or [MixedDpiWindows]::IsWindowVisible($details)) {
        throw 'Hide left a surface visible.'
    }
    'Hide removed both surfaces.'
    if ($failures -ne 0) { throw "$failures of six placement observations failed." }

    Invoke-ShellButton $shell 'Enter text mode'
    $inputOverlay = Wait-VisibleWindow $app 'Sidecue overlay prototype'
    $condition = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty, 'PrototypeInput')
    $element = [Windows.Automation.AutomationElement]::FromHandle($inputOverlay)
    $inputField = $element.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
    if ($null -eq $inputField -or -not $inputField.Current.IsEnabled -or -not $inputField.Current.HasKeyboardFocus) {
        throw 'Explicit text mode did not focus the enabled input.'
    }
    $value = $inputField.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $value.SetValue('Synthetic input')
    if ($value.Current.Value -ne 'Synthetic input') { throw 'Explicit text mode did not retain the synthetic input.' }
    'Explicit text mode focused the input and retained its synthetic value.'
} finally {
    if ($null -ne $app) {
        if (-not $app.HasExited) {
            [void]$app.CloseMainWindow()
            if (-not $app.WaitForExit(3000)) { $app.Kill(); $app.WaitForExit() }
        }
        $app.Dispose()
    }
    [void][MixedDpiWindows]::SetThreadDpiAwarenessContext($oldContext)
}
