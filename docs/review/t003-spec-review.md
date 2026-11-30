# T003 v0.1 — Independent specification review

**Disposition: Accept for Implementation**  
**Review date:** 2026-11-30 (America/Los_Angeles)  
**Reviewed PR:** [#13](https://github.com/SharpHarness/SharpHarness/pull/13)  
**Exact reviewed SHA:** [`741e970b7739972f4ba9560f2d84e0a1b03e90cc`](https://github.com/SharpHarness/SharpHarness/commit/741e970b7739972f4ba9560f2d84e0a1b03e90cc)  
**Record provenance:** written by the independent architecture/review agent from its own file comparison, SHA-256 checks, and compilation; committed by the documentation agent. This is not an additional independent review or a GitHub review submission by the documentation agent.

## Gate dispositions

| Gate | Result | Evidence / scope |
| --- | --- | --- |
| T003-S01 | Pass | Official M3 milestone boundaries are observed (workspace, tools/policy, default SQLite SessionStore with WAL/FULL and recovery, CLI, realistic temporary-repository regression). Fake Store cannot implement `IVerifiedDurableStore` and cannot enable External dispatch. Accepted ADR-0001–0006 and C01–C07 semantics are unchanged. The accepted §6 C# declaration body is byte-identical to base `34c4828c7eb01ae98c13446d0dfc7c40c5856969`, SHA-256 `23f35956a771a3eb56c28660fbfddc5acd5f96e42360f301b1f4a810314fc207`, including its terminating newline. |
| T003-S02 | Pass | Independent reviewer extracted the §6 and §7 C# declaration blocks from the reviewed commit into a temporary net10.0 project, enabled Nullable and TreatWarningsAsErrors, and compiled them together using .NET SDK 10.0.404: 0 warnings, 0 errors. Reviewer OS: Debian GNU/Linux. |
| T003-S03 | Pass | SQLite WAL/FULL verification, atomic journal/sequence/dedup commits, snapshot-as-cache reconstruction, External intent barrier, Unknown/no auto-replay, workspace containment and post-approval re-resolution, process-tree best-effort cancellation, the §6.7 dispatch-versus-stop gate including late acknowledgement after CloseAsync, and first-version CLI defaults were reviewed against C01–C07 and the M3 test inventory. Documented limitations (residual TOCTOU, no OS sandbox, no hardware power-loss claim, no cross-process liveness proof) are accepted as limitations, not as Passes. |
| T003-S04 | Pass | Core remains free of Infrastructure/SQLite/Coding/Cli; `IVerifiedDurableStore` is the Abstractions eligibility hook. First-version grants reuse the accepted §6 `PolicyVerdict` (no parallel enum). Serialization and version domains remain as in C07 / §6.9; no new `ErrorCode` or event discriminators. Required first-version tool capability bindings are normative. Unknown authorization fields and unverified durability still fail closed. |
| T003-S05 | Pass | The reviewed commit is documentation only: new `docs/tasks/T003-coding-agent-alpha.md` (byte-identical to the supplied brief, SHA-256 `0cc2965b8dc83c019ea82c0143c5747c6f322aaab16a572f13e28bf3dc6f81f2`), additive §7 (byte-identical to the supplied appendix, SHA-256 `b3cce0fea0e50bb7edabe93ffe8d7e02d49c3f916a95c3f90578f6f213ed8948`), and the planned pointer/header sentences in `docs/README.md`, `AGENTS.md`, and the contracts status line. T002 Accepted / Completed language is unchanged. No source, workflow or repository-settings changes. Three-OS CI at the reviewed head passed: [PR CI 46530631943](https://github.com/SharpHarness/SharpHarness/actions/runs/46530631943). |

No required changes to the reviewed specification content. The S02 result is compilation evidence for the extracted declaration blocks only; it is not a runtime implementation test or a claim of SDK publication readiness. Pre-PR drafting compilation is not this S02 verdict; this verdict used the extracted fences from `741e970b7739972f4ba9560f2d84e0a1b03e90cc`.

## Explicit decisions accepted

- CLI first-version defaults: permission approval ON; local SQLite persistence ON; Ask for `workspace.read`, `workspace.write`, `shell.execute`, `git.status`; Deny for `workspace.outside`, `network`, `credentials`, `git.destructive`; `--grant workspace.read=allow` permitted; write/shell/`git.status` cannot be raised to Allow via first-version flags; the four Deny capabilities cannot be changed via `--grant`; no global auto-approve; `--no-persist` cannot authorize External tools.
- TUI UI, real-provider blocking work, NuGet/TUI publishing, Rulesets, branch deletion, CI redesign, OS sandbox, MCP, Native AOT, and parallel-tool execution remain out of T003.
- Production JSON Schema breadth for the Coding validator may include arrays of scalars and one level of nested scalar objects, as specified in §7.6; M2 synthetic fixtures may keep the tighter subset.
- Snapshots are optional derived caches on `ISqliteSessionStore`; `ISessionStore.ReadAsync` remains the full-history API and is not modified.
- An exhaustive combinatorial RT-057/CT-032 matrix beyond the production-relevant cases required by the task remains deferred and must not be marked Pass.

## Authorization and handoff

The owner authorized M3 on 2026-11-30 (America/Los_Angeles) to be carried through like T002. This acceptance applies to T003 v0.1 and the exact M3 contract at the reviewed SHA. A status-only follow-up on the same PR may record this decision without modifying the reviewed C# declarations or behavior rules. Integrate PR #13 into main using Merge Commit only after the latest head’s three required CI checks succeed (`restore-build-test` on ubuntu-latest, windows-latest, and macos-latest). Implementation is authorized within the accepted task after integration; deliver on a separate implementation PR to main, require independent T003-D01–D04 and T003-A01–A10 acceptance, and require separate applicable merge authorization. No automatic merge.

M3 is not yet implemented, tested, or independently accepted as a runtime. This is not an SDK publication readiness, stable public API/binary compatibility, hardware power-loss durability, or OS isolation statement. Existing M0 ADRs, C01–C07, and the accepted §6 C# declarations remain authoritative. No additional owner confirmation is needed for implementation within the accepted T003 scope.
