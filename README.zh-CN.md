<div align="center">

# Launcher VI

**面向 Windows 的原生 WinUI 3 桌面启动器——集中管理社区 PC 移植构建、星探性能数据库、创意工坊模组与主题、多槽位存档、哦鲸鲸 AI 诊断与多源签名更新。**

[**English**](./README.md) | **简体中文**

[![版本](https://img.shields.io/github/v/release/YunxiRamito/LauncherVI?sort=date&label=版本)](https://github.com/YunxiRamito/LauncherVI/releases/latest)
[![WinUI 3](https://img.shields.io/badge/UI-WinUI%203-0f6cbd)](https://learn.microsoft.com/windows/apps/winui/)
[![Windows 10](https://img.shields.io/badge/Windows-10-0078d4)](https://www.microsoft.com/windows/windows-10-specifications)
[![Windows 11](https://img.shields.io/badge/Windows-11-5b5fc7)](https://www.microsoft.com/windows/windows-11)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512bd4)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![许可证](https://img.shields.io/badge/许可证-PolyForm%20Noncommercial%201.0.0-6b5cff)](./LICENSE.md)
[![BSC](https://img.shields.io/badge/BSC-0x2620...7777-f0b90b)](https://bscscan.com/address/0x262051be83a2f8faa363476b846214de01be7777)

<br>

<img src="assets/readme/launcher-intro.gif" alt="Launcher VI 2.0 开场动画，过渡至赛博城市海湾大桥主页（24 FPS 无缝循环）" width="100%">

*Launcher VI 2.0 开场字标动画与内置 **赛博城市（Cyber City）** 主题展示（24 FPS 尾帧渐变无缝循环）。*

</div>

---

[开发总规范](docs/development/README.md) · [贡献指南](CONTRIBUTING.md) · [使用与开发文档](docs/README.md) · [版本记录](CHANGELOG.md) · [历史归档](docs/archive/README.md) · [English README](./README.md)

> **升级至 2.0 说明：** [Launcher VI 2.0 正式版](https://github.com/YunxiRamito/LauncherVI/releases/latest) 支持从 `1.2.1` 在启动器内直接更新。更早的 `0.x` / `1.x` 版本请先更新到 `1.2.1`，再检查一次更新。独立安装的 `Launcher VI Preview` 使用单独的目录与数据，请下载正式版安装器进行全新安装。如需找回 2.0 升级前的本地设置，请参阅[设置恢复说明](docs/settings-upgrade-recovery.md)；完整变化见[更新日志](CHANGELOG.md)。

## 项目介绍

**Launcher VI** 是一款基于 **WinUI 3** 与 **.NET 8** 开发的原生 Windows 桌面客户端，将社区 PC 移植构建目录、部署与着色器预编译、按槽位存档管理、星探硬件性能数据库、创意工坊模组与主题、哦鲸鲸 AI 排障助手，以及多源 RSA-PSS 签名自更新整合在统一的 Fluent 界面中。

上方版本徽章会自动读取 GitHub 最新正式发布标签，无需手动维护版本号。

## 主要功能

- **四页导航与全局搜索（`Ctrl+K`）**——顶栏整合**首页、数据库、创意工坊、设置**四大页面，支持 `Alt+左方向键` 与鼠标后退键逐层返回。按 `Ctrl+K` 随时检索仓库、工坊内容、设置项与常用操作；按 `Ctrl+J` 打开**任务中心**，支持断点续传下载的暂停/继续以及本次会话共享限速。
- **赛博城市视觉体系与主题引擎 2.0**——内置完整的 **赛博城市（Cyber City）** 场景：首页为**海湾大桥**（深色默认日落、手动浅色切换日出），数据库配**航海图与罗盘**，创意工坊配**船坞**，设置页配**灯塔**。同时支持云母 / 亚克力 / 纯色材质、Wallpaper Engine、本地图片/视频壁纸、独立选择的动效与界面音效，以及最大 128 MiB 的 `.vitheme` 2.0 主题包（支持 XML 布局定制、玻璃折射材质、`Ctrl+Shift+E` 实时编辑布局，`Ctrl+Shift+F12` 或 `--safe-appearance` 一键回到原生外观）。
  - 网页/视频主题动画需 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)（最低版本 `89.0.774.44`）。缺失或过旧时仍保留常规外观、已安装主题包与按键音效。
- **构建部署、端口专项配置档与「上次正常运行」**——查看社区端口构建、硬件说明与发布记录，支持在线校验部署及按主程序 SHA-256 扫描纳管本机已有端口目录；启动前自动核对运行环境、缓存盘空间、Mod 前置与显卡参数；内置云端热同步的端口专项配置档（`launch-profiles.json`），支持五档快捷画质预览与着色器/管线预编译；异常退出后可对照「上次正常运行」记录，试用兼容画质而不破坏现有版本与存档。
- **数据库（星探性能数据与估帧）**——查看星探全站概览、各仓库与显卡实测表现、硬件分布、运行稳定性、服务器状态与本机「我的数据」报告；支持收藏仓库与版本并双版本对照，通过 **What's my FPS?** 估算帧率，并在首页展示 **PortWatch** 可玩性榜单。
- **创意工坊（Mod、模组包、插件与主题）**——支持搜索、多维排序、收藏、最近浏览、批量安装与离线缓存浏览：
  - **模组包（Mod Packs）**：支持堆叠卡片展示、必装/可选组件独立增减、逐组件检查更新/锁定/跳过、校验值补缺修复，以及原生 `.vi-menu.json` 配置菜单（见[Mod 菜单说明](docs/mod-menu.md)）。
  - **声明式与代码插件**：基于 `LauncherVI.PluginApi` 公开契约，支持即拖即用与单插件能力授权（见[插件开发指南](plugins/README.md)），内置原生**弹幕**小组件。
  - **主题管理 2.0**：在「创意工坊 → 主题管理」集中浏览静态图集、筛选、批量卸载或导入本地 `.vitheme`（见[主题制作指南](docs/theme-v2.md)）。
- **按槽位管理存档**——自动存档与 `01–15` 号手动槽位分开展示，支持添加本机备注、预留空槽、从内置序幕新建存档、批量导入文件夹 / ZIP / SARC 进度并在覆盖前自动备份，以及多存档组切换（见[多存档使用说明](docs/save-profiles.md)）与完整备份还原。
  - 选中存档可「导出槽位 ZIP」。压缩包保留该槽位的原有目录结构，不带同级的玩家资料文件。要一并保留玩家资料，请用完整备份。本地导入、导出无需登录。
- **使用云存档**　首次启动游戏前选择「启用」或「登录并启用」。选择「不启用」会记住决定，「稍后再说」会在下次启动游戏前再问。可随时在「游戏存档」页更改。开启授权只适用于本机选定的启动器账号。
  - 每次在线启动游戏前，启动器会下载账号最新备份，验证完整性，并用 SHA-256 核对它与本地最新存档的游戏进度。进度相同直接启动。进度不同会展示双方的任务名、槽位、修改时间、大小和哈希摘要，另列出云端备份时间。默认保留本地。离线或校验失败也可使用本地进度。
  - 选择使用云端进度时，启动器会先备份再替换弹窗指定的手动槽。若本地最新的是自动存档，会把云端进度放入空闲手动槽，保留自动存档。没有可用空槽时，请在「游戏存档」页自行选槽。确认后若账号、目标或进度变动导致替换失败，本次启动会停止。
  - 正常退出游戏时，若能确认当前玩家档案和游戏实际写入的目录，启动器会自动备份本次更新的最新一份进度。也可以选中一个槽位，点「备份到云端」。也可登录[官网控制台](https://console.ramirinko.top/admin/#/launcher/cloud-saves)下载自己的备份。备份提示遵循通知和免打扰设置。
  - 打开「云存档」，按槽位和备份时间选择一份，点「恢复到槽位」。新设备请先在游戏中保存一次以建立本机玩家档案。恢复前会校验数据，优先推荐空槽。把存档恢复到已有槽位时，需要确认「备份并替换」。
  - 每个账号最多 20 份，每份最多 32 MiB。达到上限后请手动删除不再需要的云端备份。关闭开关不会删除已有备份，删除云端版本也不会删除本地进度。
- **哦鲸鲸 AI 诊断与内置 MCP 服务**——内置 AI 助手「哦鲸鲸」支持官方服务与自定义 OpenAI 兼容接口，按实际退出时间与版本证据排查闪退（针对退出码 `1`、`2`、`78`、`0x887A0004` 提供分步建议），支持脱敏起草与持续跟进官网 QA / GitHub Issue；同时内置零端口 stdio JSON-RPC 2.0 MCP 服务（`LauncherVI.exe --mcp`，见[AI 接入与本机文件](docs/ai-local-files.md)）。
- **多源路由、连接状态监测与签名自更新**——网站线路、仓库下载（Cloudflare R2 / CC，支持自动回退 R2）与启动器更新各自选源；启动器更新内置 8 源自动测速、RSA-PSS 验签与独立进程 `UpdateHelper` 回滚保护；网络受限或离线时在账号旁给出状态提示，每 60 秒自动重测并支持「本次启动保持离线」。
- **配置传输**——支持通过文件、可读分享码或自选同步文件夹跨设备迁移启动器偏好、通用画质与当前仓库专项游戏配置，导入前逐项展示差异，绝不包含账号凭据、本地路径或游戏存档。

## 界面截图

### 首页 — 赛博城市（日落 · 深色模式）

<img src="assets/readme/launcher-home.webp" alt="Launcher VI 2.0 赛博城市日落主题首页" width="100%">

### 赛博城市日出与核心功能页

| 赛博城市 — 日出（浅色模式） | 数据库 — 星探概览与硬件基准 |
| :---: | :---: |
| <img src="assets/readme/launcher-home-light.webp" alt="Launcher VI 2.0 赛博城市日出浅色主题首页" width="100%"> | <img src="assets/readme/launcher-database.webp" alt="Launcher VI 2.0 数据库页面，展示星探基准数据与航海图插画" width="100%"> |
| **创意工坊 — Mod、模组包与主题** | **设置 — 14 项分类总览与全局搜索** |
| <img src="assets/readme/launcher-workshop.webp" alt="Launcher VI 2.0 创意工坊页面，展示船坞横幅与模组卡片" width="100%"> | <img src="assets/readme/launcher-settings.webp" alt="Launcher VI 2.0 设置总览页面，展示 14 项分类与灯塔插画" width="100%"> |

## 快速开始

### 直接安装（推荐普通用户）

下载最新正式版自包含安装包（已内置 .NET 8 与 Windows App Runtime 1.8，无需手动补装运行库）：

- **GitHub Releases（最新正式版）：** [LauncherVI Releases](https://github.com/YunxiRamito/LauncherVI/releases/latest)
- **R2 固定安装包直链：** [`LauncherVI-Setup-latest.exe`](https://dl.ramirinko.top/launcher/setup/LauncherVI-Setup-latest.exe)

### 运行与构建要求

- Windows 10 版本 1809（内部版本 17763）或更高版本 / Windows 11（`x64`）
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（正式出包锁定 SDK `8.0.425` / 运行时 `8.0.31` 以维持热更新运行时指纹一致）
- Windows App SDK `1.8` 运行时（框架依赖调试构建所需）
- PowerShell 7（`pwsh`）与 Node.js 20+（用于压缩内嵌资源与运行配套服务/主题播放器测试）

### 从源码构建

```powershell
$env:DOTNET_CLI_HOME = Join-Path $PWD '.build-state/dotnet-home'
$env:NUGET_PACKAGES  = Join-Path $PWD '.build-state/nuget-packages'

# 修改源 JSON 后先重新压缩内嵌 .gz 资源
pwsh -NoProfile -File .\tools\Compress-Resources.ps1 -Root .

# 零警告构建（与 GitHub Actions CI 一致）
dotnet build .\LauncherVI.csproj -c Debug -r win-x64 -warnaserror
```

默认 `Debug` 构建采用框架依赖 WinUI 配置，构建输出与 NuGet 包缓存均保存在项目目录内。

### 运行定向检查

```powershell
dotnet run --project .\tests\module-isolation\ModuleIsolationChecks.csproj -c Debug
dotnet run --project .\tests\repository-builds\RepositoryBuildChecks.csproj -c Debug
dotnet run --project .\tests\workshop-store\WorkshopStoreChecks.csproj -c Debug
dotnet run --project .\tests\adapter-contract\AdapterContractChecks.csproj -c Debug
dotnet run --project .\tests\precompile-progress\PrecompileProgressChecks.csproj -c Debug
dotnet run --project .\tests\plugin-manifest\PluginManifestChecks.csproj -c Debug

node --test .\server\test\server.test.js .\server\test\vi-console.test.js
node --test .\server\updates\test\update-feed.test.js
```

所有检查均在隔离目录使用合成数据运行，不会部署服务或改动生产账号。完整按模块选测表见[验证方法](docs/development/verification.md)。

## 架构与目录结构

Launcher VI 2.0 围绕零 WinUI 依赖的 **`Core` 主干** 与 **12 个独立业务模块** 组织代码（详见 [Core 与十二个业务模块](docs/development/module-architecture.md)）：

| 路径 | 职责说明 |
| --- | --- |
| `src/Core/` | 模块管理器、窗口级生命周期、类型化事件总线、异常隔离与健康快照。 |
| `src/MainWindow/`、`src/Shell/` | 四页主外壳、赛博城市场景与字标开场、全局搜索（`Ctrl+K`）、任务中心（`Ctrl+J`）与托盘宿主。 |
| `src/Account/` | 账号登录、令牌续期、会话隔离与个人偏好。 |
| `src/Launch/`、`src/Engine/` | 启动预检、端口启动契约、着色器预编译、进程追踪、退出诊断与端口 INI/键位配置引擎。 |
| `src/Repository/` | 社区端口目录、版本选择器、分阶段部署与本地目录扫描纳管。 |
| `src/Save/` | 多存档组、`01–15` 槽位操作、本机备注、历史备份与防冲突导入/导出。 |
| `src/Workshop/`、`src/Mod/` | 创意工坊发现页、模组包部署、依赖解析、组件补缺修复与 `.vi-menu.json` 配置会话。 |
| `src/Theme/` | 赛博城市场景、`.vitheme` 2.0 主题、XML 布局引擎、实时布局编辑器、WebView2 壁纸/媒体播放与界面音效。 |
| `src/Plugins/`、`LauncherVI.PluginApi/` | 插件宿主、单插件能力授权、声明式 `UiNode` 渲染与公开插件契约程序集。 |
| `src/Ai/`、`src/Mcp/` | 哦鲸鲸 AI 抽屉、证据优先诊断、问题起草/跟进，以及 stdio JSON-RPC 2.0 MCP 服务。 |
| `src/Connection/` | 多源路由（R2 / CC / 主备域名 / IP 回退）、代理配置与受限/离线状态监测。 |
| `src/Widgets/` | 主页小组件画布、PortWatch 与 FPS 卡片、长按拖动手势（`WidgetHoldGesture`）与内置弹幕小组件。 |
| `src/Settings/` | 14 项分类设置总览、深度设置搜索、个性化弹窗、配置传输与升级设置恢复。 |
| `Updates/` | 八源自动测速更新客户端、RSA-PSS 验签与运行时指纹校验、独立进程 `UpdateHelper`。 |
| `InfoHost/` | 独立 WinUI 桌面通知进程，不抢占游戏焦点。 |
| `launch-profiles.json` | 内置端口专项启动配置档定义（压缩为 `Resources/compiled/launch-profiles.json.gz` 内嵌）。 |
| `server/`、`tests/`、`docs/` | 配套管理控制台、50 余套定向无头与 UI 回归检查，以及开发与扩展编写文档。 |

## 能力边界与安全说明

- 本仓库**不包含游戏可执行文件、游戏资源或未确认再分发权利的媒体**；已发布的社区构建制品仍受其上游许可证与分发条款约束。
- 更新客户端仅接受通过内置受信任公钥 RSA-PSS 验签、SHA-256 校验、文件长度、通道及运行时指纹核对的程序包。
- 签名私钥、生产凭据、服务器配置与原始玩家故障回执均不存放在本公开仓库中。

## 许可证

源码采用 [PolyForm 非商业许可证 1.0.0](./LICENSE.md)。第三方组件与素材继续遵循[各自的许可证](./licenses/)。

## 相关链接

- [Launcher VI 官网介绍页](https://vi.ramirinko.top/launcher/) · [在线更新日志](https://vi.ramirinko.top/changelog/)
- [创意工坊编写文档](https://vi.ramirinko.top/workshop/docs/)（插件、Mod、Mod 菜单与 2.0 主题）
- [GitHub Releases](https://github.com/YunxiRamito/LauncherVI/releases) · [GTAHub 镜像仓库](https://git.gtahub.st/KitamaruRamito/LauncherVI)
- BSC 社区代币合约（非投资建议）：`0x262051be83a2f8faa363476b846214de01be7777`（[BscScan](https://bscscan.com/address/0x262051be83a2f8faa363476b846214de01be7777)）
