# Architecture assessment evidence

December 8, 2026, development PC. Reviewed commit `69320bcf31716ae18762db295c5ef2d993b3eedd` starting from a clean tree. This record covers source inspection and plan verification. [ADR-044](../../DECISIONS.md#adr-044-session-ownership-and-delivery-boundaries) records the design, alternatives and migration.

| Question | Evidence from the current implementation | Effect on the plan |
| --- | --- | --- |
| What creates and finishes a meeting? | The shell constructs its prototype window. Capture effects delegate durable start and finalization. The encrypted schema requires registered session, timeline and stream rows, and the integration fixture inserts them directly. SC-024A was responsible for creating the job that the phase-one End contract already needs. [Startup](../../../src/Sidecue.Desktop/App.xaml.cs#L41), [effects](../../../src/Sidecue.Application/Transcripts/TranscriptCaptureEffects.cs#L134), [fixture](../../../tests/Sidecue.Infrastructure.Tests/Generation/OpenAiPagedContextIntegrationTests.cs#L147) and [End contract](../../CONTRACTS.md#durable-interfaces) | Bring the producer transaction forward. Use it from one Desktop-owned session before the later worker starts claiming jobs. |
| Can adapters infer each other's source epochs? | Windows increments epochs on reopen. Deepgram derives a speech epoch from the request epoch and connection attempt. Both counters are local to their adapter. [Device recovery](../../../src/Sidecue.Windows/Audio/RecoveringAudioCapture.cs#L457) and [speech reconnect](../../../src/Sidecue.Infrastructure/Transcription/DeepgramStreamingTranscriber.cs#L39) | Give the session responsibility for the mapping. SC-010A exercises a device reopen followed by a provider reconnect and a late event. |
| Can a slow view hold up saving? | The pipeline awaits the pending notification before it invokes the writer. The dashboard returns a task for dispatcher work. The existing bounded journal reader supplies a commit cursor and fixed cutoff for catch-up. [Pipeline](../../../src/Sidecue.Application/Transcripts/TranscriptPipeline.cs#L294), [view](../../../src/Sidecue.Desktop/ViewModels/TranscriptDashboardViewModel.cs#L84) and [page contract](../../../src/Sidecue.Application/Abstractions/ITranscriptPageReader.cs) | SC-011E owns bounded publication and catch-up. SC-011B exercises the real dispatcher and scrollback. |
| Does each consumer need a second copy of all history? | The encrypted journal has commit and timeline indexes plus immutable revisions. The context reducer scans from commit zero, retains latest segment identities and enforces a limit. Neither that limit nor the existing local runs establish general long-meeting performance. [Schema](../../../src/Sidecue.Infrastructure/Persistence/TranscriptSchema.cs), [reducer](../../../src/Sidecue.Application/Context/TranscriptPageReducer.cs) and [limits](../../../src/Sidecue.Application/Context/TranscriptReductionLimits.cs) | SC-014B checks bounded historical selection on existing storage before introducing a maintained projection. SC-010B retains full integrity verification. |
| What can leave the PC for one answer? | A recorded fake-transport test counted four entries, then two, then the same two again before streaming. Enablement is checked at provider construction, while credential resolution precedes HTTP submission. No live traffic was observed in this assessment. [Fixture assertions](../../../tests/Sidecue.Infrastructure.Tests/Generation/OpenAiPagedContextIntegrationTests.cs#L67), [configuration](../../../src/Sidecue.Infrastructure/Generation/OpenAiConfiguredProvider.cs) and [transport](../../../src/Sidecue.Infrastructure/Generation/OpenAiResponsesTransport.cs#L110) | SC-015J governs every submission. SC-016 owns runtime approval and stale-request handling. SC-018A/B connect settings and profile switching. |

## Verification

Windows PowerShell 5.1 and Python 3.13.5, repository root. The following checks concern the plan. The existing midpoint behavior run remains the latest evidence for the application. [Midpoint verification](2026-12-06-midpoint-review.md#verification-record)

```powershell
python artifacts/architecture-review-20261208/check-plan.py
powershell -NoProfile -File tools/check-repository.ps1
powershell -NoProfile -File tools/show-task.ps1
git diff --check
```

The one-time local comparison checks every original task's status, owner, acceptance, dependencies and gates, compares all phase-gate records, and checks that each new card names the dependencies in the ledger. It walks the new work forward using only the five midpoint corrections and dependencies already complete. The local check script and generated artifacts belong under ignored `artifacts/`.

All four commands exited 0. The comparison preserved all 203 original records and identified five new executable leaves. Treating only the five midpoint fixes as complete makes SC-010M, SC-011E and SC-015J eligible. SC-010N then follows M, and SC-010O follows N and E. This was a dependency simulation. The real selector still chose SC-010J and listed the four external blockers. The repository check passed for 208 tasks, five gates, task cards, local links and both original source hashes. The local comparison script had SHA-256 `2F4CDF3093AE1D8CB5B5664F482323E5EC67B1093A4655EF59C50C4C68764B7C`.

Only planning records changed. Application tests, hardware probes and provider checks were outside this assessment. Each behavior change has a focused acceptance check on its implementation block.
