# Sidecue midpoint engineering review

December 6, 2026. Reviewed commit `c5b28c8c1c2125ec3c7ff908e302f902902e75d3` on the development PC. This is a point-in-time assessment. The [backlog](../../../tasks/backlog.json) owns current status.

**Keep the five-project architecture and correct five behaviors before building on them.** The most consequential finding was an End that passed “complete” to finalization after the microphone's speech provider had explicitly failed. All five corrections can run locally. The normal Desktop launch currently exposes the overlay and screenshot prototypes. A user still cannot start a meeting and get a transcript-backed answer from the shell. [Desktop startup](../../../src/Sidecue.Desktop/App.xaml.cs#L41) and [shell controls](../../../src/Sidecue.Desktop/MainWindow.xaml)

## What has been delivered

At review entry, 85 of 166 executable blocks were marked done (51.2%). Every completed leaf had at least one existing evidence file. The 85 leaves referenced 89 distinct files. Three of the original 35 feature-level IDs were marked done (SC-000, SC-001 and SC-007). All five phase gates were pending. The count measures blocks of very different sizes, including observations and corrections. Phases 3 and 4 had no completed leaves.

SC-014 illustrates the planning risk. Thirteen of its fifteen children were complete, yet a real meeting still could not supply authorized context to an answer in Desktop. For future progress reviews, report the next usable workflow and its gate evidence alongside the leaf count. After the corrections, prioritize work that moves the capture-to-history workflow forward.

| Area | What the code and recorded checks establish | What is still needed |
| --- | --- | --- |
| Build, contracts and replay | Locked Release build, five production assemblies, dependency checks, typed timing and identity, deterministic provider and lifecycle fixtures. [Bootstrap](../SC-000/2026-11-06.md) and [replay](../SC-001C/2026-11-06.md) | Final supported OS and installed-package verification. |
| Windows UI and capture | Local overlay focus and 100%/150% DPI transitions, direct capture observations, selected-target preview, and wired microphone and playback switches with source-specific epochs and gaps. [Mixed DPI](../SC-002N/2026-12-01.md), [preview identity](../SC-005J/2026-12-01.md), [microphone](../SC-003I/2026-12-01.md) and [playback](../SC-003F/2026-12-01.md) | Operator-observed display and headset cases, receiving-client sharing checks, and the remaining picker matrix. Closing the shell while the picker was active left the shell running until dismissal. [Picker observation](../SC-005G/2026-11-27.md) |
| Encrypted persistence | The reviewed SQLCipher candidate rejected wrong keys and ordinary SQLite reads. The same Windows user could reopen via DPAPI. WAL/FTS canaries and before/after-commit process interruption support the local persistence design. [Storage kit](../SC-004F/2026-11-29.md) and [transcript transaction](../SC-008D/2026-11-27.md) | Independent clean Windows loading, protected packaged binary, actual session start/end transactions, interrupted-session recovery and release backup/restore. |
| Transcription and lifecycle | Separate speech streams, provisional retractions, idempotent finals, source-aware upload fences, and bounded unsaved-text handling have component evidence. [Speech adapter](../SC-009B/2026-11-27.md), [capture effects](../SC-010E/2026-12-02.md) and [recovery](../SC-010F/2026-12-02.md) | Real capture-to-provider-to-store composition, explicit health reporting, failure reconciliation and the two-hour run. See the corrections below. |
| Context, answers and actions | The local encrypted store feeds exact historical cutoffs and pinned profiles into paged context assembly. Synthetic tests exercise the actual request formatter, count/generation payload agreement, lifecycle-bound answer projection and versioned action instructions. [Context](../SC-014O/2026-12-06.md), [formatted generation](../SC-015H/2026-12-06.md), [answer lifecycle](../SC-016D/2026-12-03.md) and [actions](../SC-018D/2026-12-03.md) | Establish current partial and audio provenance, user consent for token counts and generation, total transmission limits, stale-result checks at send and UI publication, multi-timeline and long-meeting handling, and live answer quality. |

## Five findings to fix before the affected integrations

1. **SC-010J · End can mark a failed speech stream complete.** The microphone emitted `Failed(ProviderAuthentication)`, playback emitted `Stopped`, and both enumerations closed normally. Both statuses reached the application. End then passed `Complete = true` to finalization. The pipeline publishes the status, while the drain checks successful task completion. Resume can also retire prior runs. Preserve the source outcome through End and cover a failed run followed by Resume. [Status handling](../../../src/Sidecue.Application/Transcripts/TranscriptPipeline.cs#L316), [drain decision](../../../src/Sidecue.Application/Transcripts/TranscriptCaptureEffects.cs#L216) and [correction](../../tasks/SC-010.md#sc-010j)
2. **SC-010K · The capture preflight cannot distinguish a missing session from an existing empty one.** On a disposable encrypted database, both IDs returned empty version-zero histories and negative segment lookups. The exact-cutoff reader distinguished the two. Capture opening and recovery trust the full read. A failed durable registration could therefore go undetected until a later write. The runtime check exercised the store. The capture consequence follows from the call order. Preserve intentional empty-on-miss lookup behavior for existing callers and require positive session presence at these lifecycle boundaries. [Existing lookup contract test](../../../tests/Sidecue.Infrastructure.Tests/Transcripts/FinalizedSegmentLookupTests.cs#L32), [journal](../../../src/Sidecue.Infrastructure/Persistence/TranscriptJournal.cs#L99), [capture preflight](../../../src/Sidecue.Application/Transcripts/TranscriptCaptureEffects.cs#L152) and [correction](../../tasks/SC-010.md#sc-010k)
3. **SC-010L · Withdrawn speech can eventually stop transcription.** With room for one active provisional segment, segment A appeared and was then withdrawn by an empty final. The next partial, for segment B, raised the projection-limit exception. A had no durable final and still occupied the slot. A larger limit postpones the same failure. Free active capacity while retaining bounded protection against late replay of A. [Empty-final normalization](../../../src/Sidecue.Infrastructure/Transcription/DeepgramEventNormalizer.cs#L261), [pipeline capacity](../../../src/Sidecue.Application/Transcripts/TranscriptPipeline.cs#L282) and [correction](../../tasks/SC-010.md#sc-010l)
4. **SC-016E · A cancellation callback can stall session shutdown.** With a synthetic callback held, End entered Stopping, invalidated the request and immediately fenced acquisition and uploads. After 250 ms with a 100 ms drain timeout, lease shutdown and finalization had still not started. Releasing the callback let both finish once. Replacement also calls external callbacks while holding the command semaphore, creating a reentrancy hazard. Keep invalidation immediate and allow shutdown and command progress while callbacks settle. [End](../../../src/Sidecue.Application/Sessions/SessionLifecycleCoordinator.cs#L509), [request replacement](../../../src/Sidecue.Application/Sessions/SessionLifecycleCoordinator.cs#L405) and [correction](../../tasks/SC-016E.md)
5. **SC-015I · A blocked credential lookup can outlast the provider deadline.** The 100 ms timer fired while the real HTTP transport was resolving a synthetic credential. After another 400 ms the count still had not returned. Releasing the callback yielded the typed timeout. The first operation made zero HTTP requests and a subsequent call succeeded through the fake handler. The wrapper invokes the dependency before it has a task to time out. Stream entry, reads and disposal use the same pattern and belong in the correction. [Transport wrapper](../../../src/Sidecue.Infrastructure/Generation/RetryingOpenAiResponsesTransport.cs#L70), [credential resolution](../../../src/Sidecue.Infrastructure/Generation/OpenAiResponsesTransport.cs#L110) and [correction](../../tasks/SC-015.md#sc-015i)

## Integration work to carry forward

Four additional findings from source inspection fit existing open blocks. Their field impact has not been measured.

| Owner | Finding and check to run during integration |
| --- | --- |
| SC-010A | An active pipeline task can fault before any event is published and dispose its captures. Its owner observes that fault during later drain or cleanup. Publish current run health promptly, including a throw before the first event, and isolate any late fault from a retired run. [Run activation](../../../src/Sidecue.Application/Transcripts/TranscriptCaptureEffects.cs#L464) |
| SC-010B | Capture-effects disposal returns while pipeline cleanup is still running. Give the storage owner an observable point at which cleanup and ambiguous writes have settled before closing or reusing the store. Check one delayed write during shutdown. [Disposal](../../../src/Sidecue.Application/Transcripts/TranscriptCaptureEffects.cs#L416) |
| SC-011B | WPF virtualizes transcript controls, but the view model retains all rows, gaps and segment revision state. Bound the resident data, preserve scrollback from storage and check retention during the already planned long replay. [Dashboard state](../../../src/Sidecue.Desktop/ViewModels/TranscriptDashboardViewModel.cs#L51) |
| SC-016 | Each short answer delta causes internal state checks to copy the growing text under lifecycle synchronization. Use metadata for those checks and materialize immutable text where consumers need it. Verify Clear still fences late events during a many-delta stream. [Stream pump](../../../src/Sidecue.Application/Assistance/AnswerStreamPump.cs#L300) and [snapshot creation](../../../src/Sidecue.Application/Assistance/AnswerEventProjection.cs#L236) |

The next executable block is SC-010J. The five new blocks bring the plan to 85 of 171 complete (49.7%). Repairing them protects the components already built. The next product milestone is a session started in Desktop that shows committed speech, handles End honestly and reopens the same history. SC-010A/B and SC-011 own the integration once their prerequisites pass. Keep the physical display, headset, clean-Windows and scoped Deepgram checks on SC-002C, SC-003D, SC-004C and SC-009C. [Execution rules](../../IMPLEMENTATION_PLAN.md) and [live backlog](../../../tasks/backlog.json)

## Verification record

| Field | Observed |
| --- | --- |
| Run | Development PC, December 6, 2026, 20:19 to 20:25 UTC-05:00 for build and behavior checks. PowerShell from the repository root. Architecture 0.1. |
| Environment | Windows 11 Home x64 25H2 build 26200.9974, pinned .NET SDK 10.0.403, .NET and WindowsDesktop runtime 10.0.14, Release. |
| Inputs | Synthetic events, in-process providers and disposable databases using the reviewed SC-004A DLL. No live provider, meeting data, physical capture or release deployment used in this review. |
| Binary SHA-256 | Desktop DLL `FA420AC164FE1284DBEDFEA7C66E93EF1BE0EB993EB7AACEFA0CF50E0767E192`. SQLCipher DLL `87D07385D9B299D0A2F65EC69E7D5636BF5B8B4B873BB5B2B5A65BA2848E2A92`. |
| Method | Checked backlog counts and evidence paths across all completed leaves. Reviewed contracts, normal entry points and selected evidence and failure paths across the delivered areas. Ran the existing suite once, then five isolated reproductions. Historical physical observations were reviewed from their original records. |

The locked build exited 0 with zero warnings and errors. Across seven test assemblies, 638 passed, zero failed and 14 opt-in desktop probes were skipped. Pass counts were Architecture 7, Core 30, Replay 19, Application 266, Infrastructure 186, Windows 101 and Desktop 29. These totals describe the suite on the reviewed commit, before adding temporary diagnostic methods.

```powershell
powershell -NoProfile -File tools/build.ps1
. .\tools\common.ps1
Assert-SidecueSdk
$env:SIDECUE_SQLCIPHER_NATIVE_PATH = (Resolve-Path 'artifacts/sqlcipher-native/sqlcipher.dll').Path
Invoke-SidecueDotnet @('test','Sidecue.slnx','-c','Release','--no-build','--no-restore','--logger','trx','--results-directory','artifacts/midpoint-review-20261206')
```

Each reproduction used the existing Application or Infrastructure test fixture with a temporary test method. The following command shows the exact argument pattern. The table supplies the project name, filter text and log name for each invocation. The temporary sources were removed and the Release solution rebuilt successfully. Permanent regression tests belong with each fix.

```powershell
Invoke-SidecueDotnet @('test',"tests/$project/$project.csproj",'-c','Release','--no-restore','--filter',"FullyQualifiedName~$filter",'--logger',"trx;LogFileName=$logName.trx",'--results-directory','artifacts/test-results')
Invoke-SidecueDotnet @('build','Sidecue.slnx','-c','Release','--no-restore')
```

| Block | Project / filter | Local TRX name and SHA-256 | Result on reviewed code |
| --- | --- | --- | --- |
| SC-010J | Sidecue.Application.Tests / `MidpointFailedSpeechStreamCannotFinalizeWithCompleteDrain` | `midpoint-failed-speech-drain` · `0bb1581d131eba5c86db05fb093ce4926c305a92ec61de59be485845c4a3ebaa` | Exit 1. Expected incomplete, received complete. |
| SC-010K | Sidecue.Infrastructure.Tests / `MidpointMissingSessionAudit` | `midpoint-storage-presence` · `29448e8a395b0ba36025ea1e238b3cab5b94e565b0a60f757d8a942830acc76c` | Exit 0. The characterization confirmed missing and empty were indistinguishable on the lifecycle reader. |
| SC-010L | Sidecue.Application.Tests / `MidpointNextPartialAfterAnEmptyFinalCanUseTheOnlyProjectionSlot` | `midpoint-retracted-projection` · `46a19bda0fe62630115fcaf5a3b4ba06929a46d2eadfd3633d4c401bc7fbb9d4` | Exit 1. The next segment failed after the retraction. |
| SC-016E | Sidecue.Application.Tests / `MidpointCancellationAudit` | `midpoint-lifecycle-callback` · `2606d7c7fefe1a15b3b77854d21faf6386c9102a894c38e0972f83339219d35b` | Exit 0. The characterization confirmed shutdown stalled until callback release. |
| SC-015I | Sidecue.Infrastructure.Tests / `MidpointSynchronousCredentialReview` | `midpoint-openai-sync-credential` · `43035cce09514d8087690bfb502d34ea57a8d25354ac81243586812065951ccc` | Exit 0. The characterization confirmed the missed deadline. |

The first drafts of the callback and credential fixtures had an assertion compile error and cancellation-token analyzer errors, respectively. Both were corrected before the recorded executions. Raw results are ignored local artifacts. This review changed the backlog, task instructions and handoff. It did not change application behavior or advance a phase gate.

For the handoff, `powershell -NoProfile -File tools/check-repository.ps1` passed for 203 task records, five gates, all task cards, parent coverage, local links and the two original source hashes. `git diff --check` exited 0. A comparison with the starting commit confirmed that all 198 original task records retain their status, dependencies, scope, acceptance and validation. `powershell -NoProfile -File tools/show-task.ps1` selected SC-010J. All five corrective blocks have completed prerequisites.
