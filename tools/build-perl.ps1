#requires -Version 5.1
<# Build Sidecue's build-only native Windows Perl from the pinned CPAN source.
   Each invocation gets its own source, installation and log under artifacts/perl-build. #>
[CmdletBinding()]
param(
    [string]$SourceArchive,
    [string]$Vcvars64 = (Join-Path $env:ProgramFiles 'Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat')
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or -not [Environment]::Is64BitProcess) {
    throw 'Run this build from 64-bit Windows PowerShell.'
}

$version = '5.45.5'
$sourceHash = '43942ec8a80396abe4d688a6abbc27287442a8073e1a563fb70feb74676db131'
$archiveName = "perl-$version.tar.gz"
$vcvarsPath = (Resolve-Path -LiteralPath $Vcvars64).Path
$repoRoot = Split-Path -Parent $PSScriptRoot
$builds = Join-Path $repoRoot 'artifacts\perl-build'
New-Item -ItemType Directory -Path $builds -Force | Out-Null
$work = Join-Path $builds ([Guid]::NewGuid().ToString('N').Substring(0, 12))
New-Item -ItemType Directory -Path $work | Out-Null
$archive = Join-Path $work $archiveName
if ($SourceArchive) {
    Copy-Item -LiteralPath $SourceArchive -Destination $archive
} else {
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest -UseBasicParsing -Uri "https://www.cpan.org/authors/id/E/EH/EHERMAN/$archiveName" -OutFile $archive
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $sourceHash) {
    throw "Perl source checksum mismatch. Build stopped before extraction: $archive"
}
& "$env:SystemRoot\System32\tar.exe" -xf $archive -C $work
if ($LASTEXITCODE -ne 0) { throw "Perl source extraction failed in $work." }

$install = Join-Path $work 'install'
$tempDir = Join-Path $work 'temp'
New-Item -ItemType Directory -Path $tempDir | Out-Null
$batch = @'
@echo off
call "%SIDECUE_VCVARS64%" 10.0.28000.0 -vcvars_ver=14.51.36231
if errorlevel 1 exit /b %errorlevel%
if not "%VCToolsVersion%"=="14.51.36231" exit /b 2
if not "%WindowsSDKVersion%"=="10.0.28000.0\" exit /b 2
cd /d "%SIDECUE_PERL_SOURCE%\win32"
if errorlevel 1 exit /b %errorlevel%
nmake.exe /nologo CCTYPE=MSVC145 USE_NO_REGISTRY=define "INST_TOP=%SIDECUE_PERL_INSTALL%" all installbare
if errorlevel 1 exit /b %errorlevel%
cd /d "%SIDECUE_PERL_INSTALL%"
if errorlevel 1 exit /b %errorlevel%
"bin\perl.exe" -MConfig -MFile::Spec -MFile::Temp -e "exit !( $^O eq q(MSWin32) && $] == 5.045005 && $Config{ptrsize} == 8 )"
exit /b %errorlevel%
'@
$batchPath = Join-Path $work 'build-perl.cmd'
[IO.File]::WriteAllText($batchPath, $batch.Replace("`r`n", "`n").Replace("`n", "`r`n"), [Text.Encoding]::ASCII)

$start = New-Object Diagnostics.ProcessStartInfo
$start.FileName = Join-Path $env:SystemRoot 'System32\cmd.exe'
$start.Arguments = '/d /c build-perl.cmd > build.log 2>&1'
$start.WorkingDirectory = $work
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$childEnv = $start.EnvironmentVariables
foreach ($name in @($childEnv.Keys)) {
    if ($name -like 'PERL*' -or $name -in @('CL','_CL_','LINK','_LINK_','MAKEFLAGS','NMAKEFLAGS','INCLUDE','LIB','LIBPATH')) {
        $childEnv.Remove($name)
    }
}
$childEnv['Path'] = "$env:SystemRoot\System32;$env:SystemRoot;$env:SystemRoot\System32\Wbem;$env:SystemRoot\System32\WindowsPowerShell\v1.0"
$childEnv['SIDECUE_VCVARS64'] = $vcvarsPath
$childEnv['SIDECUE_PERL_SOURCE'] = Join-Path $work "perl-$version"
$childEnv['SIDECUE_PERL_INSTALL'] = $install
$childEnv['TEMP'] = $tempDir
$childEnv['TMP'] = $tempDir
$childEnv['LC_ALL'] = 'C'
$childEnv['LANG'] = 'C'
$logPath = Join-Path $work 'build.log'
Write-Host "Building native Perl $version. Build log: $logPath"
$process = [Diagnostics.Process]::Start($start)
try {
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "Perl build failed with exit code $($process.ExitCode). See $logPath" }
} finally {
    $process.Dispose()
}

[pscustomobject]@{
    PerlExecutable = (Resolve-Path -LiteralPath (Join-Path $install 'bin\perl.exe')).Path
    SourceSha256 = $sourceHash
    BuildRoot = $work
}
