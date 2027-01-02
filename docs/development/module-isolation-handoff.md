# Launcher VI 2.0 模块化交接

[PR #300](https://github.com/YunxiRamito/LauncherVI/pull/300) 以 2.0.0.2 的 `425349ce` 为集成基线，承接 [#281](https://github.com/YunxiRamito/LauncherVI/pull/281)。按 [Core 与十二个业务模块](module-architecture.md) 查找状态归属。当前结论见[集成复验](module-isolation-plan.md#集成复验)，历次结果按候选版本分别保留。

## 开发总结与接手顺序

按原口径已覆盖 108/109 项。代码集成以隔离数据、受控进程、运行时一致性和远程 CI 为依据。P5 的 3C 保留为正式发版前的实机检查。合并代码不代表可以推送更新包。

|阶段|交付内容与复查入口|验收|
|---|---|---|
|P1|ModuleManager 管理窗口内各模块的启动、取消、订阅及清理，按接收方处理异常|25/25|
|P2|[窗口职责清单](mainwindow-boundaries.md)覆盖 83 个分部类文件和 1 个命令索引。启动、安装、重试及退出交给业务模块|36/36|
|P3|账号、设置和部署由所属会话写入，检查登录身份、版本及迟到结果|30/30|
|P4|每个 DLL 使用独立工作进程。兼容接口仍需显式授权和重启。进程隔离不能替代操作系统权限控制|11/11|
|P5|回归、实窗与故障注入已执行。游戏内联动待验|6/7|

### 本地验证范围

- 生产代码 d143f18c 通过本地 CI 清单 29/29、模块隔离 544 项、游戏退出 301 项、启动和通知故障注入 36/36。托盘独立发布复验挂载成功并隐藏 3/3，覆盖层和原生弹幕完成异常及恢复回放。
- 预览信任配置的自包含发布包通过原生探针、实窗响应和正常退出。隔离更新助手完成模拟回滚。正式签名升级和真实系统输入法仍需单列验证。文件符号链接清理夹具跳过。系统 dotnet 直接运行自包含 LauncherVI.dll 曾退出，原因未定。正常入口使用 LauncherVI.exe，参见[验证方法](verification.md)。
- 4d20c01d 复制 Better Radio 2.4.1 完整插件至独立用户目录，启用后启动发布版并正常关闭，启动日志未见插件报错。用该版本 BetterRadio.Quick.dll 配合仓库测试清单运行 tests/plugin-manifest/host，278 项通过，含卡片渲染、启动交接、独立重载和旧进程回收。fixed 组件异常来自故障注入夹具。工坊目录列出 2.4.5，未返回包地址。未验证新版、网易云账号登录、播放或游戏内联动。

### 3C 实机验收记录

维护者使用独立游戏副本和可丢弃的测试存档，先保留可恢复备份。每项记录 PR 提交号、启动器版本、游戏及端口版本、插件版本、预期、实测和脱敏日志。以下仅在真实环境复验后勾选。

- [ ] 启动并进入游戏。检查窗口交接、托盘恢复，确认正常插件在同伴失败时仍可用。
- [ ] 建立可区分的 A、B 两份进度。分别选择并进入游戏，核对读档内容。保存 A 后确认 B 未被覆盖。
- [ ] 正常退出，检查进程回收、窗口恢复、存档备份及再次启动。将备份还原到测试副本并核对进度。
- [ ] 分别验证主动停止、异常退出和重试失败。确认无重复启动、窗口可操作、存档可恢复、旧会话不影响新会话。
- [ ] 在正式签名的候选安装包复验升级及回滚。异常时暂停发布，附复现步骤，勿上传真实存档、账号信息或原始个人路径。
- [ ] 双屏使用不同缩放比例，往返移动窗口并检查插件卡片、浮层和点击区域。检查实际系统输入法与手动选档。

### 历史验证依据

以下历史记录中的进程内兼容、托盘未挂载只描述当时的候选版本。当前 DLL 由独立工作进程承载，旧接口仍需显式授权并重启。

27A 至 27B 已将卡片、公告、端口检查、图标和协议监听交给装配层，协议分发与过期判定归 ProtocolRequests。模块隔离 489 项、单实例和公告检查通过，DLL 与 EXE 窗口均可响应并退出。26P、26U 已补验真实系统托盘挂载与恢复，详见计划表。26Z 本地 CI 29/29 对应 `7f4f3397`。

历史候选 `c79fc1fe` 的本地 CI 29/29 组、启动故障注入 31/31、模块隔离 438 项和插件清单 312 项通过。远程覆盖层、独立弹幕卡死后同伴响应与重启、端口批处理通过。延迟退出实测附着结果为 false，4X 仍缺系统托盘证据。已恢复普通 Debug 构建。24O 至 24Y 的新增验证没有替代实机验收。

历史候选 `7955896c` 的本地 CI 29/29 组和插件宿主 440 项通过。24M 补验回环下载，24N 补验真实 WinUI 必需项弹窗和取消队列，按计划表核对 96/109 项。

历史候选 `f7858ef2` 核对 83/109 项。该版本的隔离窗口部署写锁双向回放和部署 128 项通过，已恢复普通 Debug 构建。此前 `5d178497` 已通过本地 CI 29/29 组、插件宿主 262 项、设置提交 166 项、模块隔离 410 项和游戏设置会话 113 项。显卡提醒仅验证偏好写入，未应用驱动设置。仍有窗口业务待拆，旧 DLL 显式进程内兼容存在阻塞风险，实机游戏和正式签名更新未验收，暂不提交 PR。

历史候选 `8024af88` 的启动故障注入 31/31，端口批量更新、弹幕及远程覆盖层故障恢复通过。延迟退出仅覆盖任务栏回退。云档回环与四语 WinUI 通过。

历史候选 `5391a73` 的结果如下。本地 CI 分组通过 29/29，设置提交 151 项、模块隔离 389 项、游戏会话 113 项通过。第 19 轮 `a4b6038` 的欢迎页目录草稿已通过引擎 664 项检查。预览信任配置的自包含 win-x64 产物通过运行时探测及隔离更新回滚，文件符号链接清理因本机不支持而跳过。正式签名更新、实机存档联动仍需独立验收。

- 26A 起所有 DLL 均在独立工作进程加载，内置弹幕也在其中。逐插件兼容模式仅提前启动工作进程 WinUI，仍要求风险确认、重启和有效授权。禁止自动回退到宿主执行。直接修改主窗口对象的插件需要改用公开接口。
- `12ffc2a` 在本地通过 29 个 CI 分组项目和 31 个窗口故障注入场景。插件宿主 156 项（含原生选择器及 Better Radio）、插件清单 312 项、模块隔离 300 项通过。远程覆盖层验证了卡死、崩溃、同伴响应、重启和重新挂载，端口批量更新验证了离线取消与写锁恢复。
- 未验收项包括可见窗口和系统输入法、插件兼容性、真实游戏选档与异常恢复、正式升级包和远端 CI。此前各批次通过的专项仅对应各自提交，候选发生变化时重新验证。

## 接手步骤

当前的[内置弹幕](module-architecture.md#隔离的限制)随主程序编译，复用插件宿主的设置和服务。前文的弹幕工作进程记录仅适用于历史版本。检查首页按钮时，分别运行[访客和模拟登录回放](verification.md#首页弹幕重新启用)。远程覆盖层回放用于检查外部插件。

在干净的 Windows 工作副本中执行。先按[开发验证说明](verification.md)准备桌面构建环境，给 `GTAVI_TMP` 分配本轮独占的测试目录。托管工作区由运行器提供。旧着色器用例会应用实际的隐私路径规则，请使用普通目录名，避免包含 `session` 等敏感关键字。

```powershell
$candidate = git rev-parse --verify 'HEAD^{commit}'
if ($LASTEXITCODE) { throw '请先取得包含候选提交的工作副本' }
Write-Host "本轮候选 $candidate"
git log --oneline 425349ce..HEAD
git diff --check 425349ce...HEAD
dotnet build LauncherVI.csproj -c Debug -r win-x64 -p:LauncherSkipNativeBootstrap=true -warnaserror
dotnet run --project tests/module-isolation
dotnet run --project tests/launch-actions -- $env:GTAVI_TMP
dotnet run --project tests/game-exit
dotnet run --project tests/account-session -- --callback-only
dotnet run --project tests/workshop-store -- --mod-menu
dotnet run --project tests/workshop-store -- --packs
dotnet run --project tests/workshop-store -- --mod-updates
dotnet run --project tests/workshop-store -- --update-notifications
dotnet run --project tests/workshop-store -- --install-notifications
dotnet run --project tests/appearance-accent
dotnet run --project tests/connection-smoke -- --settings-commit
dotnet run --project tests/plugin-manifest -- --startup-policy
dotnet run --project tests/plugin-manifest -- --launch-contract
# 原生插件按 verification.md 的独立宿主步骤执行，测试目录应为空
dotnet run --project Updates/test/UpdateChecks.csproj -- $env:GTAVI_TMP --coordinator-only
dotnet run --project tests/settings-commit
dotnet run --project tests/launch-recovery
dotnet run --project tests/launch-progress
dotnet run --project tests/game-settings-session
dotnet run --project tests/shader-cleanup
```

上述命令按改动选用。插件宿主探针需要先构建 Debug win-x64。完整回放在运行插件宿主前设置 `$env:VI_PICKER_TEST="1"`，将 `$env:VI_RADIO_TEST_DLL` 指向本地 BetterRadio.Quick.dll。上述启动器构建跳过原生引导，只覆盖托管桌面部分。需要复现窗口故障时，在独立测试目录执行以下命令。脚本会启动多个窗口，结束后重新构建普通版本。带注入开关的产物不得发布。

```powershell
dotnet build LauncherVI.csproj -c Debug -r win-x64 -p:LauncherModuleFaultTests=true -p:LauncherSkipNativeBootstrap=true
pwsh -File tests/module-isolation/verify-startup.ps1 -Overlay -RemoteOverlay
pwsh -File tests/module-isolation/verify-startup.ps1 -DanmakuReload
pwsh -File tests/module-isolation/verify-startup.ps1 -DanmakuReload -SignedIn
pwsh -File tests/module-isolation/verify-startup.ps1 -PortBatch
pwsh -File tests/module-isolation/verify-startup.ps1 -TrayExit
pwsh -File tests/module-isolation/verify-startup.ps1
dotnet build LauncherVI.csproj -c Debug -r win-x64 -p:LauncherSkipNativeBootstrap=true
```

`-TrayExit` 使用受控子进程模拟游戏，验证最后一个进程结束后启动器自行退出。结果中的 `tray attached=False` 只覆盖任务栏回退，实际通知区图标仍须在可注册图标的桌面验证。

要重放进程外插件的连续故障，请先恢复普通 Debug 构建，在测试用 PowerShell 中执行以下命令。每轮检查一个故障进程和一个健康同伴。每五轮触发垃圾回收并记录旧实例、宿主句柄及私有字节，观察多轮趋势。该检查不能替代长时间可见窗口运行。

```powershell
$env:VI_WORKER_CYCLES = '120'
try {
    dotnet run --project tests/plugin-manifest/host
    if ($LASTEXITCODE) { throw '插件重复故障回放失败' }
} finally {
    Remove-Item Env:VI_WORKER_CYCLES -ErrorAction SilentlyContinue
}
```

覆盖层回放会驱动 WinUI 编辑器的组合输入处理逻辑。仍须在真实系统输入法下验证选词、回车、焦点和草稿同步。

只复测一个故障点时可执行 `pwsh -File tests/module-isolation/verify-startup.ps1 -ModuleName InitializeLauncherNotices`。该脚本设置 `LAUNCHER_VI_PROBE=repository`，会主动跳过开场动画。验收默认动画时应关闭测试探针，使用默认动效、已完成引导的隔离数据冷启动。托盘恢复和协议唤起不适合作为默认开场的验收依据。

## 本轮之后从哪里继续

1. [GameLaunchFlow](../../src/Launch/GameLaunchFlow.cs) 接管准备期，[GameProcessHandoff](../../src/Launch/GameProcessHandoff.cs) 负责进程交接。[运行采样](../../src/Launch/GameRunSampling.cs)、[退出判定](../../src/Launch/GameExitFlow.cs) 与 [重试](../../src/Launch/GameExitRetry.cs) 共用 [同一次启动](../../src/Launch/LaunchSessions.cs)。后续拆分窗口里的启动计划衔接和弹窗协调时，保留准备中断后继续观察进程的路径。
2. [账号偏好](../../src/Account/AccountPreferences.cs)、[更新发现](../../src/Updates/UpdateDiscovery.cs) 和 [包传输](../../src/Updates/UpdatePackageTransfer.cs) 已有迟到响应与取消回放。检查剩余窗口逻辑时区分网络下载和已验签的本地暂存包，后者可离线交接。
3. [工坊绑定](../../src/Settings/SettingsPane.WorkshopBindings.cs) 有检查、安装及解绑的回放。新增通知要标明接收方，保留主动请求的返回值。[外观写入](../../src/Settings/LauncherAppearance.Commit.cs) 在替换主文件后才轮换备份。桌面与 MCP 共用写入锁，第三方编辑器不参与该锁，替换前的内容复核无法彻底消除外部竞争。
4. 转正式评审前，用隔离游戏副本验证窗口交接、停止、崩溃、重试失败、选档与恢复。使用候选安装包验证升级后启动及回滚。按[验证说明](verification.md)核对插件开关的四语交互并检查实际窗口布局。子进程、离屏控件、模拟 HTTP 和合成安装目录只覆盖各自场景。远端 CI、注入结果和实机验收都要记录对应的提交号。

## 回退

本轮增量以 `099021f` 为对照。旧版无法核验新的 `mods-dir` 核心 DLL 清单。回退前先用支持该清单的版本备份个人配置并卸载对应模组包，保留其他工坊安装记录。详见[模组包中的菜单](../mod-menu.md#模组包中的菜单)。

未合并时保留交接分支，另用独立工作副本构建上游基线进行对照。若已合并，按实际合并方式回退该 PR 的合并提交或对应提交组。保留存档、备份、用户设置和插件目录。旧版宿主可能不识别严格模式，回退前在隔离环境禁用第三方 DLL，并重新验证加载策略。

[开发总结](module-isolation-summary.md) · [历史审计](module-isolation-audit.md) · [开发约定](../../AGENTS.md)
