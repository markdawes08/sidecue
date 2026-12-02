#requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][switch] $Run, [switch] $InspectFiles, [switch] $CheckPickerCancel)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
. (Join-Path $root 'tools\common.ps1')
Assert-SidecueSdk
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Use an ordinary interactive Windows PowerShell session for this probe.'
}
if (-not $Run -or -not [Environment]::UserInteractive) { throw 'The interactive probe requires -Run.' }
Add-Type -AssemblyName PresentationFramework

$id = [Guid]::NewGuid().ToString('N')
$target = New-Object Windows.Window
$target.Title = "SidecueApproval-$id"
$target.WindowStyle = 'None'
$target.ResizeMode = 'NoResize'
$target.Width = 320
$target.Height = 200
$target.Left = 32
$target.Top = 32
$panels = New-Object Windows.Controls.Grid
foreach ($brush in [Windows.Media.Brushes]::RoyalBlue, [Windows.Media.Brushes]::Goldenrod) {
    $panel = New-Object Windows.Controls.Border
    $panel.Background = $brush
    [Windows.Controls.Grid]::SetColumn($panel, $panels.ColumnDefinitions.Count)
    $panels.ColumnDefinitions.Add((New-Object Windows.Controls.ColumnDefinition))
    [void]$panels.Children.Add($panel)
}
$target.Content = $panels
$results = Join-Path $root 'artifacts\test-results'
[void][IO.Directory]::CreateDirectory($results)
$caseId = if ($CheckPickerCancel) { 'sc-005l' } elseif ($InspectFiles) { 'sc-005k' } else { 'sc-005h' }
$reportName = "$caseId-$id.trx"
$observeFiles = $InspectFiles -or $CheckPickerCancel
$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = $dotnetExecutable
$start.Arguments = 'test tests/Sidecue.Desktop.Tests -c Release --no-build --no-restore --filter FullyQualifiedName~ScreenshotApprovalProbeTests --logger "trx;LogFileName=' + $reportName + '" --results-directory "' + $results + '"'
$start.WorkingDirectory = $root
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.EnvironmentVariables['SIDECUE_APPROVAL_PROBE_TARGET'] = $target.Title
if ($CheckPickerCancel) {
    $start.EnvironmentVariables['SIDECUE_APPROVAL_PROBE_PICKER_CANCEL'] = '1'
} else {
    $start.EnvironmentVariables.Remove('SIDECUE_APPROVAL_PROBE_PICKER_CANCEL')
}
if ($observeFiles) {
    $scratch = Join-Path $root "artifacts\$caseId\$id"
    [void][IO.Directory]::CreateDirectory($scratch)
    $start.EnvironmentVariables['TMP'] = $scratch
    $start.EnvironmentVariables['TEMP'] = $scratch
    $start.EnvironmentVariables['SIDECUE_APPROVAL_PROBE_TEMP'] = $scratch
} else {
    $start.EnvironmentVariables.Remove('SIDECUE_APPROVAL_PROBE_TEMP')
}
$process = $null
try {
    $target.Show()
    [void]$target.Activate()
    $process = [Diagnostics.Process]::Start($start)
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    while (-not $process.HasExited) {
        if ($elapsed.Elapsed.TotalSeconds -gt 60) { throw 'The approval probe exceeded its deadline.' }
        # Keep the synthetic target rendering while the separate test process uses the picker.
        $target.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle)
        Start-Sleep -Milliseconds 50
    }
    $report = Join-Path $results $reportName
    Write-Output "Report: $report"
    if ($process.ExitCode -ne 0) { throw "Test process exited $($process.ExitCode)." }
    $records = @(([xml](Get-Content -LiteralPath $report -Raw)).TestRun.Results.UnitTestResult)
    if ($records.Count -ne 1 -or $records[0].outcome -ne 'Passed' -or $records[0].testName -notlike '*ScreenshotApprovalProbeTests.*') {
        throw 'The expected approval probe did not pass.'
    }
    if ($observeFiles -and $records[0].Output.StdOut -notlike '*File observation passed through shell close.*') {
        throw 'The passing test did not record the file observation.'
    }
    if ($CheckPickerCancel -and $records[0].Output.StdOut -notlike '*Picker cancellation and retry passed.*') {
        throw 'The passing test did not record picker cancellation and retry.'
    }
} finally {
    if ($null -ne $process) {
        if (-not $process.HasExited) { $process.Kill() }
        $process.Dispose()
    }
    $target.Close()
}
