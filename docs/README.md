# Launcher VI 文档

[开发总规范](development/README.md) · [贡献指南](../CONTRIBUTING.md) · [安装与构建](../README.zh-CN.md#快速开始) · [版本记录](../CHANGELOG.md) · [历史归档](archive/README.md)

## 启动器本体开发

| 我准备做什么 | 从哪里开始 |
| --- | --- |
| 第一次修改客户端，判断新功能放在哪里 | [开发总规范](development/README.md) |
| 写 C#、处理设置保存、安装并发或游戏进程 | [架构与代码](development/architecture.md) |
| 设计页面、设置项、弹窗和键盘交互 | [WinUI 设计](development/design.md) |
| 选择测试、验证失败恢复、提交 PR | [验证方法](development/verification.md) · [贡献指南](../CONTRIBUTING.md) |

## 使用与排障

| 我想了解 | 从这里开始 |
| --- | --- |
| 如何切换、备份或恢复存档 | [多存档使用说明](save-profiles.md) |
| 如何保存和应用一组工坊配置 | [创意工坊配置方案](workshop-presets.md) |
| 如何从网页打开启动器 | [协议链接](protocol-link.md) |
| AI 可以读取哪些本机文件 | [AI 接入与本机文件](ai-local-files.md) |
| 部署失败、启动早退和崩溃如何区分 | [故障分类与排查](launch-failure-reports.md) |

## 扩展开发

- 为 Mod 添加设置界面时，从 [Mod 菜单](mod-menu.md) 和[基础控件示例](examples/community.example.vi-menu.json)开始。音乐播放控制另见 [Better Radio 联调说明](betterradio-author-handoff.md)。
- [插件开发](../plugins/README.md)和 [VISE 脚本包](distribution/vise-scripts.md)分别说明两类扩展的接入方式。
- [制作与导入 2.0 主题](theme-v2.md)，含 XML 组件、网页背景、动画、音效、最低版本和[四个示例](theme-examples/)。
- 原有加载媒体可参考 [Minecraft 主题](minecraft-theme.md)。旧分发目录见 [1.x 媒体兼容说明](distribution/themes.md)。
- [官方 AI 表情包](ai-official-memes.md)记录资源授权、包格式与校验方式。

## 端口与更新

- 核对版本适用范围、启动入口和工作目录时，先读[端口版本与启动契约](repository-launch-contracts.md)。
- [仓库分发](distribution/README.md)汇总目录字段、构建发布和下载行为。启动器自身的更新流程见[更新模块](../Updates/README.md)。

## 设计背景

[早期启动逻辑研究](launch-reference.md)基于特定上游提交。[设置迁移方案](settings-consolidation-plan.md)解释了迁移设计。查找当时的代码评审、问题调查和验收范围，请按日期浏览[历史归档](archive/README.md)。
