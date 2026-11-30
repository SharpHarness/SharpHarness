# Instructions for Coding Agents

**Repository:** SharpHarness/SharpHarness  
**Phase:** M0 Architecture v0.1 owner-accepted and closed on 2026-10-21; **T001 v0.1 Accepted / Completed: M1 .NET 10 solution scaffold, minimal tests and three-OS CI merged into `main`** (2026-11-30; see [T001 completion record](docs/tasks/T001-bootstrap.md)). **T002 v0.1 Accepted / Completed: M2 Minimal Agent independently accepted and merged into `main` in PR #11** (2026-11-30 America/Los_Angeles; [task](docs/tasks/T002-minimal-agent.md), [exact contract §6](docs/specifications/contracts-v0.1.md#m2-implementation-specification-t002-v01), [specification review](docs/review/t002-spec-review.md), [implementation acceptance](docs/review/t002-impl-review.md)). D01–D04 and A01–A09 Pass; post-merge three-OS CI passed. T002 is not an active implementation authorization or SDK publication readiness statement. [T003 v0.1](docs/tasks/T003-coding-agent-alpha.md) (M3 Coding Agent Alpha) and [exact contract §7](docs/specifications/contracts-v0.1.md#m3-implementation-specification-t003-v01) are Accepted for Implementation after independent specification review ([record](docs/review/t003-spec-review.md), reviewed SHA `741e970b7739972f4ba9560f2d84e0a1b03e90cc`). Implementation is authorized only within that accepted T003 scope after this specification is integrated into `main`, on a separate implementation PR, and still requires independent implementation acceptance. This is not an SDK publication readiness statement. Rulesets remain deferred (Issue #4 open).  
**Authority:** product owner approves architecture and releases; architecture/review agent authors specifications, independently reviews and accepts; coding agents implement and fix code.

## Mandatory operating rules

1. **Read before editing:** read `docs/README.md`, applicable architecture/ADR/contract documents, and the assigned task brief. Quote the task ID and version in your PR.
2. **Code only against an explicitly approved task.** T001 v0.1 was authorized solely for the .NET 10 skeleton/minimal test/CI and is now accepted and delivered; further implementation requires a separately approved task. T002 v0.1 has been independently accepted and delivered within its reviewed M2 scope. Further implementation requires a separately approved task. Use a separate implementation PR to main; independent implementation acceptance against the applicable task criteria and applicable merge authorization are mandatory; never auto-merge. Never infer permission beyond T002 for real model providers, production SQLite, Coding tools, CLI, or other M3 features from T001, T002 or an accepted ADR.
3. **No invented APIs or behavior.** If a contract is missing or contradictory, ask for a design decision; do not silently fill in business semantics.
4. **Respect dependency boundaries:** Core depends only on Abstractions and base .NET facilities; concrete providers, storage, UI, Coding tools depend inward. Resolve dependencies at composition root.
5. **No unrelated refactoring, package additions, renaming or changes outside allowed task scope.** Propose an ADR change for architectural deviation.
6. **Security gates cannot be bypassed:** all **runtime-mediated** ToolInvocations must pass registered tool/argument/scope validation, Policy Allow/Deny/Ask, exact required Approval, and a confirmed **durable execution intent before possible side effects**, then controlled Executor. Tool metadata and LLM output are untrusted; Policy is not OS isolation from arbitrary same-process code.
7. **Use .NET/C# for official runtime components.** Avoid Node.js, Python or Rust runtime dependencies. External process calls to user tooling (git, compilers, shells) are acceptable when controlled and documented.
8. **Test, don't claim:** provide reproducible `dotnet build` / `dotnet test` evidence when relevant; explicitly list OS matrix and untested cases. Never claim unexecuted tests passed.
9. **Safe repository behavior:** no destructive Git commands, secret commits, force push, branch deletion, or bypassing review without explicit product-owner approval.
10. **Keep public contracts small and deliberate:** ADR-0001..0006 and M0 behavior decisions C01..C07 are accepted; their observable semantics are mandatory. T002 v0.1 exact M2 C# API types/signatures, DTOs, DI lifetimes and serialization contract in §6 are accepted for implementation. Other phase-specific contracts, package metadata and stable public SDK publication remain unapproved until separately reviewed.

## Source copyright and license headers

For original C# source files created in **2026**, use these exact two comment lines (followed by a blank line):

```csharp
// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0
```

The copyright year is historical information, not a value to increment annually: **do not replace 2026 across all existing files when the calendar changes**. New original source files created in a later year should use that actual year in the first line (for example `// Copyright 2027 SharpHarness`), while retaining the same `// SPDX-License-Identifier: Apache-2.0` line. A year range (such as `2026-2027`) may be used when it accurately represents relevant development or revisions. Do not replace third-party copyright/license notices. A single full Apache-2.0 text is maintained in the repository root `LICENSE`; do not paste the full license into every file. Existing Markdown/configuration files do not require mechanical header insertion. New NuGet package metadata will use `PackageLicenseExpression=Apache-2.0` when packaging is authorized.

## Pull request contract

Each implementation PR must include: task ID; specification/ADR references; change summary; touched projects; test commands and results; security and compatibility impact; deviations/open questions; rollback notes. Reviewer dispositions are **Pass**, **Changes Required**, **Rejected**, or **Not Verified** for uncovered conditions.

## Required quality checks

- No reference direction violations; no coupling `Core` to `Coding`, `Cli`, concrete provider or persistence adapter.
- Session state has one logical writer; cancellation and approvals remain responsive while a turn runs.
- Mutating tool actions never auto-replay after uncertain failure/restart.
- Model/Tool content is treated as untrusted; logs and telemetry redact credentials and sensitive data.
- Deterministic fake-model tests cover success, tool loops, denial, cancellation and failure; CI later covers Windows/Linux/macOS.

**Source of truth:** accepted ADRs > approved versioned specifications > approved task acceptance criteria > implementation details. **T001 and T002 v0.1 are accepted and merged; T002 acceptance is limited to M2. Independent implementation tests and PR acceptance remain mandatory for future approved tasks; Rulesets remain deferred and M3 is not authorized.** Discrepancies require reviewer escalation, not silent interpretation.