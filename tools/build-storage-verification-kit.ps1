#requires -Version 5.1
<# Builds the SC-004F clean-machine kit under artifacts. For an offline runtime
   input, pass the original Microsoft dotnet-runtime-10.0.14-win-x64.zip. #>
[CmdletBinding()]
param(
    [string]$NativePath,
    [string]$RuntimeArchive
)

. (Join-Path $PSScriptRoot 'common.ps1')

# Microsoft .NET 10 release metadata, release 10.0.14, runtime.files[win-x64].
# https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json
$runtimeVersion = '10.0.14'
$archiveName = "dotnet-runtime-$runtimeVersion-win-x64.zip"
$runtimeUrl = "https://builds.dotnet.microsoft.com/dotnet/Runtime/$runtimeVersion/$archiveName"
$expectedRuntimeHash = 'a176095f1db69b42c81acc60940744078d6bf2d2ac643e418342aa9c81889f4bd13e42f4621b131f9e77e4bc781ad46e375956219df9a4f979031d2a5a8d93cd'
$expectedNativeHash = '87d07385d9b299d0a2f65ec69e7d5636bf5b8b4b873bb5b2b5a65ba2848e2a92'

if ($RuntimeArchive) { $RuntimeArchive = (Resolve-Path -LiteralPath $RuntimeArchive).ProviderPath }
if ($NativePath) {
    $NativePath = (Resolve-Path -LiteralPath $NativePath).ProviderPath
} else {
    $NativePath = Join-Path $repoRoot 'artifacts\sqlcipher-native\sqlcipher.dll'
}

Push-Location $repoRoot
try {
    Assert-SidecueSdk
    $revision = git rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Cannot identify the repository revision.' }
    $changes = git status --porcelain --untracked-files=normal
    if ($LASTEXITCODE -ne 0) { throw 'Cannot determine the repository working tree state.' }

    $buildRoot = Join-Path $repoRoot ('artifacts\storage-verification-kit\' + [guid]::NewGuid().ToString('N'))
    $kitRoot = Join-Path $buildRoot 'kit'
    $nativeDirectory = Join-Path $kitRoot 'native'
    $null = New-Item -Path $nativeDirectory -ItemType Directory -Force
    $manifestPath = Join-Path $repoRoot 'docs\evidence\SC-004A\candidate-manifest.json'
    Copy-Item -LiteralPath $manifestPath -Destination $nativeDirectory
    $stagedManifest = Get-Content -LiteralPath (Join-Path $nativeDirectory 'candidate-manifest.json') -Raw | ConvertFrom-Json
    $stagedNative = Join-Path $nativeDirectory 'sqlcipher.dll'
    Copy-Item -LiteralPath $NativePath -Destination $stagedNative
    if ($stagedManifest.NativeSha256 -ne $expectedNativeHash -or
        (Get-FileHash -LiteralPath $stagedNative -Algorithm SHA256).Hash -ne $expectedNativeHash) {
        throw 'The selected DLL and manifest must match the original SC-004A native identity.'
    }

    if (-not $RuntimeArchive) {
        $RuntimeArchive = Join-Path $buildRoot $archiveName
        Invoke-WebRequest -UseBasicParsing -Uri $runtimeUrl -OutFile $RuntimeArchive
    }
    if ((Get-FileHash -LiteralPath $RuntimeArchive -Algorithm SHA512).Hash -ne $expectedRuntimeHash) {
        throw "The runtime archive does not match the Microsoft .NET $runtimeVersion win-x64 SHA-512."
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($RuntimeArchive, (Join-Path $kitRoot 'runtime'))

    $buildOutputs = Join-Path $buildRoot 'build'
    $probeHashes = [ordered]@{}
    foreach ($name in 'Sidecue.CipherProbe', 'Sidecue.StorageProbe', 'Sidecue.DurabilityProbe') {
        $project = Join-Path $repoRoot "tests\$name\$name.csproj"
        $publishDirectory = Join-Path $kitRoot "probes\$name"
        Invoke-SidecueDotnet @('restore', $project, '--configfile', 'NuGet.Config', '--locked-mode',
            '--artifacts-path', $buildOutputs) | Out-Host
        Invoke-SidecueDotnet @('publish', $project, '-c', 'Release', '--no-restore', '--no-self-contained',
            '--artifacts-path', $buildOutputs, '--output', $publishDirectory,
            '-p:UseAppHost=false', '-p:DebugType=None', '-p:DebugSymbols=false') | Out-Host
        $assembly = Join-Path $publishDirectory "$name.dll"
        $probeHashes[$name] = (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash.ToLowerInvariant()
    }

    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'run-storage-verification.ps1') -Destination $kitRoot
    $noticeDirectory = Join-Path $kitRoot 'notices'
    $null = New-Item -Path $noticeDirectory -ItemType Directory
    $noticeSources = Join-Path $PSScriptRoot 'storage-verification-notices'
    foreach ($noticeName in 'Components.txt', 'Apache-2.0.txt', 'SQLCipher.txt', 'MIT.txt') {
        Copy-Item -LiteralPath (Join-Path $noticeSources $noticeName) -Destination $noticeDirectory
    }

    $assetsPath = Join-Path $buildOutputs 'obj\Sidecue.StorageProbe\project.assets.json'
    $assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json
    $protectedData = $assets.libraries.'System.Security.Cryptography.ProtectedData/10.0.14'
    $packageNotice = $null
    foreach ($folder in $assets.packageFolders.PSObject.Properties.Name) {
        $packageDirectory = Join-Path $folder $protectedData.path
        if (Test-Path -LiteralPath $packageDirectory -PathType Container) {
            $packageNotice = Join-Path $packageDirectory 'THIRD-PARTY-NOTICES.TXT'
            break
        }
    }
    if (-not $packageNotice) { throw 'Cannot locate the locked ProtectedData 10.0.14 package.' }
    Copy-Item -LiteralPath $packageNotice -Destination (Join-Path $noticeDirectory 'ProtectedData-third-party.txt')

    [ordered]@{
        Revision = $revision
        WorkingTreeChanged = [bool]$changes
        RuntimeVersion = $runtimeVersion
        NativeSha256 = $expectedNativeHash
        ProbeHashes = $probeHashes
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $kitRoot 'kit-info.json') -Encoding UTF8

    $archivePath = Join-Path $buildRoot 'sidecue-storage-verification-win-x64.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($kitRoot, $archivePath)
    [pscustomobject]@{
        ArchivePath = $archivePath
        ArchiveSha256 = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
        BuildRoot = $buildRoot
    }
} finally {
    Pop-Location
}
