# T002 v0.1 — M2 Minimal Agent

**Status: Accepted for Implementation (independent review, 2026-11-30 America/Los_Angeles).** Implementation only after specification integration into main and independent reviewer verification of the integrated record; separate implementation PR required.  
**Owner authorization:** 2026-11-30, M2 only; proceed after independent review accepts this task and its exact contract. No repeated owner confirmation is required for decisions within that approved scope; changes to accepted M0 invariants or expansion to M3 remain outside it.  
**Baseline:** main `9306e7a316d08ada6697da1373add7aa914b8746`; T001 v0.1 Accepted / Completed (PR #8, status PR #9).  
**Design authority:** architecture/review agent prepares and independently accepts the specification and implementation; implementation author self-check is not independent acceptance.

## 1. Normative inputs and gate

Read [AGENTS](../../AGENTS.md), [documentation index](../README.md), [architecture overview](../architecture/overview.md), [module boundaries](../architecture/module-boundaries.md), [runtime protocol](../architecture/runtime-protocol.md), [model/context](../architecture/model-and-context.md), [tool security](../architecture/tools-and-security.md), [persistence](../architecture/persistence-and-recovery.md), [C01–C07](../specifications/m0-contract-decisions-v0.1.md), [M2 exact API contract](../specifications/contracts-v0.1.md#m2-implementation-specification-t002-v01), [test strategy](../testing/test-strategy.md) and [review checklist](../review/review-checklist.md). ADR-0001 through ADR-0006 and C01–C07 retain precedence. Earlier candidate API names are not an additional API requirement. Any contradiction must be resolved in review before implementation, not by the coding agent.

This document and the M2 contract section are one review unit. The specification PR contains documentation only and targets main. Independent reviewer must record Pass / Changes Required / Rejected / Not Verified against T002-S01..S05 and the exact reviewed commit. Only after acceptance and integration of the reviewed specification into main may the implementation branch be created. Update task/contract status to Accepted for Implementation when recording acceptance; no automatic approval by CI or by merely opening/merging a draft. Separate implementation PR to main, no automatic merge; record independent implementation acceptance and applicable merge authorization before integration. No new Ruleset is implied.

## 2. Deliverables

- **T002-D01 — Public contracts:** implement exactly the reviewed M2 signatures, types, discriminators, immutable ownership, errors, cancellation, version domains and composition rules in Abstractions. No SDK package or binary compatibility promise.
- **T002-D02 — Runtime:** Core implements Runtime ownership, single-writer Session Actor/mailbox, command admission/dedup, replay and independent notifications, Turn loop, context construction, Fake Model stream handling, sequential tools, policy and approval, commit acknowledgement barrier, cancellation, budget, bounded shutdown and quarantine. All facts and transitions are Actor-owned. No model/vendor or SQLite dependencies.
- **T002-D03 — Test composition:** deterministic Fake Model, trusted synthetic tools, registry/validation/policy, Fake SessionStore, clock/token accounting and controllable worker completion fixtures in tests only. Run one complete Turn with at least one tool call followed by a final response. No external-effect dispatch in M2; simulate effect outcomes and commit failures without touching a workspace, process, network or real credentials.
- **T002-D04 — Evidence:** public-API-driven deterministic tests mapped to the criteria below and existing RT/CT inventory. Three-OS existing CI; document exact SHA, OS, SDK, commands, results, test mapping, security limitations and unverified items.

## 3. Allowed implementation scope (only after acceptance)

`src/SharpHarness.Abstractions`, `src/SharpHarness.Core`, `tests/SharpHarness.Scaffold.Tests` (keep existing scaffold tests), or one dedicated `tests/SharpHarness.Runtime.Tests` project plus the minimal solution entry and references needed for it. Existing graph allows Core → Abstractions; test composition may reference both. Add only these necessary references, keeping existing scaffold boundary tests valid. Runtime uses .NET 10 base libraries; no new third-party production packages. Test framework follows T001; no test-project split is required if existing project suffices. No change to other production assemblies unless a separately reviewed contract requires it. No empty future interfaces/stubs. Original new C# files use historical copyright/SPDX per AGENTS.

Composition is explicit constructor injection by a test host; no service locator or container dependency in Core. No universal middleware. Runtime is not a production executable.

**Excluded:** M3 workspace, files/process/Git/Shell/network tools, CLI/TUI, real providers or API credentials, production SQLite SessionStore (including DDL, WAL/FULL, migrations, locking, backup, snapshots), real project E2E, OS sandbox, dynamic plugins/MCP, parallel tools, context compaction, provider wire adapters, release/package publishing, CodeQL/AI review, workflow edits, Rulesets, branch deletion. No retry of uncertain effects. No production-capable in-memory store. These exclusions do not weaken approved M0 behavior.

## 4. Runtime acceptance criteria

All applicable subcases must be explicitly mapped to deterministic assertions. Test public outcomes and actual invocation/commit counts, not merely logs. Use barriers/TCS, injected TimeProvider, controllable commits and bounded test watchdogs rather than arbitrary sleeps. Fake Store is volatile; every reference to committed/durable facts in M2 evidence means **simulated atomic acknowledged facts**, not physical durability. Reopening with the same Fake Store instance simulates retained history; process restart, OS effects and SQLite remain Not Verified.

| Criterion | Required observable evidence | Existing test inventory |
| --- | --- | --- |
| T002-A01 | Buildable reviewed API; Core dependency direction; replaceable injected services; immutable request/message/event DTOs; one complete Turn and sequential multi-call loop in CallIndex order (normalize out-of-order model assembly, no parallel dispatch); one final response and terminal fact. | RT-001–003, RT-025; CT-021 (identity) |
| T002-A02 | Validate registered identity, complete arguments and trusted synthetic scope before Policy. Allow/Deny/Ask, policy exception, invalid/unknown tool, incomplete/duplicate/out-of-order stream, exact approval binding, reject/expire/replay/late decisions, untrusted content cannot elevate permission, bounded result/truncation and distinct tool statuses. Assert zero calls on every forbidden path; external/unknown execution class blocked even if Policy allows and Fake Store commits. | RT-004–006, RT-009, RT-020, RT-032–036 (synthetic portions), RT-046–048; CT-008, CT-012, CT-021–023, CT-031 |
| T002-A03 | Independent Sessions; same-Runtime exclusive controller; second StartTurn Busy without queue/steer/cancel; Steer affects only next safe model checkpoint; exact same-ID receipt replay including Busy after idle and retained fake-store reopen, conflict on different payload, lost/cancelled acceptance wait reconciles; receipt is not completion. | RT-007, RT-011, RT-021–022, RT-024, RT-037–039; CT-001–004, CT-013–014 |
| T002-A04 | Actor assigns contiguous Session sequence; only acknowledged facts published; FromBeginning/exclusive AfterSequence/LiveOnly replay-to-live while committing; independent bounded subscriptions; explicit overflow/history errors, resume from last actually processed cursor, ephemeral loss signaled and unsequenced; observer cancellation/failure isolated. | RT-012, RT-023, RT-026, RT-040–042, RT-053; CT-005–006, CT-015–017, CT-027 |
| T002-A05 | Atomic fake transitions including version/sequence/receipt/index, correlated commit results; delay/failure/uncertainty/conflict, same-ID reconciliation, mailbox responsive to interruption and approval while I/O pending; confirmed intent then interrupt before dispatch, late/duplicate/stale callbacks cannot resurrect Turn or dispatch. No fabricated receipts; no tool dispatch before barrier. Simulate missing terminal fact and retained stable InvocationId/Unknown without rerun. | RT-039, RT-043–045, RT-049; RT-013–014, RT-027, RT-034 (fake portions); CT-007, CT-009, CT-014, CT-018–020, CT-023 |
| T002-A06 | Interrupt model, approval wait, tool and pending store operation; accepted Turn unaffected by Submit wait cancellation; time/model-call/tool-call/token budgets with exact reason and no infinite loop; provider errors including rate limit/timeout are classified, no retry in M2; missing usage fails closed for bounded budget. | RT-006, RT-008, RT-010, RT-022; CT-007, CT-032 |
| T002-A07 | Close stops admission/dispatch, requests cancellation, bounded cleanup; Closed / ClosedWithUnknownEffects / ShutdownIncomplete distinguished; quarantine prevents reopening while work may be live, safe reopen after verified stopped work retains historical Unknown; independent subscriber lifetime. Simulate uncooperative operation without subprocess. | RT-050–053; CT-010, CT-024–027 |
| T002-A08 | Strict protocol/schema/discriminator and unknown authorization field handling; version domains independent, unsupported durable fact prevents recovery, structured distinct error layers and same-ID transport guidance; no blind retry, no raw reasoning/credential logs. | RT-019 (event portion), RT-054–057; CT-011, CT-028–029, CT-031–032 |
| T002-A09 | Existing scaffold tests and full solution restore/build/test succeed at exact implementation head on ubuntu-latest, windows-latest, macos-latest; no warnings/errors; independent acceptance report covers every applicable criterion and documents exclusions. | T001 baseline; test-strategy gates |

### Inventory boundary

All RT-001–012, RT-020–026 and RT-037–057 are M2 obligations per test-strategy. RT-003 exercises stable ordering without parallel tool dispatch: public API tests verify sequential multi-call dispatch in CallIndex order and out-of-order provider assembly, and an isolated result-normalization fixture supplies distinct out-of-order completion records to verify stable ordering. This does not demonstrate actual parallel tool execution; this M2 interpretation was explicitly accepted by the independent reviewer on 2026-11-30 (America/Los_Angeles). Do not mark production parallel-tool behavior as verified. RT-055 includes unknown event schema now; unsupported Snapshot reconstruction is M3 because no Snapshot is written/read in M2. CT-030 and Snapshot portions of RT-015/055 deferred to M3. CT-004/009/013/020/021/023/024/025/026 and other restart/SQLite/process scenarios use retained Fake Store and controlled simulated failures in M2; their real durability/process variants remain M3. RT-013–019 and RT-027–036 production variants remain M3, with overlapping fake security/protocol tests above retained in M2. RT-016/035–036 prove managed synthetic pipeline limits only; no sandbox or prompt-injection immunity claim. RT-017/018 and RT-028–031 require actual M3 adapters and are not M2 execution requirements. No inventory IDs deleted or marked passed by this task brief.

## 5. Specification review gate

| ID | Independent reviewer check |
| --- | --- |
| T002-S01 | M0 traceability, task boundaries, no production Fake Store loophole or changed ADR/C01–C07 semantics. |
| T002-S02 | Extract the C# block from the M2 contract into a temporary net10.0 project with nullable and warnings-as-errors; compile without project-specific dependencies. Inspect all DTO references, signatures, version/discriminator and error mappings. Record actual build or Not Verified. |
| T002-S03 | Walk command/actor/store ordering, dedup, subscriptions, authorization and cancellation races; compare against C01–C07 and test matrix. |
| T002-S04 | Check DI ownership/lifetimes, serialization and canonical equality; no extension or unknown input bypasses mandatory gates; review explicit design decisions and limitations. |
| T002-S05 | Review exact doc PR diff, task/contract consistency, all acceptance criteria and deferred variants; no source/workflow/repository-settings changes. Record verdict and reviewed SHA before coding. |

**Independent review disposition: Accept for Implementation.** [Review record](../review/t002-spec-review.md), reviewed SHA `5d2d9c16e29188cd0aa11059481107a8c9b0b009`, review date 2026-11-30 (America/Los_Angeles). T002-S01, S02, S03, S04 and S05: **Pass**. S02: reviewer compiled the extracted C# declarations in a temporary net10.0 project with Nullable and TreatWarningsAsErrors, using .NET SDK 10.0.404, 0 warnings / 0 errors. RT-003 interpretation accepted as above. No required changes.

## 6. Verification and handoff

At implementation review run from repo root:

```sh
dotnet restore SharpHarness.slnx
dotnet build SharpHarness.slnx --no-restore --configuration Release
dotnet test SharpHarness.slnx --no-build --configuration Release --logger "console;verbosity=detailed"
```

Existing CI check names: restore-build-test (ubuntu-latest), restore-build-test (windows-latest), restore-build-test (macos-latest). Check exact PR head/current base, do not merge on failed/missing/pending checks. Ruleset enforcement is not assumed. Implementation PR records task version, touched projects, source/contract references, per-criterion tests and logs, deviations/open issues, security/compatibility limits and rollback (revert implementation PR; never discard retained facts). Review must use actual evidence; not executed means Not Verified.

**Current evidence:** independent specification acceptance and S02 declaration compilation only; no runtime implementation or runtime tests. The specification PR #10 status-only follow-up must pass all three CI checks before Merge Commit into main. Stop after integration for independent reviewer verification; then implement only T002 v0.1 on a separate PR, with independent T002-A01–A09 acceptance and applicable merge authorization. Do not auto-merge.
