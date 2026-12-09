# Current project context

Updated December 9, 2026. The [backlog](../tasks/backlog.json) owns current task and gate status. The [midpoint review](evidence/planning/2026-12-06-midpoint-review.md) records what works, five reproduced defects and the checks behind them.

## Next block on this PC

**SC-010N · Finalize a session and enqueue its summary in one transaction.** Use a session created through SC-010M, then verify that End preserves the exact transcript version, completeness and one pinned summary job through retry and reopen. Check the recovery fence and ambiguous acknowledgement. See the [task card](tasks/SC-010.md#sc-010n) and run `powershell -NoProfile -File tools/show-task.ps1` for current selection.

SC-010M records a session's initial clock and pinned settings and registers source epochs through the encrypted writer. Reopen, exact retry, conflict and delayed Start acknowledgement passed in local tests. The locked Release build and 73 selected tests passed. [Evidence](evidence/SC-010M/2026-12-09.md)

Other midpoint corrections cover blocking credential lookup (SC-015I) and cancellation callbacks delaying shutdown (SC-016E). Both have local fixtures.

## Architecture handoff

The architecture places Start, source registration and atomic End on the encrypted writer. SC-011E will let the display catch up without delaying storage. SC-010O will join these operations in a Desktop-owned session with synthetic capture and speech, and SC-010A will supply the real adapters. SC-015J owns the shared request authorization and budget. [Architecture decision](DECISIONS.md#adr-044-session-ownership-and-delivery-boundaries) · [Block sequence](IMPLEMENTATION_PLAN.md#session-integration-sequence)

## Current product boundary

- Desktop opens the overlay and screenshot prototypes. Microphone and playback switching and mixed-DPI overlay placement have local Windows evidence. SC-010A/B own wiring capture, the enabled Deepgram adapter and encrypted persistence to an actual session. [Capture](evidence/SC-003I/2026-12-01.md) and [display](evidence/SC-002N/2026-12-01.md)
- The reviewed local SQLCipher build persists final revisions, gaps and immutable profiles. Release packaging, native initialization and independent clean-Windows verification stay with SC-004C and SC-006. [Storage evidence](evidence/SC-004F/2026-11-29.md)
- Paged context, an explicitly permitted caller-supplied partial, the configured request formatter, and the reusable answer view have local tests. SC-014B/C own local provenance and long-meeting selection, SC-015J/016 own send admission, and SC-017A owns publication to Desktop. [Context](evidence/SC-014O/2026-12-06.md) and [formatter integration](evidence/SC-015H/2026-12-06.md)

## Checks needing other conditions

| Owner | Outstanding evidence |
| --- | --- |
| SC-002C | Operator keyboard and drag, 200% scaling, readability and monitor disconnect. Receiving-client sharing checks follow on SC-002D/E/F. |
| SC-003D | Physical USB headset unplug/reconnect and controlled two-source timing. |
| SC-004C | Ordinary-user run of the [offline storage kit](evidence/SC-004C/clean-environment.md) on an independent clean Windows 11 x64 PC or VM. |
| SC-009C | Scoped Deepgram test credential, pinned model/version and explicit `-Live` verification with synthetic audio. |

The midpoint Release run passed 638 tests and skipped 14 opt-in desktop probes. The five additional diagnostics and their individual outcomes are in the review. The first user-facing integration milestone is a durable two-source meeting transcript in Desktop.
