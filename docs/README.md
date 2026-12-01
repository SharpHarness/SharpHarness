# SharpHarness documentation index

**Architecture Specification v0.1 | 2026-10-21 | M0 CLOSED: formally accepted by product owner**

本目录的六项 ADR 与 C01–C07 行为契约已获批准，M0-B01 文档一致性复核通过，且产品负责人已于 **2026-10-21 正式签署关闭 M0**。M0 的架构验收本身不代表 Runtime 实现或具体 C# 公共 API 冻结；后续 M2 实现验收状态见下文。产品负责人已确认“通用 Core + Coding Agent”、“精简内核 + 标准运行服务”、ADR-0002 单 Session Actor 并发模型，以及 ADR-0003 Command/Event 协议（持久事实、实时通知、多订阅者、命令去重、事件重放），以及 ADR-0004 强类型分阶段扩展管线，以及 ADR-0005 以 SQLite 承载 Agent Journal + Optional Snapshots，以及 ADR-0006 统一工具授权、安全检查点与明确的无沙箱限制；所有六项 ADR 已获产品负责人批准。除已被明确批准的设计文档外，Coding Agent 不得直接开始实现。

## 阅读顺序

1. [总体设计](architecture/overview.md)：目标、边界、MVP、依赖约束。
2. [模块划分](architecture/module-boundaries.md)：程序集与组合规则。
3. [Session/Turn/协议](architecture/runtime-protocol.md)：Actor、状态、命令和事件。
4. [模型与上下文](architecture/model-and-context.md)：Provider 语义、上下文构造。
5. [工具与安全](architecture/tools-and-security.md)：验证、审批、执行。
6. [持久化与恢复](architecture/persistence-and-recovery.md)：事件日志、副作用。
7. [M0-B01 契约评审](specifications/m0-contract-decisions-v0.1.md)：C01–C07 已批准；M0-B01 总验收 PASS，M0 总体已正式验收关闭；[契约类型目录](specifications/contracts-v0.1.md) 保留 M0 行为基线；[M2 精确实施规格](specifications/contracts-v0.1.md#m2-implementation-specification-t002-v01) 已按 T002 v0.1 独立验收并实现（**Accepted / Completed**），不代表稳定 SDK API 发布；[M3 精确实施规格](specifications/contracts-v0.1.md#m3-implementation-specification-t003-v01) 已按 T003 v0.1 独立验收并实现（**Accepted / Completed**），不代表稳定 SDK API 发布；发布契约仍为 Draft。
8. [测试策略](testing/test-strategy.md)、[Review 清单](review/review-checklist.md)。
9. [CI/CD 与发布总体架构 v0.1](ci-cd/overview.md)：分支、PR 质量门禁、NuGet/TUI 发布设计，**Accepted（2026-11-30，PR #6 已合并）；Rulesets/Release Actions 尚未实施**。
10. [实施任务 T001](tasks/T001-bootstrap.md)：**Accepted / Completed（2026-11-30，PR #8 已合入 `main`）**，仅 M1 工程骨架；[T001 准备评审](review/t001-readiness-review.md) 的 T001-A01～A08 已独立验收通过，合并后三平台 CI 全绿，Issue #2 已关闭。

11. [实施任务 T002 v0.1](tasks/T002-minimal-agent.md)：**Accepted / Completed（2026-11-30 America/Los_Angeles，PR #11 已合入 `main`）**，仅 M2 Minimal Agent。[规格审阅](review/t002-spec-review.md) T002-S01～S05 全部 Pass，规格 PR #10 已合入；[实施验收记录](review/t002-impl-review.md) 对实施 Head `2c8d932c986061fced83eccc99e0f8a9facb19c2` 独立复审结论 Accept，D01～D04、A01～A09 全部 Pass，.NET SDK 10.0.404 Release 67/67、0 警告 / 0 错误，声明正文与已接受 §6 字节级一致；合并提交 `140896904d9248ad15d28d32cfe6445972137cb0`，PR 与 main 合并后三平台 CI 全绿。非阻塞遗留事项不标记为 Pass；RT-003 仍仅证明串行工具执行及乱序归一化，不代表并行执行已验证。M3 状态见第 12 项。不代表 SDK 发布就绪。
12. [实施任务 T003 v0.1](tasks/T003-coding-agent-alpha.md)：**Accepted / Completed（2026-11-30 America/Los_Angeles，PR #14 已合入 `main`）**，仅 M3 Coding Agent Alpha。[规格审阅](review/t003-spec-review.md) T003-S01～S05 全部 Pass，规格 PR #13 已合入；[实施验收记录](review/t003-impl-review.md) 对实施 Head `b8ec1cb79698fd5b2fac12a07886a0632deb361e` 独立复审结论 Accept，D01～D04、A01～A10 全部 Pass，.NET SDK 10.0.404 Release 92/92、0 警告 / 0 错误，§6 与 §7 声明正文与源码字节级一致；合并提交 `5b1acd85825154f258c2953871f921aef373e32f`，PR 与 main 合并后三平台 CI 全绿。已知限制不标记为 Pass。不是 SDK 发布就绪。

## 架构决策记录

- [ADR-0001 Thin Kernel](adr/0001-thin-kernel.md)（Accepted：产品负责人已选 B）
- [ADR-0002 Single-writer Session](adr/0002-session-actor.md)（Accepted：单活动 Turn，Busy 拒绝新 StartTurn）
- [ADR-0003 Commands/Events](adr/0003-command-event-protocol.md)（Accepted：Command + Event/Notification，支持去重及持久事件重放）
- [ADR-0004 Typed extension pipeline](adr/0004-extension-pipelines.md)（Accepted：Core 固定阶段顺序及检查点，通过显式契约和 DI 扩展）
- [ADR-0005 Journal/Snapshot](adr/0005-persistence.md)（Accepted：SQLite + WAL/FULL、ISessionStore、Unknown 禁止自动重试）
- [ADR-0006 Mandatory tool policy](adr/0006-tool-authorization.md)（Accepted：验证 → Policy → 审批 → SQLite 意图 → Executor；首版无完整 OS Sandbox）

## 待产品负责人批准的问题

- **M0 已正式 CLOSED / Accepted（2026-10-21）**：[六项 ADR](adr/0001-thin-kernel.md)、[C01–C07](specifications/m0-contract-decisions-v0.1.md) 和 [M0 Final Review](review/m0-consistency-review.md) 全部签署完成；随后 T001 已单独获准实施，架构 PR #1 亦经另行批准后合并入 `main`。
- CLI 首版是否默认开启权限审批及本地持久化？建议是。T003 v0.1 已在独立实施验收中交付这些默认值（权限审批开、本地 SQLite 持久化开；覆盖与限制见该任务书、§7 及[实施验收记录](review/t003-impl-review.md)）。
- T001 已按原授权范围完成独立验收并合入 `main`；[交付与验收记录](tasks/T001-bootstrap.md) 已归档。T002 v0.1 已在 M2 授权范围内独立验收并合入 `main`；[实施验收记录](review/t002-impl-review.md) 已记录。T003 v0.1 已在 M3 授权范围内独立验收并合入 `main`；[实施验收记录](review/t003-impl-review.md) 已记录。超出已接受 T003 范围的后续实施仍须单独批准。
- 开源许可证已确定为 Apache License 2.0，并通过 PR #5 合并到 `main`（2026-10-23 前）；后续原创 C# 源码按 `AGENTS.md` 使用 SharpHarness 版权头与 SPDX 声明。

六项 ADR、七项行为契约及 M0 文档复核均已正式通过，M0 已关闭。**T001 工程骨架已独立验收并合入 `main`，Issue #2 已关闭。PR #3 已合入 `feat/t001-dotnet10-bootstrap`，PR #8 已合入 `main`；合并后三平台 CI 已通过。任何 PR 不自动合并；T002 v0.1 已 Accepted / Completed：M2 Minimal Agent 在 PR #11 独立验收并合入 `main`，合并后三平台 CI 全绿；仅 Fake Model、合成工具及测试 Fake Store 范围，非 SDK 发布就绪。Rulesets 仍暂停实施，Issue #4 保持 Open；T003 v0.1 已 Accepted / Completed：M3 Coding Agent Alpha 在 PR #14 独立验收并合入 `main`，合并后三平台 CI 全绿；不是 SDK 发布就绪。超出已接受 T003 范围的后续任务须另行批准并独立验收。**
