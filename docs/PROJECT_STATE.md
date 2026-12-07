# Current project context

Updated December 6, 2026. The [backlog](../tasks/backlog.json) owns current task and gate status. The [midpoint review](evidence/planning/2026-12-06-midpoint-review.md) records what works, five reproduced defects and the checks behind them.

## Next block on this PC

**SC-010J · Preserve terminal speech failures through End.** An explicitly failed microphone stream and a cleanly stopped playback stream currently produce a complete drain. Start with the local two-source lifecycle fixture. Verify the outcome sent to finalization, including a failed run retired on Resume and a temporary degradation followed by a healthy stop. The [task card](tasks/SC-010.md#sc-010j) gives the scope. Run `powershell -NoProfile -File tools/show-task.ps1` for current selection.

The other midpoint corrections cover missing durable sessions (SC-010K), withdrawn partials exhausting active capacity (SC-010L), blocking credential lookup (SC-015I), and cancellation callbacks delaying shutdown (SC-016E). Each has its own local fixture and can be completed without a provider key, additional hardware or a VM.

## Current product boundary

- Desktop opens the overlay and screenshot prototypes. Microphone and playback switching and mixed-DPI overlay placement have local Windows evidence. SC-010A/B own wiring capture, the enabled Deepgram adapter and encrypted persistence to an actual session. [Capture](evidence/SC-003I/2026-12-01.md) and [display](evidence/SC-002N/2026-12-01.md)
- The reviewed local SQLCipher build persists final revisions, gaps and immutable profiles. Release packaging, native initialization and independent clean-Windows verification stay with SC-004C and SC-006. [Storage evidence](evidence/SC-004F/2026-11-29.md)
- Paged context, an explicitly permitted caller-supplied partial, the configured request formatter, and the reusable answer view have local tests. Production consent, current-partial provenance, stale-send rejection, long-meeting selection and publication to Desktop belong to SC-014B/C, SC-016 and SC-017A. [Context](evidence/SC-014O/2026-12-06.md) and [formatter integration](evidence/SC-015H/2026-12-06.md)

## Checks needing other conditions

| Owner | Outstanding evidence |
| --- | --- |
| SC-002C | Operator keyboard and drag, 200% scaling, readability and monitor disconnect. Receiving-client sharing checks follow on SC-002D/E/F. |
| SC-003D | Physical USB headset unplug/reconnect and controlled two-source timing. |
| SC-004C | Ordinary-user run of the [offline storage kit](evidence/SC-004C/clean-environment.md) on an independent clean Windows 11 x64 PC or VM. |
| SC-009C | Scoped Deepgram test credential, pinned model/version and explicit `-Live` verification with synthetic audio. |

The midpoint Release run passed 638 tests and skipped 14 opt-in desktop probes. The five additional diagnostics and their individual outcomes are in the review. The first user-facing integration milestone is a durable two-source meeting transcript in Desktop.
