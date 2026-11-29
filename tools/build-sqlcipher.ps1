#requires -Version 5.1
<# Build one Windows x64 SQLCipher Community candidate in a fresh artifacts directory.
   The SC-004D helper builds the Perl interpreter from its pinned CPAN archive.
   Pass the returned NativePath and ManifestPath to tools/probe-sqlcipher.ps1. #>
[CmdletBinding(PositionalBinding = $false)]
param([string]$PerlSourceArchive)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or -not [Environment]::Is64BitProcess) {
    throw 'Run this build from 64-bit Windows PowerShell.'
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$nativeRoot = Join-Path $repoRoot 'artifacts\sqlcipher-native'
$runs = Join-Path $nativeRoot 'candidates'
New-Item -ItemType Directory -Path $runs -Force | Out-Null
$work = Join-Path $runs ([Guid]::NewGuid().ToString('N').Substring(0, 12))
New-Item -ItemType Directory -Path $work | Out-Null
$sqlHash = 'a1417a5a672a2342de6ae44e08ccd68487fa3d0a43212331f4226a0d00b51b9c'
$sslHash = '603f5602e2eef00d77fbd429d34dcd5822bb301757a1bc9cdb24c670f1eb859a'
$sslOptions = 'VC-WIN64A no-shared no-asm no-tests no-module no-autoload-config no-dso'
$sqlOptions = '/DSQLITE_API=__declspec(dllexport) /DSQLITE_HAS_CODEC /DSQLITE_TEMP_STORE=3 /DSQLITE_EXTRA_INIT=sqlcipher_extra_init /DSQLITE_EXTRA_SHUTDOWN=sqlcipher_extra_shutdown /DSQLITE_THREADSAFE=1 /DSQLCIPHER_CRYPTO_OPENSSL /DSQLITE_ENABLE_FTS5'
$vcvars = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat'
if (-not (Test-Path -LiteralPath $vcvars -PathType Leaf)) { throw "Missing MSVC x64 environment: $vcvars" }

function Expand-PinnedSource([string]$Name, [string]$Url, [string]$ExpectedHash) {
    $cached = Join-Path $nativeRoot $Name
    $archive = Join-Path $work $Name
    if (Test-Path -LiteralPath $cached -PathType Leaf) {
        Copy-Item -LiteralPath $cached -Destination $archive
    } else {
        $ProgressPreference = 'SilentlyContinue'
        Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $archive
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $ExpectedHash) {
        throw "Source checksum mismatch: $Name"
    }
    & "$env:SystemRoot\System32\tar.exe" -xf $archive -C $work
    if ($LASTEXITCODE -ne 0) { throw "Source extraction failed: $Name" }
}

Expand-PinnedSource 'sqlcipher-4.20.0.zip' 'https://www.zetetic.net/downloads/sqlcipher/verify/4.20.0/sqlcipher-4.20.0.zip' $sqlHash
Expand-PinnedSource 'openssl-official-3.5.9.tar.gz' 'https://www.openssl.org/source/openssl-3.5.9.tar.gz' $sslHash
$perlBuild = & (Join-Path $PSScriptRoot 'build-perl.ps1') -SourceArchive $PerlSourceArchive -Vcvars64 $vcvars

$sqlSource = Join-Path $work 'sqlcipher-4.20.0'
$sslSource = Join-Path $work 'openssl-3.5.9'
$tempDir = New-Item -ItemType Directory -Path (Join-Path $work 'temp')
$batch = @'
@echo off
call "%SIDECUE_VCVARS64%" 10.0.28000.0 -vcvars_ver=14.51.36231
if errorlevel 1 exit /b %errorlevel%
if not "%VCToolsVersion%"=="14.51.36231" exit /b 2
if not "%WindowsSDKVersion%"=="10.0.28000.0\" exit /b 2
cd /d "%SIDECUE_SSL_SOURCE%"
if errorlevel 1 exit /b %errorlevel%
"%SIDECUE_PERL%" Configure %SIDECUE_SSL_OPTIONS%
if errorlevel 1 exit /b %errorlevel%
nmake.exe /nologo build_generated
if errorlevel 1 exit /b %errorlevel%
nmake.exe /nologo libcrypto.lib
if errorlevel 1 exit /b %errorlevel%
cd /d "%SIDECUE_SQL_SOURCE%"
if errorlevel 1 exit /b %errorlevel%
nmake.exe /nologo /f Makefile.msc sqlite3.c
if errorlevel 1 exit /b %errorlevel%
cl.exe /nologo /O2 /MT /LD %SIDECUE_SQL_OPTIONS% /I"%SIDECUE_SSL_SOURCE%\include" sqlite3.c /link "%SIDECUE_SSL_SOURCE%\libcrypto.lib" crypt32.lib ws2_32.lib advapi32.lib user32.lib bcrypt.lib /OUT:sqlcipher.dll
exit /b %errorlevel%
'@
[IO.File]::WriteAllText((Join-Path $work 'build-native.cmd'), $batch.Replace("`r`n", "`n").Replace("`n", "`r`n"), [Text.Encoding]::ASCII)

$start = New-Object Diagnostics.ProcessStartInfo
$start.FileName = Join-Path $env:SystemRoot 'System32\cmd.exe'
$start.Arguments = '/d /c build-native.cmd > build.log 2>&1'
$start.WorkingDirectory = $work
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$childEnv = $start.EnvironmentVariables
foreach ($name in @($childEnv.Keys)) {
    if ($name -like 'PERL*' -or $name -like 'OPENSSL*' -or $name -in @('CL','_CL_','LINK','_LINK_','CC','CFLAGS','CPPFLAGS','LDFLAGS','MAKEFLAGS','NMAKEFLAGS','INCLUDE','LIB','LIBPATH','TCLLIBPATH','TCL_LIBRARY')) {
        $childEnv.Remove($name)
    }
}
$perlBin = Split-Path -Parent $perlBuild.PerlExecutable
$childEnv['Path'] = "$perlBin;$env:SystemRoot\System32;$env:SystemRoot;$env:SystemRoot\System32\Wbem;$env:SystemRoot\System32\WindowsPowerShell\v1.0"
$childEnv['SIDECUE_PERL'] = $perlBuild.PerlExecutable
$childEnv['SIDECUE_VCVARS64'] = $vcvars
$childEnv['SIDECUE_SQL_SOURCE'] = $sqlSource
$childEnv['SIDECUE_SSL_SOURCE'] = $sslSource
$childEnv['SIDECUE_SQL_OPTIONS'] = $sqlOptions
$childEnv['SIDECUE_SSL_OPTIONS'] = $sslOptions
$childEnv['TEMP'] = $tempDir.FullName
$childEnv['TMP'] = $tempDir.FullName
$childEnv['LC_ALL'] = 'C'
$childEnv['LANG'] = 'C'
$log = Join-Path $work 'build.log'
Write-Host "Building OpenSSL and SQLCipher. Build log: $log"
$process = [Diagnostics.Process]::Start($start)
try {
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "Native build failed with exit code $($process.ExitCode). See $log" }
} finally {
    $process.Dispose()
}

function Get-Sha256([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

$nativePath = Join-Path $sqlSource 'sqlcipher.dll'
$manifestPath = Join-Path $work 'candidate-manifest.json'
$infoPath = Join-Path $work 'build-info.json'
$nativeHash = Get-Sha256 $nativePath
# Both candidates use the same vendor source pins, so the previously reviewed runtime
# versions and SQLite source ID are independent expectations for this rebuild's canary.
$baseline = Join-Path $repoRoot 'docs\evidence\SC-004A\candidate-manifest.json'
$manifest = Get-Content -LiteralPath $baseline -Raw -Encoding UTF8 | ConvertFrom-Json
$manifest.NativeSha256 = $nativeHash
$manifest | ConvertTo-Json | Set-Content -LiteralPath $manifestPath -Encoding UTF8
[ordered]@{
    SqlCipherSourceSha256 = $sqlHash
    OpenSslSourceSha256 = $sslHash
    OpenSslOptions = $sslOptions
    SqlCipherOptions = $sqlOptions
    MsvcToolset = '14.51.36231'
    WindowsSdk = '10.0.28000.0'
    PerlVersion = '5.45.5'
    PerlSourceSha256 = $perlBuild.SourceSha256
    PerlExeSha256 = Get-Sha256 $perlBuild.PerlExecutable
    PerlDllSha256 = Get-Sha256 (Join-Path $perlBin 'perl545.dll')
    LibcryptoSha256 = Get-Sha256 (Join-Path $sslSource 'libcrypto.lib')
    AmalgamationSha256 = Get-Sha256 (Join-Path $sqlSource 'sqlite3.c')
    NativeSha256 = $nativeHash
} | ConvertTo-Json | Set-Content -LiteralPath $infoPath -Encoding UTF8

[pscustomobject]@{
    BuildRoot = $work
    NativePath = $nativePath
    ManifestPath = $manifestPath
    BuildInfoPath = $infoPath
}
