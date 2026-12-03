# SC-010I zero-duration upload gate preflight

| Field | Value |
| --- | --- |
| Result | Fail: a synthetic zero-duration final passed the upload gate without confirmed audio. |
| Coverage | Pre-fix reproduction only. SC-010I remains planned. |
| Run | Codex, December 3, 2026, Windows PowerShell in the repository root. |
| Environment | Development PC, Windows 11 Home x64 25H2 build 26200.9974; .NET SDK 10.0.403, runtime 10.0.14; Release; contract schema 1. |
| Input | A synthetic active gate with a bound source, no confirmed sends, and a zero-duration final from that source. No hardware, provider or private data. |
| Source | Base `32045eb6d6985bf2f0371786b5008cc8fb741cde`, with the in-progress SC-010H upload-settlement change. The temporary test source was removed after the run. |

The test expected `gate.Accept(final)` to return false. It returned true. The same coverage check is used for recovery; this run tested the live gate only. Contract constructors permit zero-duration transcript intervals. The current Deepgram normalizer rejects nonempty zero-duration results, so this result does not establish reachability through that adapter.

```powershell
. .\tools\common.ps1
Assert-SidecueSdk
Invoke-SidecueDotnet @('test','tests/Sidecue.Application.Tests/Sidecue.Application.Tests.csproj','-c','Release','--no-restore','--filter','FullyQualifiedName~ZeroDurationUploadReproTests','--logger','trx;LogFileName=sc-010i-before.trx','--results-directory','artifacts/test-results')
```

The test command failed as expected: 0 passed, 1 failed. The temporary test source SHA-256 was `A058A9D5B9A813D5DA1B26167299D1233CEFC31168BF093229E04D657D4F26E3`. The ignored TRX `artifacts/test-results/sc-010i-before.trx` has SHA-256 `E345C874C9977C3766658688B98CA252B47CD770933649BDFCEFF999E27E05C8`. SC-010I owns the corrective change and targeted rerun; SC-010A waits for it.
