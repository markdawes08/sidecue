# Current project context

Updated December 8, 2026. The [backlog](../tasks/backlog.json) owns current task and gate status. The [midpoint review](evidence/planning/2026-12-06-midpoint-review.md) records what works, five reproduced defects and the checks behind them.

## Next block on this PC

**SC-010K · Require a durable session before capture or reconciliation.** The full-session read treats a missing session as empty. Use the existing encrypted fixture to distinguish an absent session from a registered empty one at capture and recovery boundaries, while preserving the general reader's behavior. See the [task card](tasks/SC-010.md#sc-010k) and run `powershell -NoProfile -File tools/show-task.ps1` for current selection.

SC-010J now carries validated terminal speech failures through End, including a retired run and later provider epoch. The application suite passed 271 tests and replay passed 19 tests. These are synthetic checks. [Evidence](evidence/SC-010J/2026-12-08.md)

Other midpoint corrections cover withdrawn partials exhausting active capacity (SC-010L), blocking credential lookup (SC-015I), and cancellation callbacks delaying shutdown (SC-016E). Each has its own local fixture and can be completed without a provider key, additional hardware or a VM.

## Architecture handoff

The [architecture assessment and decision](DECISIONS.md#adr-044-session-ownership-and-delivery-boundaries) puts Start, source registration and atomic End on the existing encrypted writer. SC-010M/N implement those operations. SC-011E lets the display fall behind and catch up without delaying storage. SC-010O joins them in a Desktop-owned session exercised with synthetic capture and speech. SC-010A later supplies the real adapters. SC-015J gives every outbound count, generation and retry the same request authorization and budget. These are planned changes. [Block sequence](IMPLEMENTATION_PLAN.md#session-integration-sequence)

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
