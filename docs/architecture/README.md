# Novelist 文档导航

[中文首页](../../README.md) · [English](../../README_EN.md) · [更新记录](../releases/release-notes.md)

## 按任务查找

| 想做什么 | 从这里开始 |
|---|---|
| 创建作品、配置模型、导入参考书或恢复拆章 | [03 使用流程与故障处理](03-ux-information-architecture-and-workflows.md) |
| 在本机运行、调试、测试 | [开发环境](../build-setup.md) |
| 修改功能或重构 | 先读本页和 [05 验收与后续验证](05-development-roadmap-and-acceptance-gates.md)，再按改动范围查阅下表 |
| 检查语料性能、恢复和评测数据 | [语料验证](../corpus-driven-writing/development-plan.md) |
| 发布 Windows NativeAOT 或构建其他平台 | [发布与打包](../releases/release-process.md) |

## 现行规范

本目录是产品设计、模块边界、使用流程、契约与验收要求的统一入口。各页分工如下。

1. [产品目标和六项不变量](01-product-design-and-philosophy.md) 说明谁决定写入、哪些数据需要保护、产品边界在哪里。
2. [项目依赖和运行机制](02-module-architecture-and-boundaries.md) 从桌面组合根跟踪对话、子代理、拆章、材料化和检索。
3. [使用流程与故障处理](03-ux-information-architecture-and-workflows.md) 记录作者能看到的入口、先决条件和失败后的操作。
4. [数据、事件与工程约定](04-data-contracts-and-engineering-standards.md) 说明持久化位置、契约定义、审批、UI 生命周期和 NativeAOT 约束。
5. [验收与后续验证](05-development-roadmap-and-acceptance-gates.md) 列出测试入口、已验证范围和待验证项。

## 维护方式

- 行为变化与对应章节一起更新。新增面向用户的能力时同步中英文首页和[更新记录](../releases/release-notes.md)。命令、依赖和打包条件分别对照项目文件、脚本与工作流。
- 保留一份当前说明，其他页面链接到它。版本号、枚举全集和测试数量容易变化，优先链接到定义或注明验证日期。
- 扩展产品边界前，先更新 01、02 并与作者确认。设计提案与未验证事项标明状态，验证通过后再记录为已交付。
