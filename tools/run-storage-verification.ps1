#requires -Version 5.1
[CmdletBinding()]
param(
    [string] $OutputRoot = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'SidecueVerification\Runs')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-ReportText([string] $Text) {
    $Text.Replace($runDirectory, '[run]').Replace($kitDirectory, '[kit]').Trim()
}

function Get-NativeDirectoryAccess([string] $Directory, [System.Security.Principal.SecurityIdentifier] $UserSid) {
    $acl = Get-Acl -LiteralPath $Directory
    foreach ($rule in $acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier])) {
        $sid = $rule.IdentityReference
        $principal = switch ($sid.Value) {
            $UserSid.Value { 'CurrentUser'; break }
            'S-1-1-0' { 'Everyone'; break }
            'S-1-3-0' { 'CreatorOwner'; break }
            'S-1-5-11' { 'AuthenticatedUsers'; break }
            'S-1-5-18' { 'LocalSystem'; break }
            'S-1-5-32-544' { 'Administrators'; break }
            'S-1-5-32-545' { 'Users'; break }
            default { 'OtherPrincipal' }
        }
        [ordered]@{
            Principal = $principal; Type = $rule.AccessControlType.ToString(); Rights = $rule.FileSystemRights.ToString()
            Inherited = $rule.IsInherited; Inheritance = $rule.InheritanceFlags.ToString(); Propagation = $rule.PropagationFlags.ToString()
        }
    }
}

function Invoke-BundledProbe([string] $Name, [string[]] $ProbeArguments) {
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $runtimeHost
    # Every argument is a full Windows file or directory path ending in a name.
    $paths = @($assemblies[$Name]) + $ProbeArguments
    $start.Arguments = ($paths | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $start.WorkingDirectory = $runDirectory
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($key in @($start.EnvironmentVariables.Keys)) {
        if ($key -like 'DOTNET_*' -or $key -like 'CORECLR_*') {
            $start.EnvironmentVariables.Remove($key)
        }
    }
    $start.EnvironmentVariables['DOTNET_ROOT'] = $runtimeDirectory
    $start.EnvironmentVariables['DOTNET_ROOT_X64'] = $runtimeDirectory
    $start.EnvironmentVariables['DOTNET_MULTILEVEL_LOOKUP'] = '0'
    $process = [System.Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        [ordered]@{
            Name = $Name; ExitCode = $process.ExitCode
            Output = Get-ReportText ($stdout.GetAwaiter().GetResult())
            Diagnostics = Get-ReportText ($stderr.GetAwaiter().GetResult())
        }
    } finally {
        $process.Dispose()
    }
}

$kitDirectory = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
$reportPath = $null
$exitCode = 1
try {
    $outputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputRoot)
    $runDirectory = [IO.Path]::GetFullPath((Join-Path $outputDirectory ([Guid]::NewGuid().ToString('N'))))
    if ($runDirectory.StartsWith($kitDirectory + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Select an output directory outside the extracted kit.'
    }
    [void][IO.Directory]::CreateDirectory($runDirectory)
    $report = [ordered]@{
        StartedUtc = [DateTime]::UtcNow.ToString('o'); Status = 'Preflight'; Probes = @(); ProbeHashes = [ordered]@{}
    }
    $reportPath = Join-Path $runDirectory 'report.json'
    $os = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
    $report.Windows = "$($os.EditionID) $($os.DisplayVersion) $($os.CurrentBuild).$($os.UBR)"
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $report.Elevated = ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        $report.NativeDirectoryAccess = @(Get-NativeDirectoryAccess (Join-Path $kitDirectory 'native') $identity.User)
    } finally {
        $identity.Dispose()
    }
    $info = Get-Content -Raw -LiteralPath (Join-Path $kitDirectory 'kit-info.json') | ConvertFrom-Json
    $report.Revision = $info.Revision
    $report.WorkingTreeChanged = $info.WorkingTreeChanged
    $report.RuntimeVersion = $info.RuntimeVersion
    $runtimeDirectory = Join-Path $kitDirectory 'runtime'
    $runtimeHost = Join-Path $runtimeDirectory 'dotnet.exe'
    $runtimeLibrary = Join-Path $runtimeDirectory "shared\Microsoft.NETCore.App\$($info.RuntimeVersion)\coreclr.dll"
    if (!(Test-Path -LiteralPath $runtimeHost -PathType Leaf) -or !(Test-Path -LiteralPath $runtimeLibrary -PathType Leaf)) {
        throw 'The bundled .NET host or declared runtime is missing.'
    }
    $native = Join-Path $kitDirectory 'native\sqlcipher.dll'
    $manifestPath = Join-Path $kitDirectory 'native\candidate-manifest.json'
    $manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
    $reviewedHash = '87d07385d9b299d0a2f65ec69e7d5636bf5b8b4b873bb5b2b5a65ba2848e2a92'
    $report.NativeSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $native).Hash.ToLowerInvariant()
    if ($report.NativeSha256 -ne $reviewedHash -or $manifest.NativeSha256 -ne $reviewedHash -or $info.NativeSha256 -ne $reviewedHash) {
        throw 'Native SHA-256 or manifest identity differs from the reviewed SC-004A candidate.'
    }
    $assemblies = [ordered]@{}
    foreach ($name in 'Sidecue.CipherProbe', 'Sidecue.StorageProbe', 'Sidecue.DurabilityProbe') {
        $assemblies[$name] = Join-Path $kitDirectory "probes\$name\$name.dll"
        $actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $assemblies[$name]).Hash.ToLowerInvariant()
        $report.ProbeHashes[$name] = $actual
        if ($actual -ne $info.ProbeHashes.$name) { throw "Probe SHA-256 differs from kit-info.json for $name." }
    }
    $report.Status = 'Probing'
    $exitCode = 0
    foreach ($name in $assemblies.Keys) {
        $scratch = Join-Path $runDirectory $name
        $arguments = @($native, $scratch)
        if ($name -eq 'Sidecue.CipherProbe') { $arguments = @($native, $manifestPath, $scratch) }
        $result = Invoke-BundledProbe $name $arguments
        $report.Probes += $result
        Write-Host "$name exited $($result.ExitCode)"
        if ($exitCode -eq 0 -and $result.ExitCode -ne 0) { $exitCode = $result.ExitCode }
    }
    $report.Status = if ($exitCode -eq 0) { 'ProbesPassed' } else { 'ProbesFailed' }
} catch {
    if ($exitCode -eq 0) { $exitCode = 1 }
    if ($null -ne $reportPath) {
        $report.Status = 'Failed'
        $report.Error = Get-ReportText $_.Exception.Message
    }
    [Console]::Error.WriteLine($_.Exception.Message)
}
if ($null -ne $reportPath) {
    $report.FinishedUtc = [DateTime]::UtcNow.ToString('o')
    $report | ConvertTo-Json -Depth 6 | Set-Content -Encoding UTF8 -LiteralPath $reportPath
    Write-Host "Verification report: $reportPath"
}
exit $exitCode
