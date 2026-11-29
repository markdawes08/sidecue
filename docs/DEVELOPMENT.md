# Local development

Use Windows 11 x64 and the exact .NET SDK in [global.json](../global.json). No provider keys, meeting data or paid services are needed for the current build and tests.

To select work, run `powershell -NoProfile -File tools/show-task.ps1`. It prints one dependency-ready leaf and its parent acceptance; `-Id` narrows the selection and `-Owner` resumes assigned work. Complete that leaf and its focused checks, then hand off. See [the execution rules](IMPLEMENTATION_PLAN.md). This planning command does not require the .NET SDK or modify task status.

If that SDK is not installed, this optional command downloads Microsoft's archive, checks its pinned SHA-512 checksum, and extracts it to ignored `artifacts/dotnet/`. It needs no machine-wide installation or PATH changes:

```powershell
powershell -NoProfile -File tools/setup-sdk.ps1
```

Run these commands from the repository root. The scripts prefer the local SDK above, otherwise use `dotnet` on PATH, and reject a different SDK version.

```powershell
# Locked restore, Release build, then all deterministic tests.
powershell -NoProfile -File tools/test.ps1

# Build alone, or test a build that already succeeded.
powershell -NoProfile -File tools/build.ps1
powershell -NoProfile -File tools/test.ps1 -NoBuild

# Run the synthetic meeting replay and its focused checks.
powershell -NoProfile -File tools/replay.ps1

# Local interactive desktop: real overlay HWND/API and lifecycle probe.
powershell -NoProfile -File tools/probe-overlay.ps1

# Short local microphone/loopback probe; writes metadata only, never audio.
powershell -NoProfile -File tools/probe-audio.ps1

# Exercise both capture sources through the normalization worker.
powershell -NoProfile -File tools/probe-audio.ps1 -Normalize

# Run the encrypted database canary against the reviewed local DLL.
powershell -NoProfile -File tools/probe-sqlcipher.ps1

# Interrupt the transcript writer's transaction in disposable test processes.
powershell -NoProfile -File tools/probe-durability.ps1 -Transcript

# Generate and validate the two synthetic audio streams locally.
powershell -NoProfile -File tools/probe-deepgram.ps1

# Build Debug and open the minimal desktop shell.
powershell -NoProfile -File tools/run.ps1
```

Both build and test accept `-Configuration Debug`; Release is the default. Test results are written as TRX files under ignored `artifacts/test-results/`. The scripts stop on restore, build or test errors. No provider calls occur in these tests.

In the desktop prototype, **Choose screenshot target** opens the Windows picker. A completed selection opens an in-memory preview. **Include** confirms the prototype flow and releases its frame. The prototype requires verified SDR on every active display. A resized or closed target or lost graphics device ends the request so the user can choose again. Use synthetic windows for capture tests. Run the opt-in native checks from the ordinary interactive Windows desktop. [Screenshot test commands](evidence/SC-005A/2026-11-27.md)

The Deepgram probe uses an installed Windows English desktop speech voice. For an authorized live run, load a scoped test key into the current PowerShell process as `SIDECUE_DEEPGRAM_TEST_KEY`. Set `SIDECUE_DEEPGRAM_MODEL` and `SIDECUE_DEEPGRAM_MODEL_VERSION` to the intended model and pinned version. Run `powershell -NoProfile -File tools/probe-deepgram.ps1 -Live`. Use a local secret manager or secure prompt and clear the test key from the process afterward. The probe reports requested settings and counts of normalized events for each source.

The transcript storage integration tests use disposable encrypted databases. Set the absolute path to the reviewed SQLCipher DLL for this test run. With the variable unset, ordinary CI skips these native cases.

```powershell
powershell -NoProfile -File tools/build.ps1
. .\tools\common.ps1
$env:SIDECUE_SQLCIPHER_NATIVE_PATH = (Resolve-Path artifacts/sqlcipher-native/sqlcipher.dll).Path
try {
    Invoke-SidecueDotnet @('test', 'tests/Sidecue.Infrastructure.Tests', '-c', 'Release',
        '--no-build', '--no-restore', '--filter', 'FullyQualifiedName~Sidecue.Infrastructure.Tests.Transcripts')
} finally {
    Remove-Item Env:SIDECUE_SQLCIPHER_NATIVE_PATH
}
```

By default the SQLCipher canary uses the original DLL in `artifacts/sqlcipher-native/sqlcipher.dll` and the SC-004A manifest. To build and test a separate candidate, run these commands from the repository root in 64-bit Windows PowerShell with MSVC 14.51.36231 and Windows SDK 10.0.28000.0 installed.

```powershell
$candidate = & .\tools\build-sqlcipher.ps1
& .\tools\probe-sqlcipher.ps1 -NativePath $candidate.NativePath -ManifestPath $candidate.ManifestPath
```

The recipe checks the source archive hashes and builds Perl, OpenSSL and SQLCipher in fresh directories under `artifacts/`. To use a local copy of the pinned CPAN archive, pass `-PerlSourceArchive <path>`. The returned `BuildRoot` contains the native build log, build information and candidate manifest. Production binary selection and packaging have separate acceptance checks. [Original binary and licensing](evidence/SC-004A/2026-11-08.md) · [Candidate rebuild evidence](evidence/SC-004E/2026-11-28.md)

## Project boundaries

| Project | Purpose |
| --- | --- |
| `src/Sidecue.Core` | Platform-independent domain layer |
| `src/Sidecue.Application` | Platform-independent application layer and bounded sent-sample timing helper, referencing Core |
| `src/Sidecue.Windows` | Windowing, shared-mode audio capture and normalization adapters |
| `src/Sidecue.Infrastructure` | Encrypted persistence and provider adapters |
| `src/Sidecue.Desktop` | WPF application and composition root |
| `tests/Sidecue.Architecture.Tests` | Project dependency direction and pure-layer restore checks |
| `tests/Sidecue.CipherProbe` | Isolated synthetic SQLCipher/FTS/WAL canary; run explicitly with the reviewed native DLL |
| `tests/Sidecue.DeepgramProbe` | Explicit synthetic speech probe with local preflight and opt-in provider verification |
| `tests/Sidecue.Core.Tests` | Identity/time, immutable event and audio ownership invariants |
| `tests/Sidecue.Application.Tests` | Service signature boundaries and immutable request/context/store envelopes |
| `tests/Sidecue.Replay.Tests` | Deterministic fakes, fixture runner and test-only reconciliation rules |
| `tests/Sidecue.Windows.Tests` | Window capability, audio capture and normalization outcomes |
| `tests/Sidecue.Desktop.Tests` | Shell bindings, overlay modes, auxiliary policy and owned HWND/control lifecycle |

Desktop contains the shell and an [overlay prototype](OVERLAY_PROTOTYPE.md). Windows supplies native windowing and [audio capture](AUDIO_CAPTURE.md) adapters. Core contains validated [contract records](CONTRACT_RECORDS.md) and [request envelopes](CONTRACT_SERVICES.md). Application defines their service interfaces. The prototype uses a small observable view model without a new MVVM package.

## Dependency changes

Direct NuGet versions live in [Directory.Packages.props](../Directory.Packages.props). Review changes against official releases and licenses, then regenerate lockfiles deliberately:

```powershell
powershell -NoProfile -File tools/build.ps1 -UpdateLockFile
powershell -NoProfile -File tools/test.ps1 -NoBuild
```

Review all changed `packages.lock.json` files and include them in the user's commit. Ordinary builds and CI restore in locked mode. [NuGet.Config](../NuGet.Config) selects nuget.org rather than inheriting private feeds from the machine. SDK updates must update `global.json`, the reviewed checksum in `setup-sdk.ps1`, and the [dependency record](DEPENDENCIES.md) together.

## CI and test scope

[The Windows workflow](../.github/workflows/ci.yml) installs the pinned SDK, checks repository documents, restores locked packages, builds, runs the same tests and uploads TRX results. It uses `windows-2025` and logs the actual runner image version; that hosted image label is serviced over time. Action revisions are pinned to commits. The workflow needs only read access to source and has no production secrets or live AI calls.

Run checks relevant to the change and the selected task's required acceptance. Deterministic tests do not prove hardware audio behavior, screen-share exclusion, encryption, provider quality or release packaging. The separate local overlay and audio probes exercise limited native behavior and are not run by ordinary CI. Packaging and remote-observer test commands do not exist yet.

The README is intentionally left alone. Keep operational commands here and task context in [PROJECT_STATE.md](PROJECT_STATE.md).
