# Architecture decision register

Status applies to a design decision, not to implementation or test completion. The user asked us to choose the architecture and prepare this coding package; the following baseline guides implementation. Use [DECISION_RECORD.md](../templates/DECISION_RECORD.md) for a material revision. Record related backlog IDs and test evidence. Do not silently update history.

| ID | Status | Decision | Consequence |
| --- | --- | --- | --- |
| ADR-001 | Baseline | Windows 11 x64; C#/.NET 10; WPF/MVVM | Other platforms need separate capture/UI work; do not build them now |
| ADR-002 | Baseline | Modular application, one process initially | Use boundaries/queues first; add process isolation only for a demonstrated need |
| ADR-003 | Baseline | Separate mic and playback streams | Preserve source, epoch, timing, gaps, and anonymous diarization |
| ADR-004 | Baseline | Replaceable providers; versioned model configuration | No SDK types in domain records, no silent vendor fallback |
| ADR-005 | Baseline | Durable finalized transcript independent of prompt context | Bounded live requests do not discard meeting history |
| ADR-006 | Baseline with native-build gate | SQLCipher-backed SQLite and DPAPI-protected keys | Prove encryption, FTS, migrations, durability, and packaging before product use |
| ADR-007 | Baseline with empirical gate | Documented Windows capture exclusion | Test supported capture paths; no universal invisibility claim |
| ADR-008 | Baseline | Hybrid retrieval with evidence and index generations | Preserve original locations and prevent incompatible vector mixing |
| ADR-009 | Baseline | Explicit actions, cancellation, no general runtime agent | Context is data; sending/automation permissions cannot come from model output |
| ADR-010 | Baseline | Personal desktop before hosted/team product | Defer enterprise infrastructure while retaining clean boundaries |
| ADR-011 | Baseline clarification | User state outside installer RootAppDir | Updates/uninstall cannot unintentionally remove the meeting database/key |
| ADR-012 | Baseline clarification | Native/provider checks require real evidence | Mock tests do not close Windows or quality gates |
| [ADR-013](#adr-013-local-transcript-storage-development) | Adopted | Build the transcript schema and writer against the reviewed local encrypted store | Full SC-004 evidence is required at SC-008C |
| [ADR-014](#adr-014-local-screenshot-prototype-development) | Adopted | Develop the screenshot prototype with the local window policy | Full SC-002 evidence is required at SC-005C |
| [ADR-015](#adr-015-local-assistance-profile-storage) | Adopted | Build profile storage against the reviewed local encrypted store | Store-backed context and SC-014 completion require full SC-008 |
| [ADR-016](#adr-016-development-on-the-current-windows-pc) | Adopted | Develop transcript routing, presentation, context and generation through existing interfaces with synthetic fixtures | Production integration and milestone sign-off require their original external evidence |
| [ADR-017](#adr-017-local-answer-projection-development) | Adopted | Develop a bounded answer-event projection against existing contracts | SC-016 retains all original prerequisites and integration acceptance |
| [ADR-018](#adr-018-local-generation-stream-pump) | Adopted | Connect one synthetic generation stream to the local projection | SC-016 retains lifecycle, priority, durable outcome and publication obligations |
| [ADR-019](#adr-019-local-finalized-segment-lookup) | Adopted | Replace full-history scans with a scoped encrypted-store lookup | SC-010 integration and real-device gates remain unchanged |
| [ADR-020](#adr-020-local-transcript-citation-identity) | Adopted | Reject structured citation IDs outside the frozen transcript request | Full retrieval, claim support and evidence UI remain on SC-022B |
| [ADR-021](#adr-021-versioned-local-action-instructions) | Adopted | Shape manual action requests with versioned product templates | UI, durable history and grounding evaluation remain on SC-018A/C |
| [ADR-022](#adr-022-local-lifecycle-bound-answer-stream) | Adopted | Bind the local answer projection and pump to lifecycle transitions | Provider admission, UI publication and all SC-016 acceptance remain required |
| [ADR-023](#adr-023-local-answer-display) | Adopted | Render bounded synthetic answer snapshots in a reusable WPF view | Runtime integration, complete-answer access and physical overlay evidence remain required |
| [ADR-024](#adr-024-local-durable-start-deadline) | Adopted | Bound an unresolved local durable-start wait while retaining its settlement signal | Real store admission, reconciliation and interruption recovery remain on SC-012A |
| [ADR-025](#adr-025-local-finalization-deadline) | Adopted | Bound an unresolved local durable-finalization wait while retaining its settlement signal | Real store recovery fencing and reconciliation remain required |
| [ADR-026](#adr-026-local-asynchronous-context-fitting) | Adopted | Fit frozen transcript requests with bounded synthetic asynchronous counts | Real provider counting, consent and request fencing remain required |
| [ADR-027](#adr-027-local-formatted-context-counting) | Adopted | Count fitted requests with the existing OpenAI formatter and shared bounded transport in synthetic tests | Real consent, send fencing, error presentation and live verification remain required |
| [ADR-044](#adr-044-session-ownership-and-delivery-boundaries) | Adopted | Give the meeting scope, durable journal, display subscriber and provider request distinct ownership | Prove Start-to-reopen on the development PC and retain the live integration gates |

## ADR-013 Local transcript storage development

Adopted November 27, 2026. SC-008 originally required all of SC-004 before any schema work could start. The reviewed SQLCipher binary and DPAPI-backed store already passed local restart, live-WAL and interrupted migration checks on Windows. These results support development against a disposable database containing synthetic records. [Storage adapter evidence](evidence/SC-004B/2026-11-09.md) and [durability preflight](evidence/SC-004C/2026-11-10-preflight.md)

SC-008A and then SC-008B may use that exact binary for local development and focused tests. SC-008C requires full SC-004 completion, including the independent clean Windows run. A failure there must be resolved before SC-008 can close. If it requires a different binary or a change to the store, repeat the affected schema and writer checks against the corrected configuration. Packaging still requires SC-004 and live integration still requires SC-008 and G0.

## ADR-014 Local screenshot prototype development

Adopted November 27, 2026. SC-002B established the local window policy and SC-002G exercised real foreground retention with a synthetic target. SC-005D can use synthetic pixels to prove preview consent and frame ownership. The selected-target prototype and resource handling can then be developed locally against the implemented window policy. [Window policy evidence](evidence/SC-002B/2026-11-06.md) · [Foreground evidence](evidence/SC-002G/2026-11-27.md)

SC-005E exercises picker dismissal from the local prototype on one display. SC-005C still requires all of SC-002 and the physical screenshot matrix. SC-005 cannot close until that evidence exists. If overlay verification changes the window policy, repeat the affected preview and picker checks with the corrected policy. Request-scoped screenshot integration still belongs to SC-023 and its existing prerequisites.

## ADR-015 Local assistance profile storage

Adopted November 28, 2026. SC-014A stores profile settings by version without reading transcript content. SC-008B provides the encrypted migration chain and serialized writer. SC-008D demonstrated rollback and recovery against the reviewed native candidate. Use that exact candidate with disposable synthetic data to implement and test the profile migration and store locally. [Writer evidence](evidence/SC-008B/2026-11-27.md) · [Interruption evidence](evidence/SC-008D/2026-11-27.md)

SC-014B and SC-014C retain full SC-008 as an explicit prerequisite, so they and the SC-014 parent remain pending until clean-environment and transcript proof are complete. If that proof requires a different native binary or storage behavior, repeat the affected profile migration and storage tests. Profile code does not enter application startup or provider integration in SC-014A.

## ADR-016 Development on the current Windows PC

Adopted December 2, 2026. The selector had exhausted its eligible tasks while a physical display check, a USB headset run, independent Windows storage verification and a configured Deepgram run were pending. The application already has capture and transcriber interfaces, a receipt-based session store, a lifecycle coordinator, a transcript projection and versioned assistance profiles. Each can accept synthetic input on the development PC. [Lifecycle evidence](evidence/SC-007/2026-11-10.md), [transcript writer](evidence/SC-008B/2026-11-27.md), [speech projection](evidence/SC-009G/2026-12-02.md) and [profile storage](evidence/SC-014A/2026-11-28.md)

Use those interfaces to build the product path once. Inject synthetic capture, transport or storage at its boundaries in tests. SC-010D/E/F develop bounded routing, lifecycle fences and recovery. SC-011D consumes the published transcript in a WPF test host. Independently, SC-014D assembles transcript-only context from frozen inputs. SC-015A/B use that context to exercise the generation adapter locally. Fixtures stay in test code. This changes sequencing only and requires no runtime mode, schema migration or new provider.

SC-010A/B/C still require G0 and full capture, storage, lifecycle and speech prerequisites. SC-011A/B/C require full SC-010. SC-014B/C require full SC-008, including the independent Windows evidence retained under ADR-013 and ADR-015. SC-015C requires full SC-014 and an explicitly enabled live test. All five phase gates retain their original evidence. If a real adapter or environment disproves a fixture assumption, correct the shared path and rerun the affected fixture and integration case before closing its feature. The [implementation plan](IMPLEMENTATION_PLAN.md#development-on-the-current-windows-pc) maps each local block to its integration work.

## ADR-017 Local answer projection development

Adopted December 3, 2026. The local blocks in ADR-016 are complete and the remaining verification prerequisites still require physical input, an independent Windows environment or a configured provider. SC-007 supplies lifecycle and request-fence contracts; SC-014D supplies frozen synthetic snapshots; SC-015B supplies normalized generation events. Their local evidence supports developing a bounded in-memory answer projection without contacting a provider or an encrypted store. [Lifecycle evidence](evidence/SC-007/2026-11-10.md) · [Context evidence](evidence/SC-014D/2026-12-03.md) · [Generation evidence](evidence/SC-015B/2026-12-03.md)

SC-016A is a standalone prerequisite that serializes activation, invalidation and synthetic event projection. SC-016 retains its original SC-007, SC-014 and SC-015 prerequisites, scope, acceptance and validation, and also depends on SC-016A. It owns connecting the projection to the actual lifecycle, cancellation, priority, durable outcomes and the serialized UI publication boundary. No phase gate or external verification requirement changes. If integration reveals a mismatch between the projection and actual lifecycle/provider semantics, correct the shared component and repeat the affected tests before closing SC-016. No user data migration or runtime feature flag is required.

## ADR-018 Local generation stream pump

Adopted December 3, 2026. SC-014D supplies immutable synthetic snapshots, SC-015B supplies the provider interface and normalized stream adapter, and SC-016A supplies a bounded event projection. Their local evidence supports implementing one shared stream-pump path using synthetic provider fixtures. [Context evidence](evidence/SC-014D/2026-12-03.md) · [Generation evidence](evidence/SC-015B/2026-12-03.md) · [Projection evidence](evidence/SC-016A/2026-12-03.md)

SC-016B is a standalone prerequisite of SC-016. It connects the existing contracts for one request and bounds cancellation and cleanup; it does not authorize provider access or claim lifecycle/UI synchronization. SC-016 retains its original SC-007, SC-014 and SC-015 prerequisites and all original acceptance and verification, plus SC-016A/B as prerequisites. It owns manual priority, authoritative lifecycle fencing, durable status and serialized UI publication. No phase gate or external evidence requirement changes. If real integration exposes an incompatible provider or lifecycle assumption, correct the shared pump and repeat the affected tests. No user data migration or runtime mode is required.

## ADR-019 Local finalized-segment lookup

Adopted December 3, 2026. SC-010D retires finalized projections and rereads the complete session history when a later partial needs a replay fence. This grows with meeting history. SC-008B already provides the reviewed local encrypted writer, whose schema has a unique source/epoch/segment index, and SC-010F supplies the recovery wrapper. Their synthetic local evidence supports replacing that scan before production composition. [Pipeline evidence](evidence/SC-010D/2026-12-02.md) · [Writer evidence](evidence/SC-008B/2026-11-27.md) · [Recovery evidence](evidence/SC-010F/2026-12-02.md)

SC-010G uses the reviewed local SQLCipher binary and synthetic records to implement and test a targeted lookup on the shared production path. The lookup also returns the consistent session version needed by recovery. SC-010A adds SC-010G as a prerequisite but retains all original capture, storage, speech and G0 requirements; SC-010B/C and all phase gates retain their original acceptance and evidence. No schema migration or user data migration is planned. If the clean-machine or integration verification changes storage behavior or the selected binary, repeat the affected lookup and pipeline checks before closing SC-010.

## ADR-020 Local transcript citation identity

Adopted December 3, 2026. SC-014D supplies immutable transcript-only request snapshots with request-local citation IDs. SC-016B consumes provider answer events but treats their citation references as unverified reports. The completed local paths support checking those structured IDs against the exact supplied transcript without a live provider, retrieval index or UI. [Context evidence](evidence/SC-014D/2026-12-03.md) · [Stream evidence](evidence/SC-016B/2026-12-03.md)

SC-016C adds that identity check to the shared stream path and is an additional prerequisite of SC-016 and SC-022B. Those tasks retain their original dependencies, scope, acceptance and verification; SC-022B must extend the check when snapshots gain document or other evidence types. Membership does not establish whether evidence supports a claim, and this step does not parse inline citation text. No phase gate, external evidence requirement, schema or user-data migration changes. If real integration changes request or evidence semantics, update the shared check and repeat affected tests.

## ADR-021 Versioned local action instructions

Adopted December 3, 2026. SC-014D supplies immutable transcript-only snapshots and SC-015B formats the same OpenAI input for token counting and generation. The current request contract names Ask, Summarize and NextSteps but does not distinguish Suggest what to say from Follow-up questions, and the formatted request has no dedicated trusted action instruction. Synthetic local checks can establish request shaping without claiming a model follows it. [Context evidence](evidence/SC-014D/2026-12-03.md) · [Generation evidence](evidence/SC-015B/2026-12-03.md)

SC-018D adds the two distinct action values at the end of the existing enum, keeps current numeric values and source call sites compatible, pins a positive action-template version in the request and embeds versioned product templates from `prompts/actions/`. The constructor signature changes, so dependent binaries must be rebuilt together. The adapter rejects versions it cannot resolve before contacting a provider. Action instructions share the exact count/generation input; untrusted meeting content remains separate. The existing request contract is not yet durably stored, so no user-data migration is needed for this local step. Future versions must not change the meaning of a previously shipped template version. SC-018A/C retain all original dependencies and acceptance, including profile-template semantics, durable action/profile/model/template records, insufficient-context UX and factual grounding evaluation. No phase gate, live-provider requirement or supported-platform claim changes.

## ADR-022 Local lifecycle-bound answer stream

Adopted December 3, 2026. The existing lifecycle, bounded answer projection, synthetic stream pump and request-local citation checks have passed their local tests, but the projection is not yet synchronized with authoritative Clear, End or request replacement. Their completed local contracts support binding these components with synthetic providers on the current Windows PC. [Lifecycle evidence](evidence/SC-007/2026-11-10.md) · [Stream evidence](evidence/SC-016B/2026-12-03.md) · [Citation evidence](evidence/SC-016C/2026-12-03.md)

SC-016D is an additional standalone prerequisite of SC-016. SC-016 retains all original dependencies, acceptance, verification and phase gates, including actual provider-send admission, UI publication, priority and durable status. This local binding does not prove those boundaries. If integration changes lifecycle or provider semantics, correct the shared path and repeat the affected tests. No user-data migration or runtime mode is needed.

## ADR-023 Local answer display

Adopted December 3, 2026. The transcript view has a tested WPF dispatcher host and the answer projection supplies bounded synthetic snapshots, including explicit terminal states. Their local evidence supports a reusable answer display without a live provider or integrated overlay. [Transcript view evidence](evidence/SC-011D/2026-12-02.md) · [Answer binding evidence](evidence/SC-016D/2026-12-03.md)

SC-017D is a standalone prerequisite of SC-017A. The preview caps rendered text and labels truncation; SC-017A must provide access to the complete answer. A serialized test feed does not prove lifecycle-to-UI publication fencing or physical focus behavior. SC-016, SC-017A and SC-017C retain their original dependencies, acceptance and verification, including G0 and observer-side checks. If real integration changes event or display semantics, update the shared view and repeat affected checks. No user-data migration or provider access is required.

## ADR-024 Local durable-start deadline

Adopted December 3, 2026. The lifecycle currently waits indefinitely for an initial durable write while holding its command gate. A concurrent End fences acquisition but can remain pending indefinitely. The lifecycle and synthetic recovery effects support a bounded local correction without changing durable storage or contacting a provider. [Lifecycle evidence](evidence/SC-007/2026-11-10.md) · [Recovery evidence](evidence/SC-010F/2026-12-02.md)

SC-012D is a standalone prerequisite of SC-012A. A finite deadline enters recovery without claiming that an ambiguous write stopped or failed; the owner must retain storage resources until the exposed settlement signal and reread durable state. A late write may still commit. SC-012A retains all original dependencies, acceptance and verification, including actual store admission/fencing and interruption recovery. No phase gate or real-environment evidence requirement changes. No user-data migration is required; dependent binaries must rebuild if the lifecycle constructor surface changes.

## ADR-025 Local finalization deadline

Adopted December 5, 2026. The lifecycle bounds capture drain and, after SC-012D, the initial durable-start wait, but still awaits the returned finalization task without a deadline. A noncooperative synthetic finalization can therefore keep End pending indefinitely. The completed lifecycle and recovery interfaces support a local correction without a real database or provider. [Lifecycle evidence](evidence/SC-007/2026-11-10.md) · [Start deadline evidence](evidence/SC-012D/2026-12-05.md)

SC-012E is a standalone prerequisite of SC-010B and SC-012A. A deadline enters recovery without claiming that an ambiguous write stopped or failed; storage resources and other outstanding effects must remain available until settlement and durable state must be reread. The finalization invocation retains its existing nonblocking admission contract under the recovery fence. SC-010B and SC-012A/B retain their original prerequisites, acceptance and verification. No phase gate, real-environment evidence requirement or user-data migration changes.

## ADR-026 Local asynchronous context fitting

Adopted December 5, 2026. SC-014D builds immutable transcript-only snapshots using a synchronous test counter; SC-015A counts asynchronously with the provider and rejects an oversized request instead of rebuilding it. The completed local contracts support fitting a frozen synthetic snapshot without contacting a provider or changing durable history. [Context evidence](evidence/SC-014D/2026-12-03.md) · [Generation evidence](evidence/SC-015B/2026-12-03.md)

SC-014E is a local child and prerequisite of SC-014B. SC-014B/C and SC-016 retain their original dependencies, acceptance and verification. Actual counting can transmit context, potentially more than once, and needs explicit provider enablement, exact-format/profile matching, send admission and stale-request fencing before integration. Nonadditive counts mean bounded selection cannot claim an optimal subset. No external evidence requirement, phase gate or user-data migration changes.

## ADR-027 Local formatted context counting

Adopted December 5, 2026. SC-014E fits frozen transcript snapshots using an injected asynchronous counter; SC-015B supplies a configured OpenAI adapter and bounded transport. The completed paths support testing formatter parity and shared admission with synthetic inputs without contacting a provider. [Fitting evidence](evidence/SC-014E/2026-12-05.md) · [Generation evidence](evidence/SC-015B/2026-12-03.md)

SC-015D is an additional child and prerequisite of SC-014B and SC-015C. Their original dependencies, scope, acceptance and verification remain intact. The counter is internal and is not wired to Desktop. A real count transmits context, possibly repeatedly; product integration must enforce explicit provider enablement, trusted profile identity, bounded overall transmission/cost, actual send admission, stale-result fencing and typed errors. No phase gate, external evidence requirement or user-data migration changes.

## Selections to resolve during implementation

These are expected engineering work, not reasons to stop and ask routine confirmation.

| Selection | Required evidence | Resolution point |
| --- | --- | --- |
| Exact SDK/package pins and Windows build matrix | Supported official releases, reproducible restore/build, dependency notices | Bootstrap and phase-0 tasks |
| SQLCipher distribution | Native version, encryption/FTS tests, redistribution suitability, update provenance | Encryption proof; keep dependent data features blocked if unresolved |
| Live/detailed model IDs and STT configuration | Repeatable latency/quality results, enabled provider capabilities | Provider evaluation tasks |
| Native audio wrapper gaps | Working process/endpoint capture, device transitions, source timing | Capture proof |
| UI styling library or custom resources | WPF accessibility, focus, DPI, and overlay behavior | Minimal shell then UX task |
| Signing setup | Trusted release signing and verification evidence | Release engineering; do not invent or commit credentials |
| Product source license | Owner's selected distribution intent | Before any public source release; does not block local implementation |

The owner has not asked this package to publish a repository, purchase infrastructure, or choose a legal distribution license. Complete local preparation and keep any genuinely necessary external decision concrete.

## Research record

SC-000's reviewed build/test versions and exact CI pins are recorded in [DEPENDENCIES.md](DEPENDENCIES.md). Native/provider selections remain with their owning tasks. The initial static shell postpones the MVVM toolkit dependency until changing UI state needs it; the selected architecture is unchanged.

The pinned comparison revisions and official references are in [Architecture_v0.1.txt](../source/Architecture_v0.1.txt). They explain the design, not authorization to copy another project's source. Recheck temporal API/package claims when implementing. Record the URLs, access date, actual selected versions, and tested compatibility in the task evidence.

## ADR-028: Local typed counting failures

**Status:** Accepted, December 5, 2026.

SC-015D exposed a known integration gap: the frozen-context fitter reduces all counter failures to a generic outcome even though its configured OpenAI counter classifies provider failures. SC-015E closes that local contract gap with synthetic checks and content-free, provider-independent categories. The existing follow-up on SC-014B continues to own user-facing handling.

This does not authorize remote transmission or change parent acceptance, external verification or gates. SC-014B/C and SC-016 retain consent, trusted profile provenance, bounded total transmission and cost, admission and stale-result fencing. SC-015C retains its separately enabled live-provider verification. Existing callers adapt to the new structured category; no persisted data migration is required.

## ADR-029: Local gap provenance

**Status:** Accepted, December 5, 2026.

SC-014B tracks missing source, time and reason provenance for known transcript gaps. SC-014F preserves bounded details locally in synthetic frozen and fitted snapshots while retaining the existing total count. It clips gaps at the Clear boundary and explicitly reports details omitted by its cap. This extends immutable context contracts and requires consumers to rebuild; no persisted data migration is needed.

At SC-014F, provider requests remained unchanged and received only the gap count. SC-015F subsequently adds bounded formatted gap details. SC-014B retains actual-store integration and trusted source provenance. SC-014B/C and SC-016 retain trusted provenance, consent and lifecycle fencing. Original acceptance, verification and gates are unchanged.

## ADR-030: Formatted gap provenance

**Status:** Accepted, December 5, 2026.

SC-014B tracks provider-facing gap details, and SC-014F made bounded details available locally. SC-015F adds scoped gap metadata to the existing formatted request and makes both assembly and provider counting account for it. Source labels are request-local and offsets relative to the Clear boundary; persistent identifiers are not sent. A full detail set that cannot fit fails or exhausts explicitly.

This changes request formatting and the synchronous counter interface; implementations must rebuild and count gap details, and no persisted data migration is required. It does not authorize transmission. SC-014B/C and SC-016 retain actual-store provenance, consent, total transmission policy and send/stale fencing. SC-015C retains live verification; all parent acceptance and phase gates remain unchanged.

## ADR-031: Local full-answer navigation

**Status:** Accepted, December 5, 2026.

SC-017A tracks access to full answers beyond the bounded SC-017D preview. SC-017E adds bounded page navigation to the reusable view using synthetic snapshots and WPF dispatcher tests. It remains a standalone prerequisite so no unfinished parent dependency or G0 verification is bypassed.

SC-017A retains actual overlay composition and authoritative UI publication, SC-016 retains lifecycle/send fencing, and SC-017C retains physical focus and observer-side sharing verification. Original acceptance and gates remain unchanged. No persisted data migration is needed.

## ADR-032: Request-local source labels

**Status:** Accepted, December 5, 2026.

SC-014B tracks the missing relationship between transcript and gap sources. SC-015G uses one anonymous per-request label map for finalized transcript, provisional text and gaps. Labels follow logical audio source IDs across reconnects, but the durable IDs and speaker identifiers are not sent. Labels may change between fitted candidates; the final candidate is counted and streamed with the same formatting.

This extends the provider request format and requires its label overhead to be counted. It does not authorize transmission or require a stored-data migration. SC-014B/C and SC-016 retain trusted store provenance, consent, total transmission policy and send/stale fencing. SC-015C retains live-provider verification and all gates remain unchanged.

## ADR-033: Local WPF test-host isolation

**Status:** Accepted, December 6, 2026.

SC-017D and SC-017E recorded intermittent combined WPF test timeouts. The observed shell and transcript test hosts can report completion before their dispatcher threads shut down, and the two classes may run concurrently. SC-017F serializes the affected answer, transcript and shell classes and waits for dispatcher shutdown. This is a targeted mitigation; neither overlap nor the timeout root cause has been proven.

SC-017A retains integrated UI verification, recurrence investigation and any broader test-host work. A timed-out test may still leave a hung background STA thread. Existing production acceptance, physical focus and sharing evidence, and all gates remain unchanged.

## ADR-034: Local stored context

**Status:** Accepted, December 6, 2026.

SC-014B requires exact-cutoff assembly from committed transcript and pinned profile versions. SC-014G tests a narrowly scoped store-backed transcript-only assembler against the existing interfaces and reviewed local encrypted store, using synthetic inputs. It validates contiguous history and constructs the requested prefix without changing durable data. This advances local integration without claiming clean-Windows validation or production readiness.

At SC-014G, the store read full history before slicing and could not distinguish a missing session from empty history. SC-014H subsequently adds a direct cutoff reader and session-existence check; fixed resource bounds remain on SC-014B. SC-014B/C and SC-016 retain lifecycle authority, transient partials, consent and stale/send fencing. Original acceptance and gates remain unchanged; no persistent schema migration is introduced.

## ADR-035: Local cutoff reads

**Status:** Accepted, December 6, 2026.

SC-014G reads all committed transcript payloads before selecting a cutoff and cannot distinguish an absent session from an empty one. SC-014H introduces an exact-prefix reader and connects it to the local assembler. One transaction checks session existence, indexed structural count and latest commit, and reads only the requested payload prefix. It does not inspect later payloads; SC-010B retains full-history integrity checks on open and recovery.

This changes the assembler's store interface and requires consumers to rebuild, without a schema migration. At SC-014H, prefix size and payload sizes remained uncapped. SC-014I subsequently adds fail-closed ceilings; SC-014B retains a paged or streaming selection design for larger sessions. Production lifecycle authority, consent, stale/send fencing, clean-Windows evidence and original parent/gate requirements remain unchanged.

## ADR-036: Cutoff-read safety limits

**Status:** Accepted, December 6, 2026.

SC-014H reads an exact prefix but does not cap retained input. SC-014I fails closed above 4,096 entries or 4 MiB of encoded variable fields, using lower caller-supplied limits when requested. It does not truncate durable records or describe an oversized valid session as corrupt. The entry cap aligns with SC-014E's fitter entry limit; the initial byte cap is a conservative local safety ceiling, not a measured performance target.

The reader uses SQLite `octet_length` on stored columns to measure bytes, including embedded NULs; SQLite documents its behavior in the [core functions reference](https://sqlite.org/lang_corefunc.html#octet_length) and introduced it in [3.43.0](https://www.sqlite.org/releaselog/3_43_0.html). SC-004A recorded the reviewed binary as SQLite 3.54.1; SC-006A must verify the actual packaged binary supports the function. The test checks the reviewed local binary. Limits bound encoded input and record count, not exact managed heap, SQLite native memory or full-index audit time.

Valid larger sessions will fail explicitly until SC-014B implements paged or streaming selection and user-facing capacity handling. This does not satisfy the original long-meeting acceptance, modify stored transcript history, prove clean-Windows compatibility or change gates.

## ADR-037: Bounded local transcript pages

**Status:** Accepted, December 6, 2026.

SC-014I rejects an entire oversized prefix, so SC-014J adds a separately bounded page read as a foundation for long-session context selection. A page has its own consistent transaction and preserves commit order through a fixed cutoff. A full page ends before an over-budget entry; an entry too large to fit alone fails explicitly. The existing all-or-nothing reader remains unchanged.

Separate page reads do not establish one consistent database snapshot for a traversal, including concurrent deletion or recovery. SC-014B must establish traversal consistency, resolve amendments and Clear boundaries, account for omissions and integrate production lifecycle and capacity handling before claiming long-meeting acceptance. No gate, clean-Windows evidence or original acceptance is changed.

## ADR-038: Bounded encrypted read snapshots

**Status:** Accepted, December 6, 2026.

SC-014J pages use separate transactions, which cannot alone prove a consistent traversal. SC-014K adds a separately keyed read connection and a single transaction for each admitted page snapshot, keeping it off the serialized transcript writer. SQLite [documents WAL read snapshots and checkpoint interaction](https://www.sqlite.org/wal.html#concurrency); readers can retain WAL pages, so snapshot admission and lifetime must be bounded and cleanup automatic. A deferred transaction only acquires its read view on first access, as described in the [transaction documentation](https://www.sqlite.org/lang_transaction.html).

The deadline prevents further use and initiates cleanup, but a native database operation already in progress may delay disposal; it is not a hard upper bound on I/O or WAL size. This primitive is not wired into context assembly. SC-014B retains traversal integration, selection, amendments, Clear, omission accounting, lifecycle authority and original long-meeting acceptance. Clean-Windows evidence and all gates remain unchanged.

## ADR-039: Bounded reduction of transcript pages

**Status:** Accepted, December 6, 2026.

SC-014K makes a consistent paged read possible, but the existing context assembler requires the complete committed prefix in memory. SC-014L reduces one snapshot into the latest scoped revisions and bounded gap provenance while retaining original commit IDs, exact cutoff and Clear boundary. Its reduced result is a separate type; it must never be presented as a full `SessionSnapshot`. Latest revisions are resolved before Clear filtering so an older revision cannot reappear.

The reducer bounds retained segments and variable-sized text and speaker/timing metadata, and fails explicitly when capacity is exceeded. A single bounded page coexists with the projection; total scanned input, exact heap, SQLite native memory and execution time are not bounded by those retained-input limits. Amendment-heavy histories may exceed 4,096 commits while still fitting, but valid histories with too many distinct or large retained segments still fail. SC-014B retains assembly integration, lifecycle fencing, consent and general long-meeting acceptance; all gates remain unchanged.

## ADR-040: Local context assembly from reduced pages

**Status:** Accepted, December 6, 2026.

SC-014L provides bounded reduced evidence but cannot itself produce a request context. SC-014M connects that input and a pinned profile to the same transcript-only selection and synthetic counting logic used by the full-history path. The reduced input remains distinct from a complete `SessionSnapshot`; the exact session, cutoff and Clear boundary are checked. The snapshot is released before counting.

This local path does not authorize sending data, establish production lifecycle or stale-result fencing, or prove general long-meeting support. Its synchronous counter can be invoked repeatedly and must not be used as a remotely transmitting counter without the consent, cost and admission controls retained by SC-014B/C and SC-016. SC-014L retained-input caps, snapshot deadline and external phase gates remain intact.

## ADR-041: Asynchronous fitting for paged local context

**Status:** Accepted, December 6, 2026.

SC-014M assembles paged context with a synchronous synthetic counter; SC-014E can fit a frozen candidate using a bounded number of asynchronous counts. SC-014N connects those local components using a private, explicitly unmeasured candidate and a pinned profile. Only a candidate measured by the asynchronous fitter can be returned as fitted. The snapshot is released before any counter work.

This synthetic path does not authorize provider transmission or establish lifecycle authority, stale/send fencing, production composition or general long-meeting support. SC-014B/C and SC-016 retain those duties, including bounding remote transmissions and cost. SC-014L input caps, the fitter's limits and all original gates remain intact.

## ADR-042: Verify the paged formatted-generation seam

**Status:** Accepted, December 6, 2026.

SC-014N fits paged store evidence with synthetic asynchronous counters, while SC-015D tests the configured OpenAI formatter against a supplied frozen snapshot. SC-015H verifies those components together using a disposable encrypted store and fake transport. It checks the final counted candidate against the fake generation request without adding a production factory or exposing the internal counter.

This evidence uses no provider network or credentials and does not establish live-provider behavior, consent, lifecycle/send fencing, provider quality or general long-meeting acceptance. SC-014B/C, SC-015C and SC-016 retain those obligations, and original gates remain intact.

## ADR-043: Explicit provisional text in paged context

**Status:** Accepted, December 6, 2026.

SC-014O extends the local paged asynchronous context path to accept one caller-supplied immutable partial revision only with explicit per-call inclusion. It reuses existing Clear-boundary checks, finalized-segment deduplication, provisional labelling and asynchronous fitting. The original no-partial call remains unchanged; partial text is not persisted.

The supplied revision is not proof of current live projection, approved audio provenance or lifecycle authority. SC-014B/C and SC-016 retain those checks, provider consent, stale/send fencing and production composition. Retained-input limits, general long-meeting acceptance and all original gates remain unchanged.

## ADR-044 Session ownership and delivery boundaries

Adopted December 8, 2026 for planned implementation. The first milestone is a two-source meeting whose committed transcript and end status can be reopened. The current five projects already put the Windows, provider and SQL implementations behind the Application boundary. The integration problem is deciding who owns a meeting, a durable write, a displayed row and a transmission when they run at different speeds. [Assessment evidence](evidence/planning/2026-12-08-architecture.md)

**One owner for a meeting.** Desktop creates a session scope using the existing lifecycle coordinator. The coordinator controls Start, Pause, Resume, Clear and End. The scope owns the clock, capture leases, run tasks and settlement of admitted effects. The encrypted store lives at application scope so an individual view or late callback cannot close it. Before store shutdown or reuse after an ambiguous operation, fence new work, observe outstanding operations and reconcile by durable identity. A timed-out wait can still be followed by a committed write. Preserve the existing split between immediate fencing and asynchronous cleanup. [Lifecycle contracts](../src/Sidecue.Application/Sessions/SessionLifecycleContracts.cs) and [capture effects](../src/Sidecue.Application/Transcripts/TranscriptCaptureEffects.cs)

**Put both ends of the meeting on the same writer.** Tests currently seed session, timeline and stream rows with SQL. Start will register immutable settings and identity through the existing serialized writer. The session assigns and registers distinct speech epochs for each logical source on device reopen or provider reconnect. It retains the mapping to the originating capture epoch, confirmed send intervals and timeline. Equality of adapter counters cannot identify that relationship. At End, the writer commits final state, actual completeness and one pending summary job pinned to the transcript, profile/template and output kind. Claiming or executing that job comes later. Equivalent retries return the original durable result. A recovery fence must reject queued work that has lost authority. Any necessary schema changes append checksummed migrations and preserve earlier encrypted histories. [Schema](../src/Sidecue.Infrastructure/Persistence/TranscriptSchema.cs), [fixture setup](../tests/Sidecue.Infrastructure.Tests/Transcripts/SqliteSessionStoreTests.cs#L218) and [End contract](DATA_AND_RECOVERY.md#normal-end-and-unfinished-tails)

**Let the display fall behind safely.** The current pipeline awaits its publisher before writing a final. The existing dashboard publisher waits for the WPF dispatcher. A direct connection would put foreground rendering time on the path to saving speech. Use a bounded, nonblocking presentation feed in production. Coalesce provisional changes by source, epoch, segment and revision, preserving retractions. Advance a per-session high-water mark only on a validated receipt. An observer holds its own applied cursor and catches up on finals, amendments and gaps from the encrypted journal. Keep bounded unsaved text and recovery status available while the journal is inaccessible. Retain the existing awaited observer for callers that depend on its ordering. [Pipeline](../src/Sidecue.Application/Transcripts/TranscriptPipeline.cs#L294) and [dashboard](../src/Sidecue.Desktop/ViewModels/TranscriptDashboardViewModel.cs#L72)

**Use the journal for different read needs.** Dashboard scrollback needs bounded pages. Context needs the latest eligible revision **as of the request cutoff**, with Clear applied after amendment resolution. Recovery also needs integrity checking. Use existing indexes and bounded read snapshots first, close them before waiting for rendering or a provider, and group recovered history by timeline before comparing offsets. The current reducer retains one entry per segment and caps the segment count at 4,096. Raising that cap postpones exhaustion. A maintained projection or new index adds migration and rebuild work. Introduce one only if a representative long journal and query evidence show the existing layout cannot meet its acceptance checks. [Reducer](../src/Sidecue.Application/Context/TranscriptPageReducer.cs) and [limits](../src/Sidecue.Application/Context/TranscriptReductionLimits.cs)

**Make every generation-provider transfer belong to a request.** SC-014B/C choose and pin permitted evidence locally. The configured provider can see a candidate during token counting even if a later fit omits some of it. The existing fake-transport integration sends four transcript entries for one count, two for the next, then repeats the two-entry count before streaming. SC-015J supplies a common admission check for counts, generation and retries. SC-016 binds it to the active session, context epoch, request, evidence scope, pinned profile/model and enabled destination. Every submission after credential resolution or backoff consumes the same attempt and encoded-byte budget. Order the local transport handoff against revocation, keep lifecycle locks free of external callbacks and network waits, and reject subsequent attempts after revocation. Already submitted data cannot be recalled. Pause and Hide preserve approved generation. SC-018A connects user settings and credential resolution. [Formatter integration](../tests/Sidecue.Infrastructure.Tests/Generation/OpenAiPagedContextIntegrationTests.cs#L67) and [HTTP handoff](../src/Sidecue.Infrastructure/Generation/OpenAiResponsesTransport.cs#L110)

Keep one foreground pump per session. Resolve the pinned profile and model per request and share transport capacity through cleanup when a profile changes. For wholly identical requests, SC-016 may reuse the formatter's exact final measurement if it is bound to the same request, configuration, full count-relevant payload and limits. Changing evidence, action, schema, image or model invalidates it. Each new send still requires current authorization. The existing exact-count path remains the fallback. [Configured adapter](../src/Sidecue.Infrastructure/Generation/OpenAiConfiguredProvider.cs) and [lifecycle pump](../src/Sidecue.Application/Sessions/SessionLifecycleCoordinator.cs#L118)

**Migration and tradeoffs.** SC-010M/N introduce the encrypted operations. SC-011E builds display catch-up. SC-010O uses them in one Desktop-owned session with test capture and speech, then reopens its durable result. SC-010A adopts that same construction with real adapters after G0. SC-012A/B exercise interruption and late writes. SC-024A uses the original job row for claiming, retry and crash recovery. This adds a small amount of cursor and settlement state, but avoids independent lifecycle implementations in views, two job producers, or replaying a whole meeting for every display change. A new service process would add IPC, failure recovery and another sensitive-data boundary without solving these ownership problems. Revisit process isolation for a concrete worker that needs it. [Implementation sequence](IMPLEMENTATION_PLAN.md#session-integration-sequence)
