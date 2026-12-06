# Current project context

Updated December 5, 2026. Architecture baseline 0.1. [The backlog](../tasks/backlog.json) owns task status, blockers, follow-ups and evidence.

## Next block on this PC

There is currently no dependency-ready leaf on this PC. Run `powershell -NoProfile -File tools/show-task.ps1` for the current blockers and dependencies. The open verification needs are listed below. Do not bypass a gate or start an unready task.

Each ID is one prompt. [Development sequence](IMPLEMENTATION_PLAN.md#development-on-the-current-windows-pc) and [decision](DECISIONS.md#adr-016-development-on-the-current-windows-pc)

SC-012E bounds the local wait for durable finalization and exposes a settlement signal from accepted End. A timeout enters RecoveryRequired without claiming completion; a late write remains ambiguous. Application tests passed 208 of 208, replay passed 19 of 19, and Desktop rebuilt with no warnings or errors. SC-010B and SC-012A retain actual-store recovery fencing and reconciliation. [Finalization evidence](evidence/SC-012E/2026-12-05.md) · [Sequencing decision](DECISIONS.md#adr-025-local-finalization-deadline)

SC-012D bounds the local wait for an unresolved durable-start attempt and exposes a settlement signal. Timeout-first enters RecoveryRequired without capture or finalization; an earlier recovery reason remains unchanged. Application tests passed 201 of 201 and replay passed 19 of 19. A late write may still commit; SC-012A retains actual-store fencing, reconciliation and interruption recovery. [Start deadline evidence](evidence/SC-012D/2026-12-05.md) · [Sequencing decision](DECISIONS.md#adr-024-local-durable-start-deadline)

SC-010I closes the zero-duration transcript provenance bypass. A transcript point now needs confirmed audio from the same source and timeline; it must be inside the half-open send interval and before the Pause cutoff. Application tests passed 195 of 195 and replay passed 19 of 19. Real transport and physical verification remain on SC-010A/B/C. [Correction evidence](evidence/SC-010I/2026-12-03.md)

SC-010H lets a failed or uncertain upload admission be abandoned atomically, releases its pending slot, and prevents late confirmation from adding supported audio. Application tests passed 187 of 187 and replay passed 19 of 19. Real transport integration must still emit known or uncertain gaps and use the actual send boundary; that remains on SC-010A. [Settlement evidence](evidence/SC-010H/2026-12-03.md)

SC-017D adds a reusable WPF answer preview with distinct streaming, partial and terminal labels, unknown usage, bounded text and accessible display values. The final focused answer, transcript and shell checks passed 6 of 6 after isolating the new WPF tests from concurrent classes; the initial combined timeout and its unconfirmed cause are recorded in the evidence. The preview is not yet connected to the overlay. SC-017A retains full-answer access and actual lifecycle-to-UI publication; SC-017C retains physical focus and sharing checks. [Answer display evidence](evidence/SC-017D/2026-12-03.md) · [Sequencing decision](DECISIONS.md#adr-023-local-answer-display)

SC-016D binds the answer projection and one reusable stream pump to session lifecycle transitions. Synthetic integration cases cover request replacement, Clear, End, recovery, disposal, Pause, Hide, terminal states and deferred provider cleanup. Application tests passed 183 of 183, replay passed 19 of 19 and Desktop rebuilt with no warnings or errors. The binding is internal and not wired into Desktop; SC-016 retains provider-send and UI publication fencing, priority and durable status. [Lifecycle binding evidence](evidence/SC-016D/2026-12-03.md) · [Sequencing decision](DECISIONS.md#adr-022-local-lifecycle-bound-answer-stream)

SC-018D adds versioned product instructions for Ask, Suggest what to say, Follow-up questions and Recap while retaining NextSteps. Application tests passed 169 of 169, generation tests 81 of 81 and replay tests 19 of 19; the Desktop project rebuilt with no warnings or errors. Tests used synthetic inputs and do not prove model compliance. SC-018A/C retain UI, saved profile-template semantics, durable metadata, insufficient-context behavior and grounding evaluation. [Action evidence](evidence/SC-018D/2026-12-03.md) · [Sequencing decision](DECISIONS.md#adr-021-versioned-local-action-instructions)

SC-016C validates structured citation IDs against the exact frozen transcript snapshot before projection. The combined citation, pump and projection suite passed 68 of 68. This checks identity membership only; inline references, document evidence, source provenance and factual support remain on SC-022B. [Citation evidence](evidence/SC-016C/2026-12-03.md) · [Sequencing decision](DECISIONS.md#adr-020-local-transcript-citation-identity)

SC-010G replaces per-segment full-history scans with an indexed finalized-segment lookup and preserves recovery version observation. Application tests passed 131 of 131, replay tests 19 of 19, local encrypted lookup tests 3 of 3 and the focused Desktop test 1 of 1. The lookup also compares the session counter with the latest event using an index. It does not audit all intermediate history; full reads remain at capture open and recovery, with production verification on SC-010B. [Lookup evidence](evidence/SC-010G/2026-12-03.md)

SC-016B connects one synthetic provider stream to the answer projection with bounded cancellation and cleanup. The combined pump and projection suite passed 46 of 46. SC-016D now binds one pump to lifecycle state; SC-016 retains its original prerequisites, provider-send admission, priority, persistence and synchronized UI publication. A malformed event racing cancellation may resolve as failure or cancellation. [Stream evidence](evidence/SC-016B/2026-12-03.md) · [Sequencing decision](DECISIONS.md#adr-018-local-generation-stream-pump)

SC-016A adds a bounded in-memory answer-event projection with serialized control and event application. The focused synthetic suite passed 22 of 22. SC-016D now applies local lifecycle authority; SC-016 retains all original prerequisites, cancellation integration, priority, persistence and the actual UI publication boundary. [Projection evidence](evidence/SC-016A/2026-12-03.md) · [Sequencing decision](DECISIONS.md#adr-017-local-answer-projection-development)

SC-015B adds explicit provider/configuration matching, bounded retry and cancellation, typed timeouts, conservative rate-limit handling and a validated strict-schema subset. The focused generation suite passed 73 of 73 synthetic tests. No live provider was contacted. SC-015C requires full SC-014 and a separately enabled provider test; SC-018A tracks wiring user settings and protected credentials before desktop generation. [Generation evidence](evidence/SC-015B/2026-12-03.md)

SC-015A adds an OpenAI streaming adapter with a synthetic transport and an HTTP transport. It counts the formatted input through OpenAI before sending the generation request, preserves request identity and reports bounded, content-free failures. An oversized input fails before generation; automatic reassembly and approved screenshot wiring remain open. [Adapter evidence](evidence/SC-015A/2026-12-03.md)

SC-014D assembles a bounded snapshot from frozen synthetic transcript and profile inputs. It selects scoped revisions, applies the clear boundary, reports known gap counts and uses a whole-request token-counter seam. Core tests passed 27 of 27, Application tests 78 of 78 and replay tests 19 of 19. The assembly counter is synthetic. The bounded recency heuristic can miss another fitting combination when token counts are nonadditive. SC-014B retains store connection, multi-timeline history and detailed gap provenance. [Context evidence](evidence/SC-014D/2026-12-03.md)

SC-011D adds a reusable virtualized transcript view and dispatcher-bound view model. A synthetic two-source pipeline test verified source and epoch isolation, provisional retractions, receipt-confirmed finals, amendments and gaps. The focused Desktop and shell tests passed on this PC. The view model pins one session timeline. SC-011B owns the bounded host layout and live-session wiring, and SC-012A retains recovered-timeline handling. [Transcript view evidence](evidence/SC-011D/2026-12-02.md)

SC-010D added a bounded application pipeline from two synthetic capture runs through the transcriber and store. It publishes saved events after receipts, handles provisional retractions and retains interrupted durable events for reconciliation. The Release application suite passed 46 tests and the replay suite passed 19 tests on this PC. The production path remains unwired. [Pipeline evidence](evidence/SC-010D/2026-12-02.md)

SC-010E connects that pipeline to the lifecycle with cooperative synthetic capture and upload gates. Pause retains the first cutoff, Resume advances the same logical sources to new epochs, and End bounds provider draining. An unresolved write at the deadline enters RecoveryRequired without finalizing. Release application tests passed 51 of 51 and replay tests passed 19 of 19. Real Windows and Deepgram adapters must adopt and verify the gate in SC-010A. [Lifecycle pipeline evidence](evidence/SC-010E/2026-12-02.md)

SC-010F adds automatic failure fencing and a bounded in-memory unsaved snapshot, including shutdown statuses, loss reporting and identity-based reconciliation. The initial buffer limit is 1 MiB with a 256 KiB shutdown reserve. The writer timeout defaults to 10 seconds. Release application tests passed 64 of 64 and replay tests passed 19 of 19. Real encrypted-writer and queued-finalization recovery verification remain on SC-010B. [Recovery evidence](evidence/SC-010F/2026-12-02.md)

## What exists

- The WPF shell, overlay and separate Windows capture adapters run locally. Wired playback and microphone switches produced gaps and new epochs. Capture, speech and storage still need to be connected to the running session. [Microphone](evidence/SC-003I/2026-12-01.md), [playback](evidence/SC-003F/2026-12-01.md) and [Bluetooth follow-up](evidence/SC-003G/2026-11-29.md)
- The lifecycle coordinator fences Pause, End and recovery. Production integration must adapt active-opening devices to an inert lease and fence uploads and queued finalization. SC-012D bounds the local start wait but retains an unresolved write until settlement. [Lifecycle evidence](evidence/SC-007/2026-11-10.md) and [service contracts](CONTRACT_SERVICES.md)
- The Deepgram adapter has separate source connections, bounded retries and per-epoch timing. An empty final retracts the matching provisional projection. SC-010A owns runtime DPAPI credential resolution, device gaps and disjoint speech epoch allocation. [Transport](evidence/SC-009B/2026-11-27.md) and [retraction](evidence/SC-009G/2026-12-02.md)
- The encrypted store persists final revisions, gaps and immutable profiles. Commit ordering, replay identity, WAL recovery and process interruption have local evidence. The production loader still pins the SC-004A candidate. Startup must own SQLitePCL initialization, and SC-006A owns selecting a protected binary for packaging. [Writer](evidence/SC-008B/2026-11-27.md), [interruption](evidence/SC-008D/2026-11-27.md), [profiles](evidence/SC-014A/2026-11-28.md) and [candidate rebuild](evidence/SC-004E/2026-11-28.md)
- Overlay focus, input, Hide and the 100% to 150% DPI transition have local evidence. The screenshot picker recovered after user cancellation. Programmatic cancellation can still leave it visible. [Mixed DPI](evidence/SC-002N/2026-12-01.md), [picker retry](evidence/SC-005L/2026-12-02.md) and [programmatic cancellation](evidence/SC-005F/2026-11-27.md)

## External checks to revisit

| Task | Required evidence |
| --- | --- |
| SC-002C | Physical keyboard and drag, 200% DPI, readability and monitor unplug. SC-002D/E/F retain receiving-client sharing checks. |
| SC-003D | Physical USB headset unplug/reconnect and controlled two-source timing. |
| SC-004C | Run the prepared storage probes as an ordinary user on an independent clean Windows 11 x64 PC or VM. [Offline kit](evidence/SC-004F/2026-11-29.md) and [procedure](evidence/SC-004C/clean-environment.md) |
| SC-009C | Exercise the configured Deepgram service with a scoped test key, pinned model/version and explicit `-Live`. [Local preflight](evidence/SC-009C/2026-11-27-preflight.md) |

Installation, storage integration, live transcription and release sign-off still require their original evidence. The clean Windows machine can be separate from this development PC. Keep user-assisted checks on their existing backlog entries. The owner handles staging, committing and pushing.
