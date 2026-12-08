# Sidecue implementation plan

This plan translates the architecture into small implementation tasks. Read [AGENTS.md](../AGENTS.md) first. The live task state, dependencies, ownership, blockers, and evidence references are held only in [tasks/backlog.json](../tasks/backlog.json). This document explains how to execute and assess that work; it is not a second status tracker.

## How to select and complete work

One prompt defaults to **one executable leaf**, its focused checks, evidence and handoff. The original SC-000 through SC-034 IDs remain feature-level acceptance boundaries. SC-000 is already complete; SC-007 and SC-016 remain focused standalone leaves. SC-016A through SC-016E are separately executable prerequisites of SC-016. Other parents list smaller children such as SC-001A. A request for "the next block" or a parent ID selects one eligible leaf, not the whole feature. Broader work requires an explicit user request.

1. Read AGENTS.md and PROJECT_STATE.md. Run `powershell -NoProfile -File tools/show-task.ps1`, or add `-Id SC-001A` for a leaf / `-Id SC-001` for its next eligible child. Use `-Owner <agent-id>` to resume work assigned to that identity. Without an owner, automatic selection considers only unowned leaves; explicit IDs report ownership conflicts without reassigning them. The command is read-only and prints the selected backlog slice and parent acceptance, so an agent need not read the entire ledger.
2. Read the leaf's `instruction_file`, relevant contracts and original parent acceptance. Inspect the working tree. Check external prerequisites before claiming the leaf in backlog.json; availability is not implied by dependency readiness.
3. A leaf can start only after its `depends_on` tasks are done and its `requires_gates` have passed. Every child inherits the prerequisites and gates declared on its parent. Put additional prerequisites on the children that need them. When moving an original feature prerequisite, name the mandatory child that enforces it and record the decision. Each parent requires every child for completion.
4. Implement the bounded outcome and its relevant tests together. Do not split by individual classes, separate routine testing into another prompt, or invent tests for trivial getters. A verification leaf is for a distinct integrated/physical/live/long-run proof, not an excuse to skip implementation checks.
5. Record actual commands, results and limitations under docs/evidence/<leaf-ID>/. Update the leaf, reconcile its parent, and update PROJECT_STATE.md with the exact next leaf. Then stop unless the user explicitly requested more blocks. The user's staging/commit/push ownership and suggested-commit-message rule still apply.

## Parent completion and evidence

- Groups are not executable and never become `ready`. They remain `planned` until work starts, then reflect actual progress as `in_progress`, `implemented_unverified` or `blocked` as appropriate. They become `done` only when every listed child (including added corrective work) is done and **all original scope, acceptance and verification obligations have evidence**. The final child's handoff performs this reconciliation; no separate ceremonial closeout task is needed.
- `parent_coverage` uses 1-based positions in the original parent's scope, acceptance and validation arrays. Each item needs evidence. A group can close only after its integration and verification children satisfy the original dependencies and gates.
- Compilation, mocked tests or a completed code leaf cannot establish native capture, sharing exclusion, provider quality, encryption/installation behavior or signed-update trust. Required checks stay pending when their actual environment is unavailable.
- Verification leaves declare finite fixtures/cases and external needs such as a receiving client, hardware, configured test credentials, signing capability or an overnight window. A long or blocked run can span prompts. Keep failed, interrupted and unrun outcomes explicit; do not narrow the supported matrix just to finish a prompt.
- A newly discovered substantial defect becomes a narrowly scoped corrective child with focused validation. Depend it on completed implementation/preparation prerequisites, not the still-failing verification or a parent/closeout that needs the fix. Link the failed run as evidence instead. Add the correction to the parent's children, map the affected acceptance, and make the blocked verification/assessment wait for the correction before its targeted rerun. Preserve failed results; do not falsely mark a failed verification done to unblock its fix. Repeat only affected checks unless a broader run is justified.
- Keep actionable follow-up work in `tasks/backlog.json`, not solely in a handoff or evidence record. Prefer the existing open leaf: record specific remaining actions in an optional `follow_ups` array, obstacles in `blockers`, and supporting records in `evidence`. The leaf's status remains the only status for those actions. If no open leaf covers an item, create a bounded task with its instruction card, dependencies and validation; preserve parent and gate coverage. Resolve required actions before closing a leaf, or explicitly transfer non-blocking work to its new task. Avoid duplicate tasks and speculative backlog entries.

The [midpoint review](evidence/planning/2026-12-06-midpoint-review.md) identified five local corrections in previously exercised code. SC-010J/K/L precede capture integration, SC-015I precedes live generation verification, and SC-016E precedes scheduling integration. Each correction has its own focused regression.

## Execution shape

Phase 0 proves native risks before the large interface. Independent tasks can proceed around blocked evidence only when their own dependencies/gates and the user's requested scope permit it. Never silently switch to another block because the selected one needs external input.

Each child has one bounded outcome, explicit prerequisites, excluded work, acceptance and focused checks. The aim is work that can normally finish in one prompt, not a guarantee regardless of environment or new findings. If a future leaf still proves too broad, refine it before starting while preserving original acceptance and the dependency graph. Use the existing status vocabulary and keep tasks/backlog.json as the only status authority. Update its matching card when scope changes.

Agents may delegate disjoint subparts of the selected leaf, with one owner integrating shared contracts, dependencies, migrations and backlog edits. Current official provider/native-library documentation must still be checked when implementing version-sensitive details. Do not publish, purchase, send messages or weaken requirements merely because a later task describes those capabilities.

## Development on the current Windows PC

These blocks use the product interfaces with synthetic inputs. Each ID is one prompt. SC-010D and SC-014D can start independently. Run the task selector for the current choice. [Sequencing decision](DECISIONS.md#adr-016-development-on-the-current-windows-pc)

| Work | Local implementation and focused check | Required integration or verification |
| --- | --- | --- |
| Transcript | SC-010D routes two synthetic sources through transcription into the live projection and store. SC-010E exercises Pause and End. SC-010F injects a write failure and checks the bounded unsaved state. SC-010G replaces full-history replay-fence scans with a scoped encrypted-store lookup. SC-010H corrects failed upload settlement. SC-010I corrects zero-duration transcript provenance. | SC-010A/B/C require full SC-003, SC-007, SC-008, SC-009 and G0. SC-010C exercises a real headset, provider interruption and reopen. [Lookup decision](DECISIONS.md#adr-019-local-finalized-segment-lookup) |
| Dashboard | After SC-010D, SC-011D presents transcript revisions and gaps in the WPF view using a test harness. | SC-011A/B/C require the integrated SC-010 pipeline for diagnostics, controls, responsiveness and export. |
| Context | SC-014D assembles a bounded request from a frozen synthetic transcript and versioned profile. | SC-014B/C require full SC-008 for integrated evidence assembly and request freezing. SC-008C retains independent clean-Windows verification through SC-004. |
| Local gap provenance | SC-014F retains bounded transcript-gap details in frozen and fitted local snapshots. | SC-015F formats and counts the bounded details; SC-014B retains actual-store integration and trusted provenance. [Sequencing decision](DECISIONS.md#adr-029-local-gap-provenance) |
| Local stored context | SC-014G connects a synthetic transcript-only request to local transcript and pinned-profile store interfaces, including exact historical cutoffs. | SC-014H adds direct cutoff reads. SC-014B/C own bounded local selection and session provenance. SC-015J/016 own external admission. [Sequencing decision](DECISIONS.md#adr-034-local-stored-context) |
| Direct cutoff reads | SC-014H reads an exact local transcript prefix without materializing later event payloads and distinguishes a missing session from an empty one. | SC-014I adds fail-closed input ceilings; SC-014B retains paging and full integration, and SC-010B retains full-history recovery checks. [Sequencing decision](DECISIONS.md#adr-035-local-cutoff-reads) |
| Cutoff-read safety limits | SC-014I rejects oversized local prefixes before managed payload decoding. | SC-014B retains paged selection and long-meeting acceptance; SC-006A verifies native-function compatibility. [Sequencing decision](DECISIONS.md#adr-036-cutoff-read-safety-limits) |
| Bounded transcript pages | SC-014J reads one individually consistent, bounded journal page at a fixed cutoff. | SC-014B retains cross-page consistency, selection and long-meeting acceptance. [Sequencing decision](DECISIONS.md#adr-037-bounded-local-transcript-pages) |
| Consistent page snapshot | SC-014K holds one bounded encrypted read snapshot across journal pages without holding the writer. | SC-014B retains traversal integration, selection and long-meeting acceptance. [Sequencing decision](DECISIONS.md#adr-038-bounded-encrypted-read-snapshots) |
| Bounded page reduction | SC-014L reduces one consistent page snapshot to latest revisions and gap provenance with explicit retained-input limits. | SC-014B retains context assembly integration and general long-meeting acceptance. [Sequencing decision](DECISIONS.md#adr-039-bounded-reduction-of-transcript-pages) |
| Local paged context | SC-014M connects reduced transcript pages to shared context selection using a synthetic counter. | SC-014B/C own long-meeting selection. SC-015J/016 own external admission and runtime integration. [Sequencing decision](DECISIONS.md#adr-040-local-context-assembly-from-reduced-pages) |
| Paged asynchronous fitting | SC-014N fits local paged context with bounded synthetic asynchronous counts. | SC-014B/C verify local long-meeting fit. SC-015J/016 authorize external fitting attempts. [Sequencing decision](DECISIONS.md#adr-041-asynchronous-fitting-for-paged-local-context) |
| Paged formatted-generation verification | SC-015H checks paged encrypted-store context against the real formatter with a fake transport. | SC-014B/C own local selection, SC-015J/016 govern submissions, and SC-015C verifies a real provider. [Sequencing decision](DECISIONS.md#adr-042-verify-the-paged-formatted-generation-seam) |
| Paged provisional context | SC-014O adds an explicitly permitted caller-supplied partial revision to local paged async fitting. | SC-014B/C verify provisional provenance. SC-015J/016 govern submission of the resulting evidence. [Sequencing decision](DECISIONS.md#adr-043-explicit-provisional-text-in-paged-context) |
| Asynchronous context fitting | SC-014E fits a frozen transcript snapshot using bounded synthetic asynchronous counts. | SC-014B/C verify local formatted candidates. SC-015J/016 check external counts, stale requests and actual sends. [Sequencing decision](DECISIONS.md#adr-026-local-asynchronous-context-fitting) |
| Formatted context counting | SC-015D connects the fitter to the existing OpenAI formatter and shared bounded transport using synthetic fixtures. | SC-015J/016 govern real count admission, typed failures and stale requests. [Sequencing decision](DECISIONS.md#adr-027-local-formatted-context-counting) |
| Typed counting failures | SC-015E preserves content-free provider failure categories through local context fitting. | SC-015J/016 enforce admission and return typed outcomes for SC-018A to present. SC-015C verifies live behavior. [Sequencing decision](DECISIONS.md#adr-028-local-typed-counting-failures) |
| Formatted gap provenance | SC-015F formats and counts bounded synthetic gap details with request-local labels. | SC-014B/C own store provenance. SC-015J/016 govern sends and SC-015C verifies live behavior. [Sequencing decision](DECISIONS.md#adr-030-formatted-gap-provenance) |
| Request-local source labels | SC-015G relates transcript, provisional and gap evidence using anonymous request-local audio source labels. | SC-014B owns trusted source mapping. SC-015J/016 govern permitted disclosures and SC-015C verifies live behavior. [Sequencing decision](DECISIONS.md#adr-032-request-local-source-labels) |
| Session-start deadline | SC-012D bounds a locally unresolved durable-start wait and exposes a settlement signal. | SC-012A retains actual-store write admission, keyed reconciliation, interruption recovery and original dependencies. [Sequencing decision](DECISIONS.md#adr-024-local-durable-start-deadline) |
| Session-finalization deadline | SC-012E bounds a locally unresolved finalization wait while retaining its settlement signal. | SC-010B and SC-012A retain actual-store recovery fencing and reconciliation. [Sequencing decision](DECISIONS.md#adr-025-local-finalization-deadline) |
| Generation | After SC-014D, SC-015A normalizes a synthetic response through the production adapter. SC-015B exercises cancellation and retries with a test transport. | SC-015C requires full SC-014, explicit live-test mode, configured credentials and a pinned model. Request scheduling, manual actions and quality checks follow their existing prerequisites. |
| Answer projection | SC-016A serializes and bounds fenced answer-event projection with synthetic events. | SC-016 retains full SC-014 and SC-015 prerequisites and owns lifecycle, cancellation, priority, durability and actual publication integration. [Sequencing decision](DECISIONS.md#adr-017-local-answer-projection-development) |
| Generation stream | SC-016B connects one synthetic provider stream to that projection, with bounded cancellation and cleanup. | SC-016 retains full dependencies and owns authoritative lifecycle and UI synchronization, priority and durable outcomes. [Sequencing decision](DECISIONS.md#adr-018-local-generation-stream-pump) |
| Transcript citations | SC-016C validates structured returned IDs against the exact synthetic transcript request. | SC-022B retains document scope, claim support and evidence UI acceptance. [Sequencing decision](DECISIONS.md#adr-020-local-transcript-citation-identity) |
| Lifecycle-bound answer stream | SC-016D binds the existing local projection and pump to lifecycle transitions. | SC-016 retains provider-send and actual UI publication fencing, priority, durability and its original prerequisites. [Sequencing decision](DECISIONS.md#adr-022-local-lifecycle-bound-answer-stream) |
| Answer display | SC-017D renders bounded, clearly labelled synthetic answer snapshots in a reusable WPF view. | SC-017A retains runtime wiring, access to full answers and serialized UI publication; SC-017C retains physical focus and sharing evidence. [Sequencing decision](DECISIONS.md#adr-023-local-answer-display) |
| Full-answer navigation | SC-017E pages through a bounded synthetic answer in the reusable WPF view. | SC-017A retains overlay composition and authoritative UI publication; SC-017C retains physical focus and sharing checks. [Sequencing decision](DECISIONS.md#adr-031-local-full-answer-navigation) |
| WPF test-host isolation | SC-017F mitigates recurring combined synthetic WPF timeouts in the answer, transcript and shell tests. | SC-017A retains integrated UI verification and follow-up on recurrence; the timeout cause remains unconfirmed. [Sequencing decision](DECISIONS.md#adr-033-local-wpf-test-host-isolation) |
| Manual request shaping | SC-018D shapes the four actions with versioned product instructions using synthetic requests. | SC-018A/C retain coordinator/UI integration, durable metadata, insufficient-context UX and factual grounding evaluation. [Sequencing decision](DECISIONS.md#adr-021-versioned-local-action-instructions) |

### Session integration sequence

Use one production construction to prove a local Start-to-reopen workflow, then supply the real Windows and speech adapters at the existing integration gate. Each row is independently reviewable. [Architecture decision and tradeoffs](DECISIONS.md#adr-044-session-ownership-and-delivery-boundaries)

| Block | Deliverable | First check |
| --- | --- | --- |
| [SC-010M](tasks/SC-010.md#sc-010m) | Durable Start and source registration on the existing encrypted writer | Create two sources and a later epoch through the production operation, retry and reopen. |
| [SC-010N](tasks/SC-010.md#sc-010n) | Atomic End and one pending job pinned to its evidence | An incomplete End retried after settlement still has the same outcome and one job. |
| [SC-011E](tasks/SC-011.md#sc-011e) | Bounded display feed and catch-up from a commit cursor | Hold a subscriber, commit an amendment and gap, then reattach and catch up in order. |
| [SC-010O](tasks/SC-010.md#sc-010o) | One meeting scope owned by Desktop | Inject two synthetic sources and speech, start and end through the application, then reopen the encrypted result. |
| [SC-015J](tasks/SC-015.md#sc-015j) | Request-scoped admission for generation-provider attempts | Revoke during credential lookup or retry and check the in-process HTTP handler for later submissions. |

SC-010A makes the local construction serve normal Desktop with real adapters after G0. SC-011B hosts the dashboard. SC-012A/B exercise interrupted and incomplete sessions. SC-024A claims and retries the job created at End. SC-014B/C own local evidence selection and freezing. SC-016 issues and revokes send authority, and SC-018A connects the user's settings. Hardware, receiving-client, clean-machine and live-provider evidence still run at their existing blocks.

## Phase gates

| Gate | Purpose | Required evidence |
| --- | --- | --- |
| G0 | Windows and packaging feasibility | Observer-side capture exclusion, real two-source audio/device transition, opt-in screenshot behavior, encrypted native database, clean-machine installation |
| G1 | Reliable transcription | Durable revisions/finals, explicit gaps, recovery, two-hour physical meeting loop |
| G2 | Useful live assistance | Request isolation, cancellation, selected model evaluation, real overlay demonstration |
| G3 | Grounded personal workflow | Import/index/retrieval provenance, editable notes, deletion, explicit follow-up drafts |
| G4 | Personal release readiness | Supported platform matrix, accessibility, signed updates, same-profile restore, overnight soak, reviewed build evidence |

The JSON gate records carry the live state. G1 through G4 also require the preceding gate to pass. Passing G4 prepares a release; it does not itself publish anything.

## Task index

| Task | Phase | Deliverable | Executable blocks |
| --- | --- | --- | --- |
| [SC-000](#sc-000) | 0 | Bootstrap the solution and repeatable checks | Standalone leaf |
| [SC-001](#sc-001) | 0 | Implement domain contracts and deterministic replay | [SC-001A to SC-001C](tasks/SC-001.md) |
| [SC-002](#sc-002) | 0 | Prove overlay focus and capture exclusion | [SC-002A through SC-002N](tasks/SC-002.md) |
| [SC-003](#sc-003) | 0 | Prove two-source capture and stream epochs | [SC-003A through SC-003I](tasks/SC-003.md) |
| [SC-004](#sc-004) | 0 | Prove encrypted database and protected keys | [SC-004A through SC-004F](tasks/SC-004.md) |
| [SC-005](#sc-005) | 0 | Prove selected-target screenshot capture | [SC-005A through SC-005L](tasks/SC-005.md) |
| [SC-006](#sc-006) | 0 | Prove installation and data preservation | [SC-006A to SC-006C](tasks/SC-006.md) |
| [SC-007](#sc-007) | 1 | Implement the meeting lifecycle | Standalone leaf |
| [SC-008](#sc-008) | 1 | Persist transcript revisions and finalized segments | [SC-008A through SC-008D](tasks/SC-008.md) |
| [SC-009](#sc-009) | 1 | Add the Deepgram streaming adapter | [SC-009A through SC-009G](tasks/SC-009.md) |
| [SC-010](#sc-010) | 1 | Connect capture to durable live transcription | [Work blocks](tasks/SC-010.md) |
| [SC-011](#sc-011) | 1 | Build diagnostics and the minimal transcript dashboard | [Work blocks](tasks/SC-011.md) |
| [SC-012](#sc-012) | 1 | Recover interrupted sessions and incomplete endings | [SC-012A to SC-012C](tasks/SC-012.md) |
| [SC-013](#sc-013) | 1 | Validate a two-hour transcription session | [SC-013A to SC-013B](tasks/SC-013.md) |
| [SC-014](#sc-014) | 2 | Build versioned profiles and bounded context snapshots | [Work blocks](tasks/SC-014.md) |
| [SC-015](#sc-015) | 2 | Implement the streaming generation adapter | [Work blocks](tasks/SC-015.md) |
| [SC-016](#sc-016) | 2 | Coordinate cancellation and request priority | Standalone leaf |
| [SC-017](#sc-017) | 2 | Integrate the overlay and global commands | [SC-017A to SC-017C](tasks/SC-017.md) |
| [SC-018](#sc-018) | 2 | Deliver manual meeting actions and usage feedback | [SC-018A to SC-018C](tasks/SC-018.md) |
| [SC-019](#sc-019) | 2 | Select model defaults and validate assistance quality | [SC-019A to SC-019C](tasks/SC-019.md) |
| [SC-020](#sc-020) | 3 | Import text documents with stable provenance | [SC-020A to SC-020C](tasks/SC-020.md) |
| [SC-021](#sc-021) | 3 | Create versioned embedding and keyword indexes | [SC-021A to SC-021C](tasks/SC-021.md) |
| [SC-022](#sc-022) | 3 | Retrieve evidence and validate citations | [SC-022A to SC-022B](tasks/SC-022.md) |
| [SC-023](#sc-023) | 3 | Attach an approved screenshot to one request | [SC-023A to SC-023B](tasks/SC-023.md) |
| [SC-024](#sc-024) | 3 | Generate grounded meeting artifacts through durable jobs | [SC-024A to SC-024C](tasks/SC-024.md) |
| [SC-025](#sc-025) | 3 | Add editable notes and searchable meeting history | [SC-025A to SC-025C](tasks/SC-025.md) |
| [SC-026](#sc-026) | 3 | Implement retention and deletion across derived data | [SC-026A to SC-026B](tasks/SC-026.md) |
| [SC-027](#sc-027) | 3 | Prepare editable follow-up drafts and complete grounded workflow | [SC-027A to SC-027B](tasks/SC-027.md) |
| [SC-028](#sc-028) | 4 | Harden audio selection and speakerphone attribution | [SC-028A to SC-028C](tasks/SC-028.md) |
| [SC-029](#sc-029) | 4 | Complete device power and sharing compatibility checks | [SC-029A to SC-029D](tasks/SC-029.md) |
| [SC-030](#sc-030) | 4 | Finish onboarding accessibility and language behavior | [SC-030A to SC-030F](tasks/SC-030.md) |
| [SC-031](#sc-031) | 4 | Harden signed updates and release installation | [SC-031A to SC-031C](tasks/SC-031.md) |
| [SC-032](#sc-032) | 4 | Validate encrypted backup and restore boundaries | [SC-032A to SC-032C](tasks/SC-032.md) |
| [SC-033](#sc-033) | 4 | Run soak performance and privacy acceptance | [SC-033A to SC-033D](tasks/SC-033.md) |
| [SC-034](#sc-034) | 4 | Assemble personal release evidence and operating guide | [SC-034A to SC-034B](tasks/SC-034.md) |

## Task cards

### SC-000

**Bootstrap the solution and repeatable checks**

Phase: 0. Dependencies: none. Required gates: none beyond task dependencies.

Scope:

- Create the five production projects with the architecture dependency direction and xUnit test projects.
- Pin an installed supported .NET 10 SDK patch and reviewed packages, centralize versions, enable nullable/analyzers, and add PowerShell build/test entry points.
- Add Windows CI with no production keys or live provider calls.

Acceptance:

- Clean Windows checkout restores, builds, and runs deterministic tests through documented commands.
- Core and Application do not depend on WPF, Windows APIs, or provider SDKs.
- Working app is a minimal shell; no feature is represented as already complete.

Verification and evidence:

- Capture exact build/test commands, SDK/package lock state, runner image and successful outputs.
- Verify a clean checkout can repeat the process without untracked local setup.

Expected owned areas: `Sidecue.sln or Sidecue.slnx`, `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `src/*/*.csproj`, `tests/*/*.csproj`, `tools/build.ps1`, `tools/test.ps1`, `.github/workflows/ci.yml`.

### SC-001

**Coordination parent.** Execute one child from [SC-001 work blocks](tasks/SC-001.md). The original obligations below remain the parent completion criteria.

**Implement domain contracts and deterministic replay**

Phase: 0. Dependencies: SC-000. Required gates: none beyond task dependencies.

Scope:

- Implement the smallest typed records/interfaces needed for capture, transcript events, session commands, context snapshots, and generation events.
- Create deterministic clock, capture, transcriber, provider, and persistence fakes and a replay runner.

Acceptance:

- A synthetic meeting replays without hardware, network access, or provider keys.
- Events preserve session, source, stream epoch, sequence, monotonic time and UTC roles.
- Interface contract version and mapping rules are documented alongside implementation.

Verification and evidence:

- Replay duplicate, reordered, partial/final, stream-reset, and late-answer events.
- Assert deterministic output for a fixed fixture and explicit rejection of invalid event identities.

Expected owned areas: `src/Sidecue.Core/`, `src/Sidecue.Application/Abstractions/`, `tests/Sidecue.Replay.Tests/`, `tests/fixtures/`, `tools/replay.ps1`.

### SC-002

**Coordination parent.** Execute one child from [SC-002 work blocks](tasks/SC-002.md). The original obligations below remain the parent completion criteria.

**Prove overlay focus and capture exclusion**

Phase: 0. Dependencies: SC-000. Required gates: none beyond task dependencies.

Scope:

- Create a small owned top-level WPF overlay and apply WDA_EXCLUDEFROMCAPTURE with result/error reporting.
- Prove non-activating display, interactive input, hide/show and hotkey conflict handling.
- Exercise auxiliary windows and monitor/DPI movement.

Acceptance:

- A real Windows observer recording verifies the chosen supported screen-share paths.
- Unsupported or failed exclusion remains visible as a limitation with immediate hide available.
- Streaming display does not steal meeting focus; keyboard entry remains usable.

Verification and evidence:

- Record OS, GPU/driver, client/browser versions, share mode and actual remote-observer result for Teams, Zoom and Meet baseline cases.
- Test two monitors, mixed DPI, popups/tooltips/dialogs and hotkey conflicts. API return success alone does not pass.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `src/Sidecue.Windows/Windowing/`, `src/Sidecue.Desktop/Prototypes/Overlay/`, `tests/Sidecue.Windows.Tests/Windowing/`, `docs/evidence/SC-002/`.

### SC-003

**Coordination parent.** Execute one child from [SC-003 work blocks](tasks/SC-003.md). The original obligations below remain the parent completion criteria.

**Prove two-source capture and stream epochs**

Phase: 0. Dependencies: SC-001. Required gates: none beyond task dependencies.

Scope:

- Capture mic and render endpoint loopback separately through WASAPI.
- Normalize on worker threads, preserve source/time/epoch metadata, and demonstrate bounded queues.
- Detect invalidated devices and reopen a source with a new epoch and explicit gap.

Acceptance:

- A headset meeting produces distinct microphone and remote streams with no intentional audio files.
- USB removal/default-output change creates a visible discontinuity instead of silently relabeling the same stream.
- The capture callback never waits for UI, network, inference or database work.

Verification and evidence:

- Use synthetic overload to verify bounded memory and counted/delimited gaps.
- Run physical microphone/loopback and device-change checks with metadata-only measurements.
- Replay a dropped middle interval and verify later provider timestamps map to original session time, with uncertain spans labelled.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `src/Sidecue.Windows/Audio/`, `tests/Sidecue.Windows.Tests/Audio/`, `tests/Sidecue.Replay.Tests/Audio/`, `docs/evidence/SC-003/`.

### SC-004

**Coordination parent.** Execute one child from [SC-004 work blocks](tasks/SC-004.md). The original obligations below remain the parent completion criteria.

**Prove encrypted database and protected keys**

Phase: 0. Dependencies: SC-000. Required gates: none beyond task dependencies.

Scope:

- Select and pin a maintained distributable SQLCipher native build with a compatible Microsoft.Data.Sqlite.Core integration.
- Protect a random key using current-user DPAPI, keep data in SidecueData outside the installer root, and prove WAL/FTS behavior.
- Record native versions, license/distribution basis, and the documented SQLite WAL fix or backport.

Acceptance:

- A wrong key fails and plaintext fixtures are absent from database/WAL/temporary artifacts.
- A restart under the same Windows user can read the data; expected failure without the protected key is explicit.
- FTS/search and migrations function with encryption enabled; no plaintext fallback exists.

Verification and evidence:

- Test wrong key, reopen, transaction interruption, FTS query, migration and native-library loading on a clean Windows environment.
- Inspect native SQLite/SQLCipher runtime versions, not just NuGet versions.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `src/Sidecue.Infrastructure/Persistence/`, `src/Sidecue.Infrastructure/Security/`, `tests/Sidecue.Infrastructure.Tests/Encryption/`, `docs/evidence/SC-004/`.

### SC-005

**Coordination parent.** Execute one child from [SC-005 work blocks](tasks/SC-005.md). The original obligations below remain the parent completion criteria.

**Prove selected-target screenshot capture**

Phase: 0. Local implementation and the SC-005E foreground cancellation check use SC-000 and SC-002B. SC-005C and feature completion require full SC-002 verification. [Sequencing decision](DECISIONS.md#adr-014-local-screenshot-prototype-development)

Scope:

- Use Windows.Graphics.Capture and the system target picker for one requested image.
- Show preview before explicit inclusion, dispose frames, and keep snapshots in memory.
- Exercise resize, target closure, multiple same-resolution monitors, and device loss handling.

Acceptance:

- Selection uses native target identity and never falls back to a different display without selection.
- Cancelling the picker/preview sends no image and leaves no screenshot file.
- Unsupported/HDR/resizing cases are reported or processed correctly under the supported matrix.

Verification and evidence:

- Perform real Windows picker/preview/cancel/resize/target-close checks and inspect temporary-file behavior.
- Use device-loss and cancellation fakes to verify resource disposal.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `src/Sidecue.Windows/ScreenCapture/`, `src/Sidecue.Desktop/Prototypes/ScreenCapture/`, `tests/Sidecue.Windows.Tests/ScreenCapture/`, `docs/evidence/SC-005/`.

### SC-006

**Coordination parent.** Execute one child from [SC-006 work blocks](tasks/SC-006.md). The original obligations below remain the parent completion criteria.

**Prove installation and data preservation**

Phase: 0. Dependencies: SC-000, SC-004. Required gates: none beyond task dependencies.

Scope:

- Package the minimal shell as a self-contained win-x64 Velopack build.
- Keep database, keys and backups outside RootAppDir and verify standard-user installation.
- Exercise an internal upgrade/uninstall and state the signing/trust configuration used.

Acceptance:

- A clean Windows machine without developer tools installs and starts the shell.
- Upgrade and ordinary uninstall preserve user data and its protected key.
- Unsigned development-package evidence is labelled as development-only; release signing is still a later requirement.

Verification and evidence:

- Record clean-machine install/start/upgrade/uninstall/reinstall evidence.
- Verify data path is outside installer-owned directories and native encryption libraries load after packaging.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `tools/package.ps1`, `packaging/`, `src/Sidecue.Desktop/Startup/`, `tests/Sidecue.Infrastructure.Tests/Paths/`, `docs/evidence/SC-006/`.

### SC-007

**Implement the meeting lifecycle**

Phase: 1. Dependencies: SC-001. Required gates: none beyond task dependencies.

Scope:

- Implement Idle/Starting/Listening/Paused/Stopping/Completed and Interrupted/RecoveryRequired outcomes.
- Keep capture state separate from generation state and serialize lifecycle commands.
- Define Pause listening, Hide, Clear context and End as distinct operations.

Acceptance:

- Repeated start/pause/end commands are safe and produce deterministic states.
- Pause cuts off capture/uploads and drops unsent audio while permitting approved-context generation.
- Clear context increments epoch and cancels generation without deleting saved history.

Verification and evidence:

- Replay command races, pause during start, stop during reconnect, clear during generation and repeated terminal commands.

Expected owned areas: `src/Sidecue.Application/Sessions/`, `src/Sidecue.Core/Sessions/`, `tests/Sidecue.Application.Tests/Sessions/`.

### SC-008

**Coordination parent.** Execute one child from [SC-008 work blocks](tasks/SC-008.md). The original obligations below remain the parent completion criteria.

**Persist transcript revisions and finalized segments**

Phase: 1. SC-008A/B/D can do their local work with SC-001 and SC-004B, in sibling order. SC-008C and feature completion require full SC-004 evidence, including the clean Windows run. [Sequencing decision](DECISIONS.md#adr-013-local-transcript-storage-development)

Scope:

- Add ordered migrations and the session/stream/segment/gap schema.
- Implement a serialized writer with short transactions and idempotent final-segment writes.
- Keep partial display state separate from finalized evidence.

Acceptance:

- Duplicate provider final messages cannot create duplicate transcript content.
- Stream epochs and time ranges survive restart and corrected revisions follow an explicit rule.
- No partial text is silently promoted to final text.

Verification and evidence:

- Integration tests cover duplicated/reordered events, migration rollback, foreign keys and store reopen.
- Verify encrypted storage and WAL are still active for the production schema.

Expected owned areas: `src/Sidecue.Infrastructure/Persistence/`, `src/Sidecue.Application/Transcripts/`, `tests/Sidecue.Infrastructure.Tests/Transcripts/`, `tests/Sidecue.Replay.Tests/Transcripts/`.

### SC-009

**Coordination parent.** Execute one child from [SC-009 work blocks](tasks/SC-009.md). The original obligations below remain the parent completion criteria.

**Add the Deepgram streaming adapter**

Phase: 1. Dependencies: SC-001. Required gates: none beyond task dependencies.

Scope:

- Implement separate microphone and remote WebSocket sessions behind IStreamingTranscriber.
- Map is_final, speech_final, source identity, diarization scope, errors and reconnect epochs to contracts.
- Load a configured model, format and endpointing setting without embedding keys in code.

Acceptance:

- Partial/final/utterance-end semantics remain distinct.
- Connection loss is visible and begins a new epoch without unbounded buffering or blind replay.
- Invalid credentials are actionable and do not trigger endless retries or provider switching.

Verification and evidence:

- Use recorded synthetic protocol events for finalization, close, timeout, malformed message and authentication failures.
- Run a separately enabled synthetic-audio smoke test only with configured credentials; save no secret payloads.
- Test sent-sample interval mapping across queue overflow and reconnect; provider offsets must not assume missing audio was transmitted.

Expected owned areas: `src/Sidecue.Infrastructure/Transcription/`, `tests/Sidecue.Infrastructure.Tests/Transcription/`, `tests/fixtures/providers/`.

### SC-010

**Coordination parent.** Execute one child from [SC-010 work blocks](tasks/SC-010.md). The original obligations below remain the parent completion criteria.

**Connect capture to durable live transcription**

Phase 1. All children require SC-007. Local routing also uses SC-008B and SC-009G. Integrated composition, recovery and the headset run in SC-010A/B/C require full SC-003, SC-007, SC-008, SC-009 and G0.

Scope:

- Wire two capture sources through bounded normalization/transcription channels and transcript persistence.
- Report gaps, queue pressure and persistence failures directly to the session controller.
- Stop capture in RecoveryRequired before the bounded unsaved-text buffer fills.

Acceptance:

- Two-source speech appears live and committed segments survive restart.
- Artificially slow consumers cannot cause unbounded memory growth.
- Disk-full/locked-store failures label unsaved text and pause acquisition rather than claiming a save.

Verification and evidence:

- Replay backpressure and failed writes with a deterministic clock.
- Exercise real headset capture with a network interruption and validate source/epoch labels.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `src/Sidecue.Application/Capture/`, `src/Sidecue.Application/Transcripts/`, `tests/Sidecue.Application.Tests/Pipeline/`, `docs/evidence/SC-010/`.

### SC-011

**Coordination parent.** Execute one child from [SC-011 work blocks](tasks/SC-011.md). The original obligations below remain the parent completion criteria.

**Build diagnostics and the minimal transcript dashboard**

Phase 1. All children require SC-007. SC-011D uses the local transcript feed from SC-010D. SC-011A/B/C and feature completion require full SC-010.

Scope:

- Add source selection, audio meters, provider readiness, session start/pause/end and a virtualized transcript view.
- Expose recording/capture state and unsaved/degraded states clearly.
- Provide copy/export of committed transcript text.

Acceptance:

- Users can verify each source before starting and tell capture state without inspecting logs.
- Long transcripts do not freeze scrolling or control input.
- An export distinguishes gaps and provisional/incomplete content.

Verification and evidence:

- UI Automation covers source validation, start/pause/end and export.
- Load a long replay and measure dispatcher response; test no-device and denied-permission states.

Expected owned areas: `src/Sidecue.Desktop/Views/Diagnostics/`, `src/Sidecue.Desktop/Views/Session/`, `src/Sidecue.Desktop/ViewModels/`, `tests/Sidecue.Ui.Tests/`.

### SC-012

The standalone [SC-012D start deadline](tasks/SC-012D.md) and [SC-012E finalization deadline](tasks/SC-012E.md) are additional prerequisites of SC-012A. The original task remains the integration and acceptance boundary.

**Coordination parent.** Execute one child from [SC-012 work blocks](tasks/SC-012.md). The original obligations below remain the parent completion criteria.

**Recover interrupted sessions and incomplete endings**

Phase: 1. Dependencies: SC-007, SC-008, SC-010. Required gates: none beyond task dependencies.

Scope:

- Persist lifecycle transitions and recognize unclean shutdowns.
- Implement bounded stop draining with an unresolved tail marker on timeout.
- Allow recovery/explicit export of available committed data without inventing missing audio.

Acceptance:

- A crash returns committed transcript and an Interrupted state.
- Drain timeout marks the transcript incomplete and retained partials provisional.
- Retry/export paths remain available after a failed write without silently replacing user data.

Verification and evidence:

- Kill the test app during capture, commit and stop; reopen and compare committed evidence.
- Simulate provider tail never finalizing and storage unavailability during error reporting.

Expected owned areas: `src/Sidecue.Application/Recovery/`, `src/Sidecue.Infrastructure/Persistence/`, `tests/Sidecue.Infrastructure.Tests/Recovery/`, `docs/evidence/SC-012/`.

### SC-013

**Coordination parent.** Execute one child from [SC-013 work blocks](tasks/SC-013.md). The original obligations below remain the parent completion criteria.

**Validate a two-hour transcription session**

Phase: 1. Dependencies: SC-011, SC-012. Required gates: G0.

Scope:

- Run the integrated meeting loop with synthetic/authorized test speech and real devices.
- Measure latency, memory, gaps, source attribution and recovery through interruptions.
- Resolve discovered pipeline defects before closing the phase.

Acceptance:

- Two-hour run shows bounded non-history memory and responsive pause/hide controls.
- Every injected outage has an explicit observed outcome and no silent transcript corruption.
- Evidence states exact OS/device/provider settings and measured p50/p95 values.

Verification and evidence:

- Exercise USB/default-device changes, network disconnect, overlapping speech, pause and end timeout.
- Inspect logs for secrets, prompts and transcript content.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `docs/evidence/SC-013/`, `tests/Sidecue.Replay.Tests/`, `tools/diagnostics.ps1`.

### SC-014

**Coordination parent.** Execute one child from [SC-014 work blocks](tasks/SC-014.md). The original obligations below remain the parent completion criteria.

**Build versioned profiles and bounded context snapshots**

Phase 2. All children require SC-001 and SC-008D. SC-014D uses SC-014A profiles with frozen synthetic transcripts. SC-014B, SC-014C and feature completion require full SC-008. [Local profile storage](DECISIONS.md#adr-015-local-assistance-profile-storage) and [context sequencing](DECISIONS.md#adr-016-development-on-the-current-windows-pc)

Scope:

- Implement immutable prompt profile versions and live/detailed response settings.
- Assemble recent transcript, source-linked summary and evidence slots under the model token budget.
- Pin transcript revision, profile version and context epoch per request.

Acceptance:

- The saved transcript is unaffected by prompt trimming or clear context.
- Snapshots are immutable and reserve output capacity within configured limits.
- A profile change affects subsequent requests while earlier artifacts retain their original version.

Verification and evidence:

- Test long transcripts, token limits, empty context, profile switching, summary provenance and stale epochs.

Expected owned areas: `src/Sidecue.Application/Context/`, `src/Sidecue.Infrastructure/Profiles/`, `prompts/`, `tests/Sidecue.Application.Tests/Context/`.

### SC-015

**Coordination parent.** Execute one child from [SC-015 work blocks](tasks/SC-015.md). The original obligations below remain the parent completion criteria.

**Implement the streaming generation adapter**

Phase 2. All children require SC-001 and SC-014D. SC-015A/B use a fixture transport. SC-015C and feature completion require full SC-014 and the enabled live-provider run.

Scope:

- Implement the initial OpenAI adapter for text and declared image capability.
- Normalize streaming text, completion, cancellation, failure and available usage events.
- Keep model IDs configurable and provider fallback restricted to explicitly enabled providers.

Acceptance:

- Fake streaming responses and configured live requests use the same application contract.
- Timeouts/authentication/limits return typed failures with bounded retries.
- No raw model reasoning, keys or prompt bodies enter diagnostic logs.

Verification and evidence:

- Contract tests cover partial output, mid-stream failure, cancellation, malformed events and usage absence.
- Use a separately enabled synthetic-prompt provider smoke test and record the selected model/configuration.

Expected owned areas: `src/Sidecue.Infrastructure/Generation/`, `tests/Sidecue.Infrastructure.Tests/Generation/`, `tests/fixtures/providers/`.

### SC-016

The standalone [SC-016A local projection](tasks/SC-016A.md), [SC-016B stream pump](tasks/SC-016B.md), [SC-016C citation check](tasks/SC-016C.md), [SC-016D lifecycle binding](tasks/SC-016D.md) and [SC-016E callback isolation](tasks/SC-016E.md) are additional prerequisites. The original task below remains the integration and acceptance boundary.

**Coordinate cancellation and request priority**

Phase: 2. Dependencies include SC-007, SC-010O, SC-014, SC-015 and the SC-016A through E prerequisites above.

Scope:

- Implement a single foreground request slot with manual priority.
- Cancel/supersede previous requests and reject output with obsolete session, context epoch or request ID.
- Persist completed/cancelled/failed artifact status separately from rendered deltas.
- Integrate SC-015J with the SC-010O meeting scope. Resolve each request's pinned profile through the same foreground pump. Apply the shared transmission limits and revocation at every count and send. Return typed outcomes for SC-018A to display.
- Bound cumulative billable work using the pinned model limits and output reservations, including ambiguous retries. Report unknown usage explicitly.

Acceptance:

- A late response from a prior request cannot overwrite a newer response.
- Clear context and session end invalidate the intended work deterministically.
- Manual requests are not starved by background suggestions or summaries.

Verification and evidence:

- Race tests interleave start, clear, cancellation, completion and out-of-order deltas across two sessions. Include short deltas and verify internal fence checks avoid copying the growing answer while holding the lifecycle lock.
- If reusing the last formatted count, prove request identity and full count-relevant payload equality, including configuration and budgets. Exercise the existing exact-count fallback when any input changes.
- Check the session, context and request fence at the serialized publication boundary. A prior `IsCurrent` check followed by an unsynchronized UI update is insufficient.

Expected owned areas: `src/Sidecue.Application/Assistance/`, `tests/Sidecue.Application.Tests/Assistance/`.

### SC-017

The standalone [SC-017D answer display](tasks/SC-017D.md) is an additional prerequisite of SC-017A; the original acceptance remains unchanged.

**Coordination parent.** Execute one child from [SC-017 work blocks](tasks/SC-017.md). The original obligations below remain the parent completion criteria.

**Integrate the overlay and global commands**

Phase: 2. Dependencies: SC-002, SC-011, SC-016. Required gates: G0.

Scope:

- Replace prototype wiring with a view-model-driven command bar and streamed answer panel.
- Implement customizable hotkeys, explicit interactive/non-activating modes and saved monitor placement.
- Connect clear/hide/pause/end to their distinct application commands.

Acceptance:

- Answers stream without focus theft and the user can enter a question deliberately.
- Hotkey conflicts are reported and disabled bindings work.
- Every auxiliary window follows tested capture-exclusion behavior and has a reliable hide path.

Verification and evidence:

- UI tests cover keyboard-only operation, rapid requests, hide/show and context clear.
- Repeat physical focus and baseline screen-share checks after integrating the actual controls.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `src/Sidecue.Desktop/Views/Overlay/`, `src/Sidecue.Desktop/ViewModels/Overlay/`, `src/Sidecue.Windows/Hotkeys/`, `tests/Sidecue.Ui.Tests/Overlay/`, `docs/evidence/SC-017/`.

### SC-018

The standalone [SC-018D request-shaping block](tasks/SC-018D.md) is an additional prerequisite of SC-018A; the original feature acceptance remains unchanged.

**Coordination parent.** Execute one child from [SC-018 work blocks](tasks/SC-018.md). The original obligations below remain the parent completion criteria.

**Deliver manual meeting actions and usage feedback**

Phase: 2. Dependencies: SC-014, SC-016, SC-017. Required gates: none beyond task dependencies.

Scope:

- Add Ask, Suggest what to say, Follow-up questions and Recap with concise response defaults.
- Add profile selection, optional detailed mode, provider/model status and available usage totals.
- Keep factual support and insufficient-context responses distinct.

Acceptance:

- Each action uses the current snapshot and records its action/profile/model.
- An unclear question does not produce fabricated meeting facts.
- Cancelled/partial answers and unknown usage are labelled accurately.

Verification and evidence:

- Replay short technical and governance-style fictional meetings with rubric-based expected behavior.
- Test missing context, unsupported facts, profile changes and usage values absent from the provider.

Expected owned areas: `src/Sidecue.Application/Actions/`, `src/Sidecue.Desktop/Views/Overlay/`, `prompts/actions/`, `tests/Sidecue.Application.Tests/Actions/`.

### SC-019

**Coordination parent.** Execute one child from [SC-019 work blocks](tasks/SC-019.md). The original obligations below remain the parent completion criteria.

**Select model defaults and validate assistance quality**

Phase: 2. Dependencies: SC-018. Required gates: G1.

Scope:

- Evaluate configured candidate model IDs against fixed synthetic meeting fixtures.
- Record latency/usefulness/cost metadata and select live/detailed defaults by evidence.
- Demonstrate cancellation, focus behavior and context continuity in an end-to-end meeting.

Acceptance:

- Selected models have a recorded configuration and rationale.
- Live/detailed profiles meet stated acceptance rubrics or limitations remain explicit.
- No stale-answer leakage occurs across request/session changes.

Verification and evidence:

- Measure capture/STT/retrieval/model/render stages separately with p50/p95 and test conditions.
- Perform a real Windows meeting demonstration and preserve a redacted evidence report.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `docs/evidence/SC-019/`, `tests/evals/`, `prompts/`, `configuration/model-profiles.json`.

### SC-020

**Coordination parent.** Execute one child from [SC-020 work blocks](tasks/SC-020.md). The original obligations below remain the parent completion criteria.

**Import text documents with stable provenance**

Phase: 3. Dependencies: SC-004, SC-008. Required gates: none beyond task dependencies.

Scope:

- Implement bounded TXT/Markdown/DOCX/text-PDF extraction and chunking.
- Hash sources, version extraction and preserve page/heading/range references.
- Report unsupported scanned PDFs/legacy DOC without executing embedded content.

Acceptance:

- Malformed/oversized imports fail visibly without corrupting prior document versions.
- Equivalent source content has stable identity and chunks retain traceable locations.
- No document text leaks into logs or plaintext side indexes.

Verification and evidence:

- Fixture tests cover headings/tables, Unicode, empty/scanned documents, size limits and parse cancellation.
- Verify imported content and indexes are within encrypted storage.

Expected owned areas: `src/Sidecue.Infrastructure/Documents/`, `tests/Sidecue.Infrastructure.Tests/Documents/`, `tests/fixtures/documents/`.

### SC-021

**Coordination parent.** Execute one child from [SC-021 work blocks](tasks/SC-021.md). The original obligations below remain the parent completion criteria.

**Create versioned embedding and keyword indexes**

Phase: 3. Dependencies: SC-020. Required gates: none beyond task dependencies.

Scope:

- Implement the embedding adapter and encrypted FTS/vector storage.
- Use restartable ingestion jobs and publish a new index generation atomically.
- Store provider/model/dimension/chunking metadata and reject incompatible search vectors.

Acceptance:

- Interrupted indexing never exposes a half-built document version.
- Changing an embedding model or dimensions triggers a separate rebuild.
- Cloud-indexing disclosure matches actual document text sent to the enabled provider.

Verification and evidence:

- Test restart/retry, duplicate imports, model/dimension mismatch, cancellation and atomic switch.
- Assert no plaintext FTS database or vector file is created.

Expected owned areas: `src/Sidecue.Infrastructure/Retrieval/Indexing/`, `src/Sidecue.Infrastructure/Embeddings/`, `tests/Sidecue.Infrastructure.Tests/Indexing/`.

### SC-022

**Coordination parent.** Execute one child from [SC-022 work blocks](tasks/SC-022.md). The original obligations below remain the parent completion criteria.

**Retrieve evidence and validate citations**

Phase: 3. Dependencies: SC-014, SC-021. Required gates: none beyond task dependencies.

Scope:

- Combine FTS/BM25 and exact cosine ranking with reciprocal rank fusion.
- Filter to selected knowledge scope, deduplicate chunks and fit evidence into context budgets.
- Validate returned citation IDs and show source/version/location in the UI.

Acceptance:

- Relevant exact terms and semantic matches can both retrieve evidence.
- Deleted/out-of-scope chunks cannot enter prompts through caches.
- Invented citation IDs are rejected; missing support is visible.

Verification and evidence:

- Use a fixed corpus with expected retrieval cases, permission/scope exclusions, deletions and misleading evidence.
- Evaluate whether cited text supports claims, not only whether IDs exist.

Expected owned areas: `src/Sidecue.Application/Retrieval/`, `src/Sidecue.Infrastructure/Retrieval/`, `src/Sidecue.Desktop/Views/Evidence/`, `tests/evals/retrieval/`.

### SC-023

**Coordination parent.** Execute one child from [SC-023 work blocks](tasks/SC-023.md). The original obligations below remain the parent completion criteria.

**Attach an approved screenshot to one request**

Phase: 3. Dependencies: SC-005, SC-015, SC-016, SC-017. Required gates: G0.

Scope:

- Connect selected-target capture and preview to the assistance request snapshot.
- Include only an explicitly confirmed image and honor provider vision capability.
- Bound and dispose image buffers after completion/cancel.

Acceptance:

- Cancelling preview never uploads the image.
- An image cannot be attached to a different request after cancellation or session change.
- Target closure, capture failure and unsupported vision fail with a usable text-only path.

Verification and evidence:

- Mock transport verifies image absence/presence by request ID.
- Real Windows tests cover target selection, preview, cancellation, resizing and no persistent screenshot artifacts.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `src/Sidecue.Application/ScreenContext/`, `src/Sidecue.Desktop/Views/ScreenPreview/`, `tests/Sidecue.Application.Tests/ScreenContext/`, `docs/evidence/SC-023/`.

### SC-024

**Coordination parent.** Execute one child from [SC-024 work blocks](tasks/SC-024.md). The original obligations below remain the parent completion criteria.

**Generate grounded meeting artifacts through durable jobs**

Phase: 3. Dependencies: SC-012, SC-014, SC-015. Required gates: none beyond task dependencies.

Scope:

- Transactionally enqueue post-meeting generation when finalizing a session.
- Generate summaries, decisions, open questions and action items with transcript references.
- Version generated drafts independently of user edits and make retries idempotent.

Acceptance:

- A failed/restarted job resumes without duplicating artifacts or overwriting edits.
- Unestablished owners/dates stay unassigned and incomplete transcripts remain identified.
- Generated facts refer to supplied finalized evidence.

Verification and evidence:

- Kill/restart around enqueue/claim/commit boundaries; inject generation failures.
- Evaluate unsupported claims, citation validity, missing owners/dates and regeneration after edits.

Expected owned areas: `src/Sidecue.Application/MeetingArtifacts/`, `src/Sidecue.Infrastructure/Jobs/`, `prompts/meeting-notes/`, `tests/Sidecue.Infrastructure.Tests/Jobs/`, `tests/evals/notes/`.

### SC-025

**Coordination parent.** Execute one child from [SC-025 work blocks](tasks/SC-025.md). The original obligations below remain the parent completion criteria.

**Add editable notes and searchable meeting history**

Phase: 3. Dependencies: SC-022, SC-024. Required gates: none beyond task dependencies.

Scope:

- Provide history search, transcript navigation, editable note versions and evidence links.
- Export text/Markdown/transcript formats with explicit destinations.
- Keep large result lists virtualized and indexing off the dispatcher.

Acceptance:

- User edits survive regeneration, restart and export.
- Search results retain meeting/document provenance and do not mix generated claims with transcript quotes.
- Failed export cannot be reported as successfully written.

Verification and evidence:

- UI/integration tests cover edit/version selection, source navigation, large history and export failures.

Expected owned areas: `src/Sidecue.Desktop/Views/History/`, `src/Sidecue.Desktop/Views/Notes/`, `src/Sidecue.Infrastructure/Exports/`, `tests/Sidecue.Ui.Tests/History/`.

### SC-026

**Coordination parent.** Execute one child from [SC-026 work blocks](tasks/SC-026.md). The original obligations below remain the parent completion criteria.

**Implement retention and deletion across derived data**

Phase: 3. Dependencies: SC-021, SC-024, SC-025. Required gates: none beyond task dependencies.

Scope:

- Implement explicit deletion and retention jobs covering transcripts, artifacts, chunks, vectors, FTS, queued jobs and app-managed backups.
- Invalidate relevant in-memory caches and prevent in-flight work from recreating deleted records.
- Explain that exported copies and provider-retained data are separate.

Acceptance:

- Deleted content cannot appear in search, prompt context, regenerated notes or queued work.
- Deletion is recoverable/retryable after interruption without dangling references.
- No secure-erasure or provider-deletion guarantee is invented.

Verification and evidence:

- Test deletion during generation/indexing and restart midway through a retention operation.
- Search every managed representation after deletion and validate cache invalidation.

Expected owned areas: `src/Sidecue.Application/Retention/`, `src/Sidecue.Infrastructure/Persistence/`, `tests/Sidecue.Infrastructure.Tests/Retention/`.

### SC-027

**Coordination parent.** Execute one child from [SC-027 work blocks](tasks/SC-027.md). The original obligations below remain the parent completion criteria.

**Prepare editable follow-up drafts and complete grounded workflow**

Phase: 3. Dependencies: SC-023, SC-025, SC-026. Required gates: G2.

Scope:

- Generate an editable follow-up draft from selected meeting evidence and profile template.
- Support copy/export or draft handoff without automatic sending.
- Validate the full transcript-to-retrieval-to-notes-to-draft workflow.

Acceptance:

- Drafts preserve user corrections and do not invent commitments, owners or dates.
- No message is sent by generating or exporting a draft.
- The grounded workflow passes provenance and deletion checks end to end.

Verification and evidence:

- Use fictional meetings with disputed decisions and missing recipients/dates.
- Verify incomplete transcripts and deleted evidence cannot silently become confident commitments.

Expected owned areas: `src/Sidecue.Application/FollowUps/`, `src/Sidecue.Desktop/Views/FollowUps/`, `prompts/follow-ups/`, `tests/evals/follow-ups/`.

### SC-028

**Coordination parent.** Execute one child from [SC-028 work blocks](tasks/SC-028.md). The original obligations below remain the parent completion criteria.

**Harden audio selection and speakerphone attribution**

Phase: 4. Dependencies: SC-013, SC-019. Required gates: G1.

Scope:

- Add process-tree audio selection with explicit system-audio fallback.
- Evaluate supported AEC capability and speakerphone duplication/overlap behavior.
- Document tested headset/speakerphone boundaries and keep anonymous diarization labels honest.

Acceptance:

- Process capture does not silently widen to all system audio.
- Browser process selection is not represented as guaranteed single-tab capture.
- Speakerphone limitations are measured and user-visible; text deduplication does not discard legitimate speech.

Verification and evidence:

- Physical tests cover speakers/headsets, multiple output devices, simultaneous speech and browser audio from multiple tabs.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `src/Sidecue.Windows/Audio/`, `src/Sidecue.Application/Transcripts/`, `tests/Sidecue.Windows.Tests/Audio/`, `docs/evidence/SC-028/`.

### SC-029

**Coordination parent.** Execute one child from [SC-029 work blocks](tasks/SC-029.md). The original obligations below remain the parent completion criteria.

**Complete device power and sharing compatibility checks**

Phase: 4. Dependencies: SC-017, SC-023, SC-028. Required gates: G0, G2.

Scope:

- Harden sleep/wake, lock/unlock, permissions, Bluetooth transitions, docking and GPU loss.
- Complete supported Teams/Zoom/Meet share-mode coverage on supported Windows Home/Pro builds.
- Update the compatibility matrix with observed limits and retest affected paths.

Acceptance:

- Resume/device transitions preserve session identity while marking new stream epochs and gaps.
- Unknown or failed screen exclusion never displays an unearned protected status.
- All declared supported configurations have observer-side evidence.

Verification and evidence:

- Run the physical Windows matrix across monitor/window sharing, popup/dialog cases, mixed DPI and monitor removal.
- Record exact versions and hardware alongside each result.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `src/Sidecue.Windows/`, `docs/evidence/SC-029/`, `tests/Sidecue.Windows.Tests/`.

### SC-030

**Coordination parent.** Execute one child from [SC-030 work blocks](tasks/SC-030.md). The original obligations below remain the parent completion criteria.

**Finish onboarding accessibility and language behavior**

Phase: 4. Dependencies: SC-025, SC-027. Required gates: none beyond task dependencies.

Scope:

- Add first-run provider/capture setup, clear cloud-processing disclosure and interactive diagnostics.
- Verify keyboard navigation, screen-reader labels, contrast and scalable text.
- Test explicit transcription/output language settings and per-language limitations.

Acceptance:

- A new user can establish working sources and providers without developer tools.
- Core meeting controls and history are operable with keyboard and assistive technology.
- Unsupported language/model combinations are prevented or clearly identified.

Verification and evidence:

- Run clean-profile onboarding and real screen-reader/keyboard checks.
- Use multilingual fixtures and expanded/long localized strings without clipping.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `src/Sidecue.Desktop/Views/Onboarding/`, `src/Sidecue.Desktop/Resources/`, `tests/Sidecue.Ui.Tests/Accessibility/`, `docs/evidence/SC-030/`.

### SC-031

**Coordination parent.** Execute one child from [SC-031 work blocks](tasks/SC-031.md). The original obligations below remain the parent completion criteria.

**Harden signed updates and release installation**

Phase: 4. Dependencies: SC-006, SC-012, SC-026. Required gates: G0.

Scope:

- Implement update checks and safe application only after the session stops.
- Verify signed release artifacts/update source validation and failed-update recovery.
- Check schema compatibility, downgrade handling, data preservation and explicit delete-data behavior.

Acceptance:

- An active meeting cannot be interrupted by automatic update/restart.
- An invalid or untrusted update is rejected.
- Clean install, upgrade, reinstall and uninstall behavior match documented data policy.

Verification and evidence:

- Run clean Windows standard-user install and real signed upgrade with interrupted download/apply scenarios.
- Record certificate/update trust behavior and ensure no credentials enter packages.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `tools/package.ps1`, `packaging/`, `src/Sidecue.Infrastructure/Updates/`, `docs/evidence/SC-031/`.

### SC-032

**Coordination parent.** Execute one child from [SC-032 work blocks](tasks/SC-032.md). The original obligations below remain the parent completion criteria.

**Validate encrypted backup and restore boundaries**

Phase: 4. Dependencies: SC-004, SC-012, SC-026, SC-031. Required gates: none beyond task dependencies.

Scope:

- Implement consistent encrypted database snapshots and same-profile restore.
- Keep key/backups outside the installer root and label original-profile dependency.
- Defer portable passphrase export until independently designed and tested; do not imply DPAPI is portable.

Acceptance:

- A backup captured during activity restores a consistent committed state in the original usable profile.
- Wrong/missing key and lost-profile scenarios fail clearly without plaintext fallback.
- Restore cannot silently replace newer user data or bypass deletion/retention rules.

Verification and evidence:

- Restore snapshots from active WAL, after upgrade and after ordinary reinstall.
- Test absent/corrupt key and backup with an explicit rollback/recovery plan.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `src/Sidecue.Infrastructure/Backups/`, `src/Sidecue.Desktop/Views/Recovery/`, `tests/Sidecue.Infrastructure.Tests/Backups/`, `docs/evidence/SC-032/`.

### SC-033

**Coordination parent.** Execute one child from [SC-033 work blocks](tasks/SC-033.md). The original obligations below remain the parent completion criteria.

**Run soak performance and privacy acceptance**

Phase: 4. Dependencies: SC-027, SC-028, SC-029, SC-030, SC-031, SC-032. Required gates: G3.

Scope:

- Run overnight synthetic/authorized meeting soak and measured performance scenarios.
- Inspect logs/temp/cache/crash behavior for raw audio, screenshots, keys and unintended plaintext.
- Exercise fault injection and address measurable regressions before release.

Acceptance:

- Non-history memory remains bounded, controls stay responsive, and measurements include test conditions.
- Transcript/provider/storage failures are visible and recoverable within documented limits.
- Captured content is absent from automatic diagnostics and app-created raw-media files.

Verification and evidence:

- Measure p50/p95 stage latency and compare to engineering targets with no unsupported marketing claims.
- Run disk-full, network faults, long transcript, deletion during work, cancellation and restart scenarios.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `tools/diagnostics.ps1`, `tests/Sidecue.Replay.Tests/`, `tests/evals/`, `docs/evidence/SC-033/`.

### SC-034

**Coordination parent.** Execute one child from [SC-034 work blocks](tasks/SC-034.md). The original obligations below remain the parent completion criteria.

**Assemble personal release evidence and operating guide**

Phase: 4. Dependencies: SC-033. Required gates: G0, G1, G2, G3.

Scope:

- Compile the supported-environment matrix, resolved risks, remaining limitations and reproducible release checks.
- Verify shipped dependencies/notices, data lifecycle, model configuration and recovery instructions.
- Prepare reviewable release artifacts and release notes; public publishing requires its own authorized action.

Acceptance:

- Every claimed supported scenario points to actual evidence; blocked or untested scenarios remain explicit.
- All personal-release phase gates can be evaluated from recorded results.
- The owner can install/use/recover/update the reviewed build with the documented instructions.

Verification and evidence:

- Run a clean checkout release build and compare manifest/dependency versions to tested artifacts.
- Review package contents, signatures, notices and guide against observed behavior.
- This task requires interactive Windows evidence. A hosted build or mocked API cannot complete that requirement.

Expected owned areas: `docs/evidence/SC-034/`, `docs/RELEASE_READINESS.md`, `docs/USER_GUIDE.md`, `packaging/`.

## Deferred work

The deferred epic list in backlog.json retains the larger product scope. Do not begin these epics merely because a personal-release task is blocked. Calendar/briefs, hosted identity/sync/sharing, organizations/SSO/SCIM, CRM/ATS, billing/coaching, optional local inference and additional platforms each need their own detailed tasks when scheduled. EP-508 retains automatic insights and extended personal modes for a separately scheduled iteration after G2; these are not blockers for the first manual-assistance release.

The first release uses cloud speech/generation/embeddings with configured keys. A local capture path is not a claim of offline AI processing. Optional local inference and additional content converters are not required to complete the initial personal release.

## Evidence record minimum

For each real result, record task ID, commit/build identity, date, test command/procedure, expected and observed behavior, result, environment, remaining limitation and artifact location. Physical Windows checks also record OS edition/build, GPU/driver, device names, meeting client/browser version, sharing mode and observer method. Keep evidence free of secrets and private meeting content.

Use synthetic fixtures for ordinary automated tests. Live provider checks are explicit opt-in commands with configured credentials and known synthetic inputs, not part of default CI.
