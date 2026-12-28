<div align="center">

# Launcher VI

**面向 Windows 的桌面启动器，集中管理兼容的社区构建、部署、主题与更新。**

[![版本](https://img.shields.io/github/v/release/YunxiRamito/LauncherVI?include_prereleases&sort=date&label=版本)](https://github.com/YunxiRamito/LauncherVI/releases)
[![WinUI 3](https://img.shields.io/badge/UI-WinUI%203-0f6cbd)](https://learn.microsoft.com/windows/apps/winui/)
[![Windows 10](https://img.shields.io/badge/Windows-10-0078d4)](https://www.microsoft.com/windows/windows-10-specifications)
[![Windows 11](https://img.shields.io/badge/Windows-11-5b5fc7)](https://www.microsoft.com/windows/windows-11)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512bd4)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![许可证](https://img.shields.io/badge/许可证-PolyForm%20Noncommercial%201.0.0-6b5cff)](./LICENSE.md)
[![BSC](https://img.shields.io/badge/BSC-0x2620...7777-f0b90b)](https://bscscan.com/address/0x262051be83a2f8faa363476b846214de01be7777)

<img src="assets/readme/launcher-home.webp" alt="Launcher VI 主页，显示已选择的社区构建和部署操作" width="100%">

</div>

---

[开发总规范](docs/development/README.md) · [贡献指南](CONTRIBUTING.md) · [使用与开发文档](docs/README.md) · [版本记录](CHANGELOG.md) · [历史归档](docs/archive/README.md)

> `main` 已转入 2.0 开发，1.x 在 [1.2.1](https://github.com/YunxiRamito/LauncherVI/releases/tag/v1.2.1) 后停止维护。当前 [2.0 预览版](https://github.com/YunxiRamito/LauncherVI/releases/tag/v2.0.0-alpha.2) 需手动安装，使用独立目录和设置。

## 项目介绍

Launcher VI 是一款基于 WinUI 3 的 Windows 桌面客户端，将社区构建目录、账号个性化设置、部署工具、主题包、连接设置与更新信息集中在一个应用中。

你可以在同一处选择构建、准备本地部署、管理启动器设置，并保持客户端更新。

上方版本徽章会从 GitHub 自动读取按语义版本排序后的最新标签，README 中无需手动维护版本号。

## 主要功能

- **浏览构建来源**：查看仓库资料、构建变体、硬件说明和发布信息。
- **部署兼容构建**：选择构建、下载已发布的制品、验证文件并登记本地部署。
- **个性化启动器**。可选启动器主题、壁纸引擎或自定义背景，可独立设置动画和界面音效。参阅[主题制作、安装与投稿](docs/theme-v2.md)。
  - Windows 10 和 11 均按 WebView2 Runtime 版本检测动画支持。播放器使用本地资源映射，最低版本为 89.0.774.44。缺失或过旧时保留按键音效、已安装的包和常规外观设置。安装或更新 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) 后重启启动器，即可重新选择主题。
- **管理连接与更新**。网站连接、仓库下载、启动器更新各自选源。仓库版本包、依赖及可选组件可使用 R2 或 CC。网站选择 IP 直连时，账号服务与官方 AI 暂停，CC 仓库按访客额度下载。切回域名线路后自动恢复。R2 不受 CC 周额度限制。CC 直连按同一 IP 共享每周用量，访客可用 1500 MB，登录验证成功后上限提高到 3000 MB。每周一北京时间 00:00 重置。自动选择时可回退 R2，手动选择 CC 时可在连接设置里查看用量并切换。启动器更新仍支持八源测速或固定首选源，并验证签名。
- **查看连接状态**。账号旁的盾牌表示正在使用 IP 直连，或某个内置在线功能至少失败两次且 30 秒未恢复。灰色断链表示四条网站线路连续两轮都无法连接。两种模式下启动器每 60 秒重新检测连接。点击图标可查看受影响的功能、立即检测或打开连接设置。自动离线时可选「本次启动保持离线」，暂停自动重连，直到点「恢复在线」或重启启动器。此选项只作用于当前进程内的启动器请求，外部浏览器、游戏、独立 MCP 进程以及插件自行创建的网络连接仍由各自管理。
- **首次启动**。首页的「部署仓库」和「更新仓库」只安装所选版本。安装完成后再次点击才会进入预编译或启动流程。支持专项配置的版本在首次启动时提供主站画质建议，按当前配置档过滤，确认后才应用。未开启星探时可单次查询。登录用户也可以打开 AI 草稿继续咨询。
- **管理本地数据**：在客户端设置游戏路径、存档、缓存和部署目录。
- **导入游戏进度**：在「设置 → 存档」选择文件夹或压缩包，勾选要导入的进度后选择手动槽位。批量导入会为每条进度推荐不同的空位，可以逐项改选。若选择已有进度，先核对任务名和时间，再点「备份并替换」。取消不会改动现有存档。
  - 手动槽位沿用游戏编号 0–14。自动保存槽 15 可以作为来源。导入只写入手动槽位，保留原文件、现有自动存档和玩家设置。要将导入的存档设为默认，请在存档卡片上另行选择。
  - 单独的 SARC 文件夹需要目标已有唯一可识别的玩家档案。若首次使用，请先在游戏里保存一次。多个玩家档案、损坏的容器或不匹配的清单会阻止选槽。完整备份的还原仍使用「还原备份」。

## 界面截图

### 主页

<img src="assets/readme/launcher-home.webp" alt="Launcher VI 主页，显示已选择的 TrustNo1/Darner 构建和一键部署按钮" width="100%">

### 部署中

<img src="assets/readme/launcher-loading.webp" alt="Launcher VI 正在部署构建，并显示停止操作按钮" width="100%">

## 快速开始

### 运行要求

- Windows 10 版本 1809 或更高版本
- Windows 11
- .NET 8 桌面运行时
- 当前版本所需的 Windows App SDK 运行时

### 从源码构建

~~~powershell
$env:DOTNET_CLI_HOME = Join-Path $PWD '.build-state/dotnet-home'
$env:NUGET_PACKAGES = Join-Path $PWD '.build-state/nuget-packages'

dotnet build .\LauncherVI.csproj -c Debug
~~~

默认构建使用框架依赖的 WinUI 配置。构建输出和 NuGet 包缓存保存在项目目录中。

### 运行定向检查

~~~powershell
node --test .\server\test\server.test.js .\server\test\vi-console.test.js
node --test .\server\updates\test\update-feed.test.js
pwsh -File .\server\updates\test\deploy-plan.test.ps1

dotnet run --project .\tests\repository-builds\RepositoryBuildChecks.csproj -c Debug
dotnet run --project .\tests\adapter-contract\AdapterContractChecks.csproj -c Debug
dotnet run --project .\tests\precompile-progress\PrecompileProgressChecks.csproj -c Debug
~~~

这些检查在本机运行，不会部署服务或修改生产账号。

## 目录结构

- <code>src/MainWindow/</code>：主页、账号区、通知、设置入口、主题和更新。
- <code>src/Settings/</code>：通用、外观、启动参数（含端口专项配置档面板、按键录入与首次启动弹窗）、预编译、插件、创意工坊、更新与关于页。
- <code>src/Repository/</code>：构建目录、仓库选择器、部署操作、存档和本地部署管理。
- <code>src/Engine/</code>：目录解析、构建选择、下载、归档处理、端口专项配置档引擎（<code>LauncherPortProfiles</code> / <code>LauncherPortIniStore</code> / <code>LauncherControlsIni</code>）、适配器和部署逻辑。
- <code>src/Widgets/</code> 管理主页小组件。卡片和弹幕按钮共用 <code>WidgetHoldGesture</code>。点按执行原操作，按住约 300 毫秒播放一次「选择」音效并轻微放大，随后拖动，松手保存相对位置。提前快速划过、原地长按和取消均不写入位置。锁定排版保留正常点按。新增卡片通过同一手势接入，避开输入框和卡片内的独立按钮。
- <code>src/Plugins/</code>：插件托管、契约服务与声明式/代码组件加载。
- <code>src/Connection/</code>：连接来源、代理设置和路由。
- <code>src/Theme/</code>：主题包、播放、键盘音效和主题资源。
  - 初始设置的合成封面为可选构建输入。发布前在本地放好官方 `.vitheme`，使用 Chrome、PowerShell 和 `playwright-core` 运行 `node tools/New-ThemePreviews.cjs`。生成的 `themepack/previews/*.jpg` 不随 Git 分发，构建时按主题 ID 和版本嵌入。缺少匹配封面时使用目录中的远程预览。
- <code>src/Shared/</code>：账号客户端、协议激活、窗口尺寸和共享服务。
- <code>launch-profiles.json</code>：内置端口专项启动配置档定义（经 <code>tools/Compress-Resources.ps1</code> 压缩为 <code>Resources/compiled/launch-profiles.json.gz</code> 内嵌）。
- <code>server/</code>：配套控制台、公开介绍页和历史只读更新服务。
- <code>Updates/</code>：八源测速与签名更新清单验证、更新助手。
- <code>tests/</code>：客户端契约、插件清单、更新引擎和仓库部署流程的定向检查。

## 能力边界

仓库不包含游戏可执行文件、游戏资源或未确认可再分发权利的媒体。已发布的社区构建制品仍受其上游许可证和分发条款约束。

更新服务只接受受信发布者签名的程序包。签名密钥、生产凭据、主机配置和正式发布制品均不存放在此源码仓库中。

## 许可证

源码采用 [PolyForm 非商业许可证 1.0.0](./LICENSE.md)。第三方组件继续遵循各自的许可证。通知窗口相关声明见 [InfoHost/THIRD-PARTY-NOTICES.txt](./InfoHost/THIRD-PARTY-NOTICES.txt)。

## 相关链接

- [Launcher VI 介绍页](https://vi.ramirinko.top/launcher/)
- [主题中心](https://1813561458.share.123pan.cn/123pan/posSVv-tp9Z)
- [GitHub Releases 与标签](https://github.com/YunxiRamito/LauncherVI/tags)
- BSC 社区代币合约（非投资建议）：`0x262051be83a2f8faa363476b846214de01be7777`（[BscScan](https://bscscan.com/address/0x262051be83a2f8faa363476b846214de01be7777)）
