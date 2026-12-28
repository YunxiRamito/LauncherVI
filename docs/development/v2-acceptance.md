# Launcher VI 2.0 升级与功能验收

参阅[验证方法](verification.md)、[升级设置恢复](../settings-upgrade-recovery.md)和[持续集成](../../.github/workflows/ci.yml)。

## 两条开发线的差异

对照 [1.2.1 候选改动](https://github.com/YunxiRamito/LauncherVI/compare/40a9190...b0c6717) 和 [2.0 本轮集成前的代码](https://github.com/YunxiRamito/LauncherVI/tree/f5d9d79)。1.2.1 改动的 55 个路径中，20 个在两条线的 Git 文件对象完全相同。其余 35 个还包含界面结构、测试和资源的差异。文件数只用于确定审查范围。

| 范围 | 对照结论 | 需要保留的验收条件 |
| --- | --- | --- |
| 存档 | 2.0 原来已有后台扫描，1.2.1 额外检查页面是否可见、存档组是否仍匹配、当前操作是否结束。本轮重点对齐这部分。 | 扫描中切组或离开后，旧结果不能覆盖新列表。备份期间不能用旧选择执行删除、导出和分享。 |
| 下载与预编译 | 2.0 额外支持按摘要查找可续传的临时文件，缓存目录逻辑已拆到 `LauncherPrecompile.CachePaths.cs`。 | 验证自动切源保留进度，取消不切源。预编译取消不再起进程，双路输出不交错写入状态。 |
| 更新 | 2.0 启动时复核暂存包并恢复待安装状态，保留退出时的交接逻辑。 | 复核期间手动检查只追加一次。任务面板和设置显示同一进度，游戏运行期间不提前替换程序。 |
| 个性化 | 2.0 保留海湾主题、四页导航和自己的壁纸迁移规则。 | 显式自定义壁纸颜色可读回。旧版跟随壁纸的配置不应误启用账号色。仅自定义背景可手动选色。 |
| 工坊、通知与助手 | 2.0 工坊另有仓库写锁和当前页面判断。通知与助手仍需检验过期回调。 | 离开页面后旧确认框不再出现。收起中的通知不能操作。删除对话后旧回复不能写回续答。 |

## 选择对应专项

在独立的 Windows 测试环境中，从项目根目录打开 PowerShell 7。指定全新的绝对临时目录 `GTAVI_TMP`，测试使用合成数据，不复用真实配置、游戏或账号。主程序构建与运行时检查参见[验证方法](verification.md)。每次选一个专项，在新的会话中先执行准备段，再执行需要的命令。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$env:GTAVI_TMP -or ![IO.Path]::IsPathFullyQualified($env:GTAVI_TMP)) { throw 'Set an isolated GTAVI_TMP first' }
$fixture = Join-Path $env:GTAVI_TMP ([guid]::NewGuid().ToString('N'))
$env:GTAVI_TMP = (New-Item -ItemType Directory -Path $fixture).FullName
```

```powershell
# 1.x 设置迁移或手动导入
dotnet run --project tests/settings-upgrade/SettingsUpgradeChecks.csproj -c Debug
dotnet run --project tests/configuration-transfer/PortableChecks.csproj -c Debug

# 启动前检查、上次正常配置与个人运行记录
dotnet run --project tests/launch-preflight/LaunchPreflightChecks.csproj -c Debug
dotnet run --project tests/launch-recovery/LaunchRecoveryChecks.csproj -c Debug
dotnet run --project tests/personal-reports/PersonalReportsChecks.csproj -c Debug
dotnet run --project tests/repository-builds/RepositoryBuildChecks.csproj -c Debug -- --graphics-advice

# 任务中心、更新复核、断线和离线列表
dotnet run --project tests/task-center/TaskCenterChecks.csproj -c Debug
dotnet run --project Updates/test/UpdateChecks.csproj -c Debug -- $fixture --coordinator-only
dotnet run --project tests/repository-builds/RepositoryBuildChecks.csproj -c Debug -- --download-retry
dotnet run --project tests/repository-builds/RepositoryBuildChecks.csproj -c Debug -- --catalog-routes
dotnet run --project tests/connection-smoke/ConnectionSmokeChecks.csproj -c Debug -- --parallel-download

# 存档、工坊文件预览与依赖
dotnet run --project tests/engine-operations/EngineOperationsChecks.csproj -c Debug -- $fixture --save-backups
dotnet run --project tests/workshop-store/WorkshopStoreChecks.csproj -c Debug -- --file-preview
dotnet run --project tests/workshop-store/WorkshopStoreChecks.csproj -c Debug -- --dependencies
dotnet run --project tests/workshop-store/WorkshopStoreChecks.csproj -c Debug -- --offline-catalog

# 设置索引、窄窗和配色
dotnet run --project tests/settings-search/SettingsSearchChecks.csproj -c Debug
dotnet run --project tests/appearance-accent/AppearanceAccentChecks.csproj -c Debug
```

## 实机验收

| 操作 | 观察结果 |
| --- | --- |
| 分别用 1.1.x、1.2.0 和 1.2.1 生成隔离配置，启动候选版，改一项偏好，退出再打开。另测首次启动、拒写与中断。 | 原有仓库登记、存档、插件启用状态和外观按约定保留。全新安装不创建旧版恢复点。按[恢复说明](../settings-upgrade-recovery.md)先取消，再确认，检查迁移后新增的登记未丢失。 |
| 150% 缩放下用 1464×824 和 960×540 窗口查看四页。切换简中、繁中、英语和日语，重点复查最长文案。 | 首页无任务时保持简洁，标题栏不再承载更新。设置仍有 14 个分类及短说明，能滚动到最后一项。 |
| 从不同页面按 Ctrl+J，在“设置 → 更新”检查同一任务。任务执行时切页、取消，退出后重开。 | 没有重复任务，等待、取消、失败和完成可区分。清空历史不会清掉进行中的任务。会话历史与可续传文件分开验证。 |
| 按 Ctrl+K 搜索设置项、仓库、工坊和上次运行。使用 Esc、Alt+左和鼠标侧键。 | 打开正确目标，不穿透上层对话框。关闭覆盖层后检查原页面、焦点和滚动位置。 |
| 在隔离游戏副本上正常运行两分钟以上，再改画质。分别模拟首窗前退出、强制终止、安全模式和异常退出。 | 只有出现游戏窗口并满足正常退出条件的运行可更新正常记录。仅本次试用不改持久配置，不还原存档或自动替换 Mod。无采样时不展示虚构的帧率。 |
| 用隔离网络环境测试断线、重连、下载恢复。切换工坊分类后返回收藏或历史。 | 缓存失效有明确提示。离线浏览列表不能代替安装凭据或校验。联网后能刷新，切页后旧回调不会打断新操作。 |

如需检查响应时间与资源趋势，使用[隔离窗口测量脚本](../../tests/performance/Measure-Shell.ps1)，按脚本头部要求传入专用进程。记录版本、显示缩放、壁纸类型、样本次数和测量阶段。通知探针跳过网络和引导，时间不能当作正式冷启动成绩。

## 交付与回退

记录候选提交、受影响项目、实际执行的命令和未测项目。对跨仓库 PR，按提交在目标仓库查看 Actions 的任务和步骤。只看到 `action_required` 且没有任务时，需由目标仓库处理，不能记作通过。发布前单独核验签名、运行时、自包含包、真实覆盖安装和故障回退。仅运行上面的专项不能替代这些验收。

发现损坏或跨用户写入时停止验收，保留隔离失败样本。先还原测试副本，再按功能撤回有问题的提交。恢复旧偏好、回退安装包、恢复玩家存档属于三种不同操作，不能用其中一种替代另外两种。
