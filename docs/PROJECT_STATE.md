# Current project context

Updated December 11, 2026. The [backlog](../tasks/backlog.json) owns current task and gate status. The [midpoint review](evidence/planning/2026-12-06-midpoint-review.md) records what works, five reproduced defects and the checks behind them.

## Next block on this PC

The backlog has no dependency-ready leaf. The four verification blocks below are waiting for their test conditions. Run `powershell -NoProfile -File tools/show-task.ps1` when those conditions change.

SC-015J gives OpenAI fitting, generation and retries one revocable attempt and byte budget. The in-process handler verified exact accounting and denial after revocation, including an uncertain admitted attempt. The Release build and 128 focused tests passed. [Evidence](evidence/SC-015J/2026-12-11.md)

## Architecture handoff

The Desktop meeting owns Start, source registration, the presentation feed and atomic End while the app owns the encrypted writer. SC-010A supplies the real adapters and shell wiring after G0. SC-010B covers failure shutdown and reconciliation. SC-016 binds the implemented OpenAI authorization to lifecycle transitions and trusted local selection. SC-024A owns summary job execution. [Architecture decision](DECISIONS.md#adr-044-session-ownership-and-delivery-boundaries) · [Block sequence](IMPLEMENTATION_PLAN.md#session-integration-sequence)

## Current product boundary

- Desktop opens the overlay and screenshot prototypes. Microphone and playback switching and mixed-DPI overlay placement have local Windows evidence. SC-010A/B own wiring capture, the enabled Deepgram adapter and encrypted persistence to an actual session. [Capture](evidence/SC-003I/2026-12-01.md) and [display](evidence/SC-002N/2026-12-01.md)
- The reviewed local SQLCipher build persists final revisions, gaps and immutable profiles. Release packaging, native initialization and independent clean-Windows verification stay with SC-004C and SC-006. [Storage evidence](evidence/SC-004F/2026-11-29.md)
- Paged context, the configured formatter, request-scoped send admission and the reusable answer view have local tests. SC-014B/C own local provenance and long-meeting selection, and SC-017A owns publication to Desktop. [Context](evidence/SC-014O/2026-12-06.md) and [send admission](evidence/SC-015J/2026-12-11.md)

## Checks needing other conditions

| Owner | Outstanding evidence |
| --- | --- |
| SC-002C | Operator keyboard and drag, 200% scaling, readability and monitor disconnect. Receiving-client sharing checks follow on SC-002D/E/F. |
| SC-003D | Physical USB headset unplug/reconnect and controlled two-source timing. |
| SC-004C | Ordinary-user run of the [offline storage kit](evidence/SC-004C/clean-environment.md) on an independent clean Windows 11 x64 PC or VM. |
| SC-009C | Scoped Deepgram test credential, pinned model/version and explicit `-Live` verification with synthetic audio. |

The midpoint Release run passed 638 tests and skipped 14 opt-in desktop probes. The five additional diagnostics and their individual outcomes are in the review. The first user-facing integration milestone is a durable two-source meeting transcript in Desktop.
