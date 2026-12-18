# Novelist 权威架构与开发推进文档体系

> **生效日期**：2026-12-18  
> **适用技术栈**：纯 C# `.NET 11 + AwAUI` 自绘跨平台桌面架构（`AwAUI` + `AwAUI.Shadcn` + `AwAUI.Arc` + `Sugiyama` + `SQLite` + `LibGit2Sharp` + `Microsoft Agent Framework`）  
> **文档效力**：本目录（`docs/architecture/`）为 Novelist 当前唯一的**单一权威真值（Single Source of Truth）**。一切功能设计、模块归属、交互方式、契约枚举、测试与排期均以本目录为准。

---

## 1. 为什么建立本套文档

Novelist 历经了 Go/Wails → `.NET 10 + Photino/React` → 语料拼装线（v1/v2）→ 轻量化聚焦（2026-08-31）→ `.NET 11 + AwAUI` 纯 C# 架构迁移四次重大演进，仓库内累积了 55+ 份历史文档，且近期代码呈现明显的**四类断链与割裂**：

1. **信息架构与交互割裂**：既定「书籍 / 语料 / 设置」三区收敛未彻底落地，导航栏平铺 13 个入口且存在重复入口与无效作用域。
2. **核心写作主闭环断链**：章节细纲在 `outlines/NNN.md`、`ChapterPlan(next/near/far)`、`plans/*.md` 三处分裂；AI 访谈的 `choices` 选择题未渲染；`ApprovalMode` 开关未接入后端执行；存在多处 P0 运行时断链（模型键拆分、响应式加载、枚举不匹配等）。
3. **语料子系统多管线割裂**：导入/材料化（L1）与特征分析/L2 高级素材/语料包（分析表）彼此断链，后台空转僵尸 Worker，多个已退役服务仍驻留对象图。
4. **文档口径互相冲突**：历史 `development-plan.md`（拼装线思维）、`tasks.md`（为已删代码背书）、`novelist-photino-bridge-contract.md`（已退役 Photino 桥接）与现行 `.NET 11 + AwAUI` 代码严重失真。

本套文档将「设计思路 → 模块边界 → 操作方式 → 数据与工程契约 → 分波次推进计划与验收门禁」彻底收口，作为后续一切开发、Code Review 与 AI 协作的刚性准绳。

---

## 2. 文档导航与阅读顺序

| 序号 | 文档 | 定位与受众 | 核心产出 |
|---|---|---|---|
| **01** | [01-product-design-and-philosophy.md](./01-product-design-and-philosophy.md) | 产品设计思路与核心不变量（所有人必读） | 产品定位、人机分工、现状断链根因、唯一主闭环、6 条系统硬不变量 |
| **02** | [02-module-architecture-and-boundaries.md](./02-module-architecture-and-boundaries.md) | 系统分层、模块划分与服务处置账本（架构与开发必读） | 5 层依赖边界、3 大主区 × 8 大业务模块、32 个服务+Worker 留/并/删账本、AwAUI 状态架构 |
| **03** | [03-ux-information-architecture-and-workflows.md](./03-ux-information-architecture-and-workflows.md) | 信息架构与标准操作方式 SOP（产品/UI/测试必读） | 窗口区域蓝图、三主区导航、6 条端到端标准操作流程、统一交互与本地化规范 |
| **04** | [04-data-contracts-and-engineering-standards.md](./04-data-contracts-and-engineering-standards.md) | 数据模型、单一真值契约与工程红线（开发/Review 必读） | 磁盘与 SQLite 存储规范、全仓单一枚举真值表、Agent/审批/事件协议、AwAUI 编码红线 |
| **05** | [05-development-roadmap-and-acceptance-gates.md](./05-development-roadmap-and-acceptance-gates.md) | 严格开发推进路线图与验收门禁（执行与排期唯一依据） | Wave 0–Wave 4 分波次任务单（含精确文件、改法与验收用例）、6 项强制合入门禁 |

---

## 3. 与历史文档的效力关系

仓库内既有历史文档按如下口径降级归档，**不得再作为新功能设计或 UI 扩张的依据**：

| 历史目录 / 文档 | 现行状态 | 保留价值 | 明确废止的部分 |
|---|---|---|---|
| `docs/corpus-driven-writing/lightweight-refocus-proposal-2026-08-31.md` | **已被吸收并升级** | 确立了「轻量化聚焦、对话主闭环、三区收敛」原则 | 具体 React/TS 文件路径与待办状态改由本目录 `01`/`03`/`05` 接管 |
| `docs/corpus-driven-writing/development-plan.md` 与 `tasks.md` | **历史档案（部分有效）** | 50K 性能门禁口径、TextTree/JobStore 基础设施设计、`evidence/` 基线数据 | 「AI 只拼装不创作」、蓝图迭代、保真闸门、专家控制面及已删前端组件证据全部废止 |
| `docs/full-feature-implementation-review-2026-09-03.md` 与 `user-perspective-review-*.md` | **历史评审档案** | 记录了 U1–U11 / A1–D 等历史问题与修复经验 | 桥接账本与 React 前端统计已随 AwAUI 迁移失效 |
| `docs/novelist-photino-bridge-contract.md`、`docs/novelist-bridge-regression-checklist.md` | **已退役** | 仅作历史事件名参考 | Photino WebMessage/JSON-RPC 传输层已彻底移除 |
| `docs/reference-anchor-implementation/` | **已退役（数据留档）** | SQLite 历史表结构参考 | 拼装线、蓝图预演、旧前端工作台设计全部废止 |
| `docs/releases/release-process.md`、`docs/releases/release-notes.md` | **继续有效** | 版本发布流程与变更记录 | 需随纯 `.NET 11 + AwAUI` 打包脚本保持同步 |

---

## 4. 文档维护纪律（强制执行）

1. **代码与文档同 PR 同步**：任何修改涉及新增/变更服务接口、枚举值、导航入口、快捷键、Agent 工具或完成 Wave 任务时，必须在同一提交中更新对应章节与 `05` 路线图状态。
2. **禁止口头扩面**：不在 `02` 模块清单与 `05` 路线图范围内的“专家功能”不得擅自合入；若确需变更产品边界，必须先修订 `01`/`02` 并经作者确认。
3. **证据驱动验收**：`05` 中每一条任务只有在「代码落地 + 对应单元测试/集成测试/`AwAUI.Headless` 测试通过」后，才允许标记完成；严禁引用已删除文件或未运行的测试作为证据。
