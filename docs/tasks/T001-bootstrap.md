# Task T001: Initialize the .NET solution (Coding Agent handoff)

**Status: Accepted / Completed (2026-11-30; independently accepted and merged into `main`).** M0 architecture v0.1 was formally accepted and closed on 2026-10-21. T001 was approved for implementation on 2026-10-21 as a strictly scoped M1 .NET 10 scaffold task only. T001-A01 through T001-A08 passed; Issue #2 is closed as completed. This status does not authorize subsequent phases. See [T001 readiness review](../review/t001-readiness-review.md).  
**Owner:** Product owner (approval) / Architecture-review agent (specification, test and acceptance) / Coding Agent (implementation).

## Completion record (2026-11-30)

- **Independent acceptance:** T001-A01 through T001-A08 — Pass; see the [readiness review criteria](../review/t001-readiness-review.md) and [owner-authorized closure record](https://github.com/SharpHarness/SharpHarness/issues/2#issuecomment-7284425521).
- [PR #3](https://github.com/SharpHarness/SharpHarness/pull/3) merged into `feat/t001-dotnet10-bootstrap` at [`ad5ea11dedc72d9a7a4b8283fbc40a728fb5ed37`](https://github.com/SharpHarness/SharpHarness/commit/ad5ea11dedc72d9a7a4b8283fbc40a728fb5ed37).
- [PR #8](https://github.com/SharpHarness/SharpHarness/pull/8) merged into `main` at [`30e1a77499e6b9d640496c3e7c5fb769020a8223`](https://github.com/SharpHarness/SharpHarness/commit/30e1a77499e6b9d640496c3e7c5fb769020a8223).
- [Issue #2](https://github.com/SharpHarness/SharpHarness/issues/2): Closed / Completed.
- [Post-merge main push CI 46451017240](https://github.com/SharpHarness/SharpHarness/actions/runs/46451017240): completed / success on `30e1a77499e6b9d640496c3e7c5fb769020a8223`. Each of [Ubuntu](https://github.com/SharpHarness/SharpHarness/actions/runs/46451017240/job/141961277133), [Windows](https://github.com/SharpHarness/SharpHarness/actions/runs/46451017240/job/141961276466), and [macOS](https://github.com/SharpHarness/SharpHarness/actions/runs/46451017240/job/141961277190) used SDK 10.0.404, restored eight projects, built with zero warnings/errors, and passed six discovered tests. Intel macOS was not separately verified.

G001 / Rulesets remain paused by owner decision; integration-branch cleanup is deferred to the owner. M2/M3, NuGet/TUI publishing, CodeQL and AI Review are not authorized by this completion.

## Approved implementation handoff constraints (2026-10-21; historical)

- **Task version:** T001 v0.1, approved by product owner. Authority extends **only** to the allowed files/scaffold scope and acceptance checks in this brief and the [readiness review](../review/t001-readiness-review.md).
- **Branching / delivery (T001-D01, revised by owner on 2026-10-22):** PR #1 was merged into `main`. The stable **T001 integration/delivery target** is `feat/t001-dotnet10-bootstrap`, created from the approved M0 baseline. Cursor Cloud Agent or any Coding Agent MAY create and work on its own temporary `cursor/...` or other source branch. It MUST deliver a reviewable **implementation PR whose base/target is `feat/t001-dotnet10-bootstrap`**, not `main`. The coding branch name and local workspace are not prescribed. Do NOT push implementation directly to `main` or auto-merge any PR. Following T001-A01..A08 independent review and approval, the agent implementation PR may be merged into the T001 integration branch; completing T001 later requires a **separate integration PR `feat/t001-dotnet10-bootstrap` → `main`**, independent review and owner merge authorization. If Cursor creates a PR against `main` by default, correct its base to the T001 integration branch before review.
- **SDK/test framework (T001-D02):** Coding Agent may choose a supported .NET 10 SDK feature band/patch plus documented `global.json` rollForward and one mainstream compatible C# unit test framework. Record exact versions and rationale in the T001 PR; avoid unrelated dependencies.
- **CI acceptance (T001-D03):** Execute restore/build/test on `ubuntu-latest`, `windows-latest` and `macos-latest` at the same commit. Show genuine discovered-and-passing deterministic test(s), not zero-tests success. Provide complete CI job links.
- **Review checklist:** satisfy T001-A01 through T001-A08 in the readiness review. This approval authorizes **coding work only**, not passing acceptance or merging any PR.

## Objective

Create a clean .NET 10 Monorepo that builds and tests on Windows, Linux and macOS. **No Agent Loop, model calls, tool executor, business code or public contracts beyond what is necessary to compile the skeleton.**

## Allowed changes

- `SharpHarness.slnx`, `global.json` (if SDK pin agreed), `Directory.Build.props`, `Directory.Packages.props` (only if needed), `.editorconfig`, `.gitignore`.
- `src/SharpHarness.Abstractions`, `src/SharpHarness.Core`, `src/SharpHarness.Models`, `src/SharpHarness.Tools`, `src/SharpHarness.Infrastructure`, `src/SharpHarness.Coding`, `src/SharpHarness.Cli` with minimal SDK-style project files and no business behavior.
- `tests/*` with minimal deterministic test project(s).
- `.github/workflows/ci.yml` with OS matrix and restore/build/test.

## Constraints

- Use C# and .NET 10, central package/version management only when demonstrably useful.
- Dependency rules per `docs/architecture/module-boundaries.md`. Core must **not** reference concrete implementation projects.
- Public packaging/NuGet publishing, Native AOT, TUI framework, model SDK choice, SQLite connection/schema implementation and external cloud credentials are out of scope. The approved SQLite persistence engine belongs to a later task; **do not add `Microsoft.Data.Sqlite` or native packages solely for the skeleton** unless separately approved.
- No automatic code formatting or sweeping README/architecture rewrites beyond task scope.
- Never create a PR containing unreviewed generated runtime stubs that pretend to implement real behavior. ADR-0005 requires `ISessionStore` to remain a Core-facing abstraction; T001 must not smuggle storage implementation into Core.

## Deliverables

1. Buildable solution and project graph with a short README explaining how to build/test.
2. At least one real test demonstrating test discovery and execution.
3. CI matrix for `ubuntu-latest`, `windows-latest`, `macos-latest`, with pinned/stable actions versions and explicit .NET SDK selection.
4. PR description with command outputs, platform CI links and architecture boundary self-check.

## Acceptance / rejection

The independent reviewer MUST validate all eight T001-A01–T001-A08 checks. Local `dotnet restore` / `dotnet build` / `dotnet test` results and all three OS CI jobs are **Not Verified until actually run**. An approved task is not a passed implementation.

- Accept only when CI is green on 3 OS and reviewer confirms a correct dependency graph and no extra business implementation.
- Request changes if any project graph is cyclic, `Core` depends on `Coding`, test suite not discovered, or CI lacks evidence.
- If build/CI cannot run, mark the missing platform **Not Verified** and hold acceptance.

## Implementation communication

If repository already contains overlapping files, inspect and preserve them before editing. If SDK version or package decisions conflict with docs, file a question, do not invent answers. The developer may propose changes, but approval stays with owner/reviewer.