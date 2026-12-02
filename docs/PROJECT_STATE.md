# Current project context

Updated December 2, 2026. Architecture baseline 0.1. [The backlog](../tasks/backlog.json) owns task status, blockers, follow-ups and evidence.

## Next block on this PC

**SC-010D** connects synthetic microphone and playback runs to the shared transcript pipeline. Use the application capture/transcriber interfaces and a controllable test store. Check that partials and retractions update the live view and that saved finals, amendments and gaps appear only after a commit receipt. Run `powershell -NoProfile -File tools/show-task.ps1` for the current selection. [Task card](tasks/SC-010.md#sc-010d)

After routing, SC-010E covers Pause, Resume and End. SC-010F covers failed writes and bounded unsaved text. SC-011D can consume the SC-010D output in a WPF test host. Independently, SC-014D can assemble bounded context from a frozen synthetic transcript. Its output feeds the offline generation adapter blocks SC-015A/B. Each ID is one prompt. [Development sequence](IMPLEMENTATION_PLAN.md#development-on-the-current-windows-pc) and [decision](DECISIONS.md#adr-016-development-on-the-current-windows-pc)

Checked on the development PC on December 2 using PowerShell. `powershell -NoProfile -File tools/check-repository.ps1` passed for 169 task records and five gates. The default selector returned SC-010D and the SC-014 selector returned SC-014D. A dependency check with all seven local blocks treated as complete still held production integration and live verification. These checks cover the plan.

## What exists

- The WPF shell, overlay and separate Windows capture adapters run locally. Wired playback and microphone switches produced gaps and new epochs. Capture, speech and storage still need to be connected to the running session. [Microphone](evidence/SC-003I/2026-12-01.md), [playback](evidence/SC-003F/2026-12-01.md) and [Bluetooth follow-up](evidence/SC-003G/2026-11-29.md)
- The lifecycle coordinator fences Pause, End and recovery. Production integration must adapt active-opening devices to an inert lease and fence uploads and queued finalization. An uncooperative initial durable write can delay End while capture stays fenced. [Lifecycle evidence](evidence/SC-007/2026-11-10.md) and [service contracts](CONTRACT_SERVICES.md)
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
