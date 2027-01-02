# 验证方法

[开发总规范](README.md) · [架构与代码](architecture.md) · [WinUI 设计](design.md)

涉及 1.x 配置迁移、2.0 任务中心或启动恢复时，先按[2.0 升级与功能验收](v2-acceptance.md)选择对应专项。

从改动可能造成的用户损失选择检查。只改文档时核对命令、链接和公开范围。改动运行代码时，先复现原问题，再用同一输入验证修复。每项测试说明它能证明什么。

## Darner Native 与本地 WingVIn

- 分别运行 `dotnet run --project tests/repository-builds -- --darner-launch` 和 `dotnet run --project tests/repository-builds -- --wingvin`。检查 Darner 直启、显式开启原生窗口、输入变量和离线回退。WingVIn 默认继承原配置，命令行保留手写值、命名配置和游戏参数分隔符，测试目录里的原始 TOML 应保持不变。
- 运行 `tests/engine-operations` 的 `--extras` 专项、`tests/launch-progress` 和 `tests/game-exit`。检查三种 SDK 的选择、编译工作量与管线计数、取消和真实游戏进程交接。Darner 的设置窗口不能触发游玩计时。原生版本在 run 内预编译，离线时也不能回退到 Classic 的 preload。
- 运行 `tests/launch-actions`，再在隔离工作区运行 `tests/ai-native/Run.ps1 -PortProfilesOnly`。在本地 WingVIn 中修改全屏选项，核对预览、保存和重置。切换普通可执行文件再切回，确认参数没有串用。切到 Darner 后应能看到启动窗口选项。
- Windows 上的 `tests/game-exit` 使用两个独立测试进程创建屏外 Win32 窗口。只应隐藏本次进程的 DarnerPreload 窗口，第二阶段重新创建后仍须接管，取消只发送给本次窗口。停止观察时若仍在准备，恢复窗口。用 `tests/ai-v2-context` 检查 WingVIn 画质发现和继承，配置名及预编译策略不能作为画质项。
- 实机验收另行记录。用独立缓存首启 Darner，确认首页及主题加载页显示两个阶段的进度，分别验证取消、续编、完成后自动进游戏和热缓存复用。检查原生进度窗有无闪现，磁盘空间确认框应保留。使用支持的 AMD 显卡检查 WingVIn 实际渲染及存档选择。空目录 dry-run 只能证明参数解析。

## 仓库推荐与显卡筛选

仓库目录维持原有数组结构。每个仓库可选填 `"recommendedFor": ["nvidia", "intel"]`，数组可以包含 `nvidia`、`amd`、`intel`。按当前筛选取各厂商首个兼容且仍可用的推荐，多选时去重。无推荐时沿用原排序。推荐只控制展示，不改变选中仓库、版本、部署资格或启动参数。

- `tests/repository-builds` 的 `--catalog-routes`、`--contracts` 检查旧目录、无效数据、重复推荐、版本门槛和本地契约合并。
- `tests/ai-native/Run.ps1 -VersionBadgesOnly` 用内存目录验证四语推荐标签、部署分组、品牌切换、改选与撤销推荐、焦点所在的选中项以及首页紧凑显示。图标使用 Windows 的 FavoriteStarFill（U+E735）。普通模式使用三色渐变，高对比度下使用系统配色。

合入 `main` 须通过 [CI 工作流](../../.github/workflows/ci.yml) 的 `build-and-test`，并保持分支与最新的 `main` 同步。[合并规则](https://github.com/YunxiRamito/LauncherVI/rules/31027677) 只接受 GitHub Actions 报告的同名检查。改工作流时保留这个任务名和所有 PR 的触发条件。若必须更名，先让新旧任务同时运行，再迁移必需检查并移除旧名称。

## 按改动选最小验证

更新包切源时运行 `dotnet run --project Updates/test/UpdateChecks.csproj -c Release -- $env:GTAVI_TMP --bridge-only` 和同入口的 `--coordinator-only`。验证续传偏移、服务器忽略 Range、前缀损坏、身份与版本校验、切网和取消清理。

目录传输使用 `dotnet run --project tests/connection-smoke -- --catalog-transfer`、`tests/repository-builds` 的 `--catalog-routes` 和 `--contracts`、`tests/workshop-store` 的 `--offline-catalog`。核对匿名请求共享、认证隔离、304、离线重连及部署前复验。星探摘要使用 `tests/scout-telemetry`、`tests/ai-v2-context` 和 `tests/version-fps`。弹幕空闲同步使用 `dotnet run --project plugins/com.launcher.danmaku/tests -- --preferences`。

独立版 CNF 存档在 Windows 上运行 `dotnet run --project tests/engine-operations -- $env:GTAVI_TMP --save-routes` 及同入口的 `--save-backups`。验证多个服务目录、清单条目顺序、版本号、畸形清单、单槽和完整备份，以及与其他端口的隔离。另在受管临时目录运行 `dotnet run --project tests/mcp-server/save-folders`，检查指定仓库备份时的源目录、历史分区和当前选择。实机核对需使用独立测试数据。

用 `dotnet run --project tests/engine-operations -- $env:GTAVI_TMP --cnf-interop` 单独验证普通端口与独立版 CNF 的存档容器。默认引擎检查也会运行内置开局自动档和合成手动档。测试在空目录里分别构造头块在前和数据块在前的 CNF 容器，经过启动器备份、还原，再写回普通格式并导出。按清单名称匹配两块，逐字节比较剧情数据和存档头，核对槽号、标题和进度。CNF 显示名为空时，仅在写普通清单时用原槽名补齐。

与其他存档写入、还原和云备份测试串行运行，避免竞争存档互斥锁。专项还会分别调用独立版 CNF 和普通端口（Suspect）的云备份打包与还原预览，在临时目录比较标准槽位 ID、剧情正文的 SHA-256 和标题。两种 ZIP 的结构不同，不能按整个压缩包的摘要判断游戏进度。测试不会登录、联网、上传或确认覆盖。

只有显式运行 `--cnf-interop` 才会读取以下可选输入。使用已获授权的离线副本，勿将玩家档案、路径或存档内容提交到仓库或日志。

- `VI_CNF_TEST_ZIPS` 指向已核验的普通工坊单槽 ZIP 所在目录。每个 ZIP 根目录包含 `manifest`、`0`、`1`，可另有 `blobs`。
- `VI_CNF_TEST_NATIVE_ZIP` 指向启动器导出的单槽 CNF 备份 ZIP，保留 `GameSave` 目录结构。测试先将副本还原到临时目录，从当前版本取得两块数据，转为普通档再转回 CNF。请单独记录样本是否确由 CNF 游戏保存。

本实验仅覆盖含两个数据块、正文以 `ASAV` 开头、存档头为 296 字节且记录的正文长度相符的剧情档。通过只说明启动器能读回这类样本。另需在隔离的系统用户下分别用两端游戏读档、续玩、保存并重启读回，才能确认对应版本可互用。测试代码不会开启跨仓库同步。

后续验证跨仓库与云端同步时，至少覆盖以下场景。

- 同一档案跨仓库连续游玩，手动槽与自动槽分别保留。一次游戏修改多个槽位时，逐槽核对每一份进度。原生目录中的玩家设置、其他槽位和其他档案保持原状。
- 同一槽位两端离线后均产生新进度时，保留两份并确认选择。仅修改时间戳或重新打包不会触发重复上传。已有的普通格式和 `cnf-v1` 云备份都能单独找回。
- 切换账号或本地档案、关闭云备份、目标在确认期间变化、游戏运行中或中途断网时，禁止未授权的覆盖。写入失败能恢复到上一次校验通过的备份。

CNF 还原和云备份还需串行运行下方云存档专项。用合成档覆盖数据块排在头块之后、手动槽与自动槽 15、没有本机档案、最新版本为空、确认期间目标变化、上传后丢失回执及撤销写入。离屏存档页检查四语下的上传、取消覆盖、原槽还原、删除云端副本和从历史备份找回本机进度。账号专项检查缺少格式标记的空列表、混合格式及切换回普通仓库。接口回环和离屏测试不能代替游戏内读档验收。

独立版 CNF 首次音频准备在 Windows 上运行 `dotnet run --project tests/cnf-audio-preparation`。测试使用离屏模拟进程，覆盖身份与控件校验、量程、读取超时、界面失效后恢复、取消和游戏窗口交接。配合 `tests/launch-progress` 与 `tests/game-exit` 检查进度和关闭请求。真机另用独立的空缓存测试扫描、转换和取消，确认正常启动后游戏窗口可见。切勿清空玩家缓存来制造首次启动。

修改内置端口配置档后，在仓库根目录运行 `python -B -X utf8 tools/sync-port-profiles.py --profiles launch-profiles.json --validate-only`。这一步只读本地 JSON，检查四语选项、继承关系和同一环境变量的重复赋值。随后在 PowerShell 7 运行 `& ./tools/Compress-Resources.ps1 -Root (Get-Location).Path`，提交源码与对应的压缩资源。生成完整目录需要另外提供 schema、Clancy 目录、上游源码和二进制核对结果，详见脚本的 `--help`。

「启动游戏前清理内存」用 `dotnet run --project tests/engine-operations/deploy -- --memory` 验证旧配置、有效物理内存阈值、取消与拒绝。该入口模拟申请和清理，不执行系统清理。用 `dotnet run --project tests/settings-commit` 和 `dotnet run --project tests/settings-search` 验证持久化、拒写与四语搜索。下方 `-CloudSavesOnly` 离屏用例同时覆盖游戏退出与内存清理两个下拉框、宽窄布局、保存回滚和还原默认值。

按 [模块归属](module-architecture.md) 选择专项。改动 Core 或跨模块事件时运行 [模块隔离](../../tests/module-isolation/) 并检查故障接收方、解绑和迟到任务。改动选档、旧着色器或自定义启动时运行 [启动动作](../../tests/launch-actions/)，进程与退出重试使用 [游戏退出](../../tests/game-exit/)。修改插件入口时，配合 [宿主探针](../../tests/plugin-manifest/host/) 验证授权撤销与热替换。命令和窗口故障注入步骤见[模块交接](module-isolation-handoff.md#接手步骤)。

| 改动 | 至少观察到的结果 | 相关检查入口 |
| --- | --- | --- |
| 改一项设置或迁移配置 | 缺键能读取，旧值保留，拒写有提示，重读与界面一致 | [部署检查](../../tests/engine-operations/deploy/Program.cs) 与对应设置页 |
| 异步更新 | 阻塞请求，修改另一个字段后放行。新值保留，旧请求晚到不覆盖，取消不伪报成功 | [仓库检查](../../tests/repository-builds/Program.cs)，按改动补交错用例 |
| 上传、下载、安装和卸载 | 校验失败不发布，目标变化停止，未登记同名文件保留。文件已变而登记失败时只重试缺失步骤 | [工坊检查](../../tests/workshop-store/Program.cs)、仓库与部署检查 |
| 并发与锁 | 两个仓库指向同一目录或父子目录时，写入串行或被拒绝。独立目标可并行。等待中取消、第二把锁获取失败后，下一次能取得所有锁 | 用临时目录、屏障和可控任务驱动交错，避免靠固定延迟猜时序 |
| 启动、退出与插件 | 假时钟准备 30 秒、游戏运行 120 秒，报告 120 秒。创建失败无启动事件，迟到退出不关闭新会话 | [插件检查](../../tests/plugin-manifest/Program.cs)，按需替换时钟与进程 |
| 上报、AI 与 MCP | 正常字段保留，地址与凭据脱敏。关闭权限后各入口都不能继续操作 | [AI 检查](../../tests/ai-assistant/Program.cs)、[MCP 检查](../../tests/mcp-server/Program.cs) |
| 设置与管理界面 | 正常、等待、空、失败、取消、返回都可操作，四语不截断关键动作 | 本页的界面验收和 [WinUI 设计](design.md) |

这张表说明要验证的行为。链接是测试入口，不能据此认定每种组合已有自动覆盖。补新用例时确认测试项目会编译该文件，运行入口也确实执行到断言。显式列出 `Compile` 的项目需同时检查项目文件和调用点。

## 本地命令

检查「游戏结束后」时，运行 `dotnet run --project tests/game-exit` 和 `dotnet run --project tests/engine-operations -- $env:GTAVI_TMP --workshop-saves`。前者覆盖退出、重试、关闭和过期结果，后者用合成存档验证基线不可读、变更检查、换号和上传取消。运行 `dotnet run --project tests/notice-dismiss` 检查云备份与星探共用窗口、全屏重排和独立通知的关闭顺序。下方离屏云存档命令也检查四语设置、窄屏布局、拒写回滚与失败对话框。

云存档使用合成账号与进度。在工作区运行器中执行 `pwsh -NoProfile -File tests/ai-native/Run.ps1 -CloudSavesOnly`，验证首次询问、存档页、登录引导、回环上传、恢复和切号。账号、单槽写入和通知分别使用 `dotnet run --project tests/account-session -- --cloud-saves-only`、`dotnet run --project tests/engine-operations -- $env:GTAVI_TMP --save-folders`、`dotnet run --project tests/notice-dismiss -- --cloud-only`。离屏测试不会启动游戏或访问真实玩家账号。

启动校对沿用上述离屏专项。检查离线不请求、跨槽同进度不弹窗、损坏包不覆盖、四语双方摘要、保留本地、确认替换、旧档备份读回、退出基线和确认期间切号或改档。用 `dotnet run --project tests/engine-operations -- $env:GTAVI_TMP --port-operation` 验证启动独占租约。

以下示例在 Windows 的启动器仓库根目录用 PowerShell 7 执行。构建环境见 [快速开始](../../README.zh-CN.md#快速开始)。选择相关命令即可。测试数据只用隔离目录和合成样本，不指向日常游戏、存档或登录目录。

```powershell
# 运行代码有变化时构建宿主
dotnet build LauncherVI.csproj -c Debug -p:Platform=x64

# 触及对应领域时选用
dotnet run --project tests/repository-builds/RepositoryBuildChecks.csproj -c Debug
dotnet run --project tests/adapter-contract/AdapterContractChecks.csproj -c Debug
dotnet run --project tests/workshop-store/WorkshopStoreChecks.csproj -c Debug
dotnet run --project tests/plugin-manifest/PluginManifestChecks.csproj -c Debug

# 仅验证 AI 展示与草稿，不覆盖工具授权或 MCP 宿主
dotnet run --project tests/ai-assistant/AiAssistantChecks.csproj -c Debug -- --presentation-only

# 定向检查鲸鲸的证据判断、同版复测、中断续答和只读权限
dotnet run --project tests/ai-assistant/AiAssistantChecks.csproj -c Debug -- --investigation-only
dotnet run --project tests/ai-assistant/AiAssistantChecks.csproj -c Debug -- --recovery-only
dotnet run --project tests/ai-assistant/AiAssistantChecks.csproj -c Debug -- --routing-only
dotnet run --project tests/ai-assistant/AiAssistantChecks.csproj -c Debug -- --local-tools-only
dotnet run --project tests/mcp-server/McpServerChecks.csproj -c Debug -- --evidence-only

# 部署用例需要项目盘上的绝对临时目录
$testRoot = Join-Path $PWD '.build-state/deploy-tests'
New-Item -ItemType Directory -Force -Path $testRoot | Out-Null
dotnet run --project tests/engine-operations/deploy/DeployChecks.csproj -c Debug -- $testRoot
```

只给宿主传 `-p:Platform=x64`。涉及工具权限、管理操作或 MCP 交互时，按需使用下面的宿主检查。这里沿用 [CI 工作流](../../.github/workflows/ci.yml) 的 RID 构建方式和输出路径，和上面的 x64 目录分开。测试结束仅清理自己创建的数据。

```powershell
dotnet build LauncherVI.csproj -c Debug -r win-x64 -warnaserror
$launcher = (Resolve-Path 'bin/Debug/net8.0-windows10.0.22621.0/win-x64/LauncherVI.exe').Path
$tmp = Join-Path $PWD ('.build-state/vi-mcp-' + [guid]::NewGuid())
New-Item -ItemType Directory -Path $tmp -Force | Out-Null
dotnet run --project tests/ai-assistant/AiAssistantChecks.csproj -c Debug -- $launcher
dotnet run --project tests/mcp-server/McpServerChecks.csproj -c Debug -- $tmp $launcher
python -B -X utf8 tests/mcp-server/evidence_stdio.py $launcher $tmp
```

### 界面和资源

联机页改动运行 `dotnet run --project tests/multiplayer-servers` 和 `pwsh -NoProfile -File tests/multiplayer-servers/Check-Shell.ps1`。服务器测试使用模拟响应。联机与工坊交叉改动还需用下方 `--packs` 检查 v1 升级、v2 文件边界、安装目录别名、激活器归属和过期查询。真实组件、服务端白名单和游戏入服需单独验收。

**Ursa 赛前检查。** `schemaVersion: 1` 的服务器条目可增加 `"ursaFairPlay": true`。只有 `id` 为 `ursa` 或 `requiredPacks` 包含 `community.ursa` 的服务器生效。缺省、非布尔值、`false` 和手动添加的地址都沿用原行为。目录发布由服务端另行配置。

- 在原有版本和资源检查通过后，GameLaunch 检查当前游戏 `mods` 与 `plugins` 顶层，合计最多 4096 个目录项。只允许 `mods` 下通过原有校验的 `sixm.dll`、`sixm_host.dll` 和 `UrsaBootstrap.dll`。其他启用的 DLL、ASI 会提示先停用再重试；`.disabled` 和配置文件不参与判断。目录不可读或超过上限时停止，沿用文件异常提示。
- 用 `dotnet run --project tests/multiplayer-environment` 检查合成目录、取消和旧组件提示优先级。用 `tests/multiplayer-servers` 检查目录开关、重试、获取连接前后各一次复查。本版开放线上模式入口，保持原有 Ctrl+1 至 Ctrl+4，Ctrl+5 打开线上模式。在测试服配置开关，选择该服，检查额外模组提示。停用后点击主按钮仅复查，下一次点击仍须通过准入和递票检查。另测非 Ursa 服务器与单机。
- 仅判断本次启动前的文件状态，不读取附加模组内容、不回传文件清单、不执行处罚。额外组件可能是正常工具。这里不验证运行中行为，也不作为服务端可信凭据。

自包含 Release x64 构建后，用工作区运行器执行 `tests/multiplayer-servers/Check-Window.ps1`，默认验证五个公开入口及普通玩家进入线上模式。使用 `-AppDirectory` 可指定隔离构建的应用目录。自包含 Debug x64 构建加 `-Fixture` 以隔离目录和合成服务资料检查 E5 宽窄布局、公告、详情、选服浮层、在线和维护及离线显示、顶部刷新与搜索、指定客户端下载确认与取消、返回与重新进入。可加 `-Capture` 将截图写入本次受管临时目录。独立媒体组件可用 `pwsh -NoProfile -File tests/ai-native/Run.ps1 -MultiplayerMediaOnly` 离屏验证。用例用合成 PNG 检查解码、宽窄布局、切换、取消和释放，不联网、不播放音视频。视频解码与真实进服需单独验收。

修改工坊模组包时，运行 `dotnet run --project tests/workshop-store -- --packs` 和 `dotnet run --project tests/workshop-store -- --mod-menu`。前者用合成 ZIP 验证核心 DLL、数据扩展、启停、菜单读写、补缺、升级、回滚和卸载。DLL 仅含测试文本，不会加载。在工作区运行器中另执行 `pwsh -NoProfile -File tests/ai-native/Run.ps1 -ModPackMenuOnly`，检查离屏 Mod 管理页是否保留组件管理按钮，并能通过「更多 → 菜单」打开设置、取消且不改文件。

Ursa 升级还需验证新旧文件目录不能混装。上述离屏检查会从组件选择进入 X2 移除确认并取消。`--packs` 还覆盖中断后重试、授权文件切换、会话取消、过期回执和正式激活写入新目录的模拟情形。用 `dotnet run --project tests/workshop-store -- --install-notifications` 验证窗口关闭后释放授权读取入口，新窗口只读取自己的会话。

Ursa 静默激活由 `--packs` 注入模拟命令和服务端响应。核对旧工具与未知摘要零启动、本机有效授权零领取、缓存补写、明确未激活时单次领取、切换账号、五台上限、失败与取消。写入后必须以独立的官方状态检查确认。只有单机首次安装、核心变化或核心修复触发自动流程。单车变更和联机公服安装不领取授权。离屏 Mod 菜单检查还覆盖安装前提示和验证失败时的行内反馈。部署选择界面用工作区运行器执行 `pwsh -NoProfile -File tests/ai-native/Run.ps1 -ExtraGalleryOnly`。

更换官方激活工具时，先在隔离设备上核实静默命令、JSON 输出和授权落盘位置，再更新 `UrsaActivatorCli.SupportsSilent` 支持的 SHA-256。禁止运行未知工具探测能力。发版前使用专用测试账号分别验证工坊和仓库部署、已授权设备重新安装、断网使用、换账号中断与写入受限后的恢复。检查记录只保留脱敏结论，不记录机器短码、授权凭证或命令行。

维护者持有已审核的本地制品时，可在隔离的工作区运行器中按需执行以下命令。每份目录 JSON 仅含一条 `community.ursa`，ZIP 目录只读。测试使用临时构建目录，不运行包内程序，不请求激活，不代表实际游戏兼容性。

```powershell
dotnet run --project tests/workshop-store -- --pack-fixture $newCatalog $newZips
dotnet run --project tests/workshop-store -- --pack-profile-fixture $newCatalog $newZips
dotnet run --project tests/workshop-store -- --pack-upgrade-fixture $oldCatalog $oldZips $newCatalog $newZips
```

在配置了项目临时目录的工作区运行器中，使用 `pwsh -NoProfile -File tests/ai-native/Run.ps1 -EvidenceOnly` 验证离屏 WinUI 控件。该入口使用离线模型和模拟配置，检查取消草稿、取消与确认设置变更、配置读回、不同版本隔离和撤销本机权限。另用合成的外观文件验证恢复主题时保留壁纸、旧值可供撤销、超限备份不可用。

修改插件授权界面时，在同一运行器中执行 `pwsh -NoProfile -File tests/ai-native/Run.ps1 -PluginsOnly`。它操作离屏的插件页、风险确认框和模式按钮，检查四种语言下的受限状态、确认、取消、拒写重试及损坏配置。检查实际窗口排版和真实插件兼容性需要另行验收。该脚本复制 Git 已跟踪的源码，新文件要先加入索引。

修改外观写入时运行 `dotnet run --project tests/appearance-accent`，修改连接写入时运行 `dotnet run --project tests/connection-smoke -- --settings-commit`。另在仓库根目录用普通 Debug win-x64 构建检查实际 MCP 子进程的读回，覆盖两种下载源、合法的大文件和拒绝覆盖的超限文件。

```powershell
$launcher = (Resolve-Path 'bin/Debug/net8.0-windows10.0.22621.0/win-x64/LauncherVI.exe').Path
python -B -X utf8 tests/mcp-server/context_checks.py $launcher $env:GTAVI_TMP --ui-settings-only
```

```powershell
# 修改弹窗工厂、使用方式或模板后
pwsh -NoProfile -File tools/Test-DialogTheme.ps1

# 修改脚本映射中的 JSON 后
pwsh -NoProfile -File tools/Compress-Resources.ps1 -Root .
git diff --stat -- Resources/compiled
```

- [VI0001](../../tools/Test-DialogTheme.ps1) 在构建时检查常见的直接创建 `ContentDialog` 的写法。它不能验证可读性、焦点或按钮行为。
- [压缩脚本](../../tools/Compress-Resources.ps1) 生成多份资源。只提交与源文件对应的变化。二进制冲突先合并 JSON，再重压并解压核对正文，允许换行符差异。CI 的资源检查只覆盖工作流列出的映射。
- 四语键、占位符、重复模板、文本尺寸、并发顺序和存储补偿都要结合实际改动复核。没有对应检查的项目请写明人工证据，不能用一次绿色构建代替。

在工作区运行器中执行 `pwsh -NoProfile -File tests/ai-native/Run.ps1 -SkinLayoutOnly`。测试会在设置页接入窗口之前移动原生分类按钮，搜索和清空搜索后核对可见性，连续两次恢复顺序与尺寸，再用错误的容器请求移动。仅在临时宿主里运行，不读取真实主题和用户设置。

### 普通 Mod 压缩包

按[目录约定](workshop-zip-layout.md)运行 `dotnet run --project tests/workshop-store -- --zip-layout` 及 `--file-preview`。本地包和工坊包都要核对实际路径、预览冲突与卸载结果。

### 主题目录与安装

- 双源读取、部分可用、取消和换线用 `dotnet run --project tests/themepack-store -- --catalog-routes`。向导勾选、同 ID 抢先安装、下载后清单失效和更新目标变化用 `--welcome`。不兼容格式、卸载确认和本地导入用 `--skin`。
- 工坊的离线预览、2.0 目录和最低版本要求分别用 `dotnet run --project tests/workshop-store -- --offline-catalog`、`--theme-catalog`、`--workshop-compatibility`。涉及连接状态时运行 `dotnet run --project tests/connection-smoke`。
- 在工作区运行器中执行 `pwsh -NoProfile -File tests/ai-native/Run.ps1 -ThemeCatalogOnly`。专用宿主使用内存目录和隔离的主题路径，检查四语工坊与设置控件。核对不兼容项、普通项、扫描失败后的只读浏览及恢复。该项只检查卸载入口，实际文件变更由主题存储测试覆盖。

## 界面验收

按改动选受影响的场景，记录实际窗口尺寸、缩放、语言和主题。可从 1322 × 745 与 938 × 529 两档窗口、150% 缩放开始。涉及控件模板时覆盖明暗、高对比度、减少动效、Win10 直角和 Win11 圆角。涉及输入时检查键盘和讲述人。

| 操作 | 观察 |
| --- | --- |
| 展开通知组，再切换开关 | 展开未改值，切换未折叠，讲述人分别读出两种操作 |
| 窄窗切换代理模式，输入长地址 | 说明和控件换行，主操作仍能到达，未产生嵌套滚动陷阱 |
| 从搜索进入受限项再返回 | 只定位前置条件，未自动授权，返回后搜索和焦点仍在 |
| 取消删除共享缓存 | 在确认前能看清影响范围，取消后文件与登记均未变化 |

### 自定义仓库手动安装 Mod

`dotnet run --project tests/workshop-store -- --custom-target` 使用临时 EXE 和内存 ZIP，覆盖两种加载目录及目标切换。实窗另验：

1. 在「自定义仓库」选择一个未纳管的本地端口 EXE，保存并选用。打开创意工坊普通 Mod 的「下载」或「管理安装」。确认显示文件名和目的目录，首次安装不自动勾选，未声明适配的仓库有提示。
2. 手动选择目标后预览。`mods-dir` 放在 EXE 旁的 `mods/`；`auto-larp` 在自定义端口已有 `DLL_Loader/` 时使用 `DLL_Loader/dlls/`，否则使用 `mods/`。取消不落盘。根代理、VISE、AppData 和整合包不作为自定义安装选项。
3. 安装后到 Mod 页核对启停、卸载和本地导入。切换 EXE 后检查旧文件仍在，重新选择原 EXE 后才恢复管理。受管目录不出现重复选项，下载构建索引不新增 `@local`。
4. 仅在端口和 Mod 作者确认兼容的环境另验游戏内加载；文件安装成功不等于运行兼容。该入口不安装加载器，不纳入自动更新或迁移。

## 记录证据

PR 里写明测试基线、执行命令、观察结果、跳过原因和剩余风险。下表是填写示例，不代表某次真实运行。

| 用例 | 预期与实际 | 结论 |
| --- | --- | --- |
| 更新检查返回前把音量从 20 改到 80 | 放行后重读设置，音量仍为 80 | 通过 |
| 链接目录保护 | 环境不允许创建链接，未进入断言 | 跳过，需在支持链接的环境复核 |
| 讲述人读出展开状态 | 只做了静态检查 | 未测，不能声称实机通过 |

基线也失败时记录同一最小复现方式及差异。失败影响数据安全或关键授权时，先处理风险再合并。回退说明应区分撤销代码、恢复配置和恢复磁盘文件，避免把撤回提交当作数据恢复。

### 独立插件宿主与运行时

CI 保留框架依赖 Debug 严格构建，并为插件宿主另建自包含 Debug 目录。这样即使测试机没有注册 Windows App Runtime，也会真正运行原生浮层和 Better Radio 工作进程。用空的临时目录复现，依次执行以下命令，勿并发发布同一检出。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$workerBin = Join-Path $env:GTAVI_TMP 'launcher'
$radioOutput = Join-Path $env:GTAVI_TMP 'radio'
$previewTrust = (Resolve-Path 'Updates/trust.preview.json').Path
dotnet publish LauncherVI.csproj -c Debug -r win-x64 --self-contained true -o $workerBin `
    -p:Platform=x64 -p:WindowsAppSDKSelfContained=true -p:LauncherSelfContained=true `
    -p:LauncherSkipNativeBootstrap=true -p:PublishSingleFile=false "-p:UpdateTrustConfigurationFile=$previewTrust"
dotnet build plugins/com.betterradio.quick/src/BetterRadio.Quick.csproj -c Debug "-p:OutputPath=$radioOutput/"
$env:VI_RADIO_TEST_DLL = Join-Path $radioOutput 'BetterRadio.Quick.dll'
try {
    dotnet run --project tests/plugin-manifest/host/PluginHostChecks.csproj -c Debug "-p:LauncherBin=$workerBin" -- --repository-radio
    dotnet run --project tests/plugin-manifest/host/PluginHostChecks.csproj -c Debug --no-build "-p:LauncherBin=$workerBin" -- --repository-radio --cold-start
} finally {
    Remove-Item Env:VI_RADIO_TEST_DLL
}
```

仓库中的 Better Radio 2.1 只提供 `Render`。上面的参数要求它交付快照，并在独立测试卡片上验证原生视图与回退同时存在。另测支持原生卡片的版本时，用该版本的 DLL 设置 `VI_RADIO_TEST_DLL`，去掉 `-- --repository-radio`，保留原生视图和回退的两项要求。

第一条命令分批装入故障插件，单独验证热替换、交接取消、订阅清理和故障回收。第二条命令在新目录一次扫描 19 个插件，检查 11 个正常 DLL 的首帧、Canvas、音乐卡片和故障同伴。两次均使用实际工作进程。故障注入会产生预期的错误日志，检查命令退出码及最后的通过计数。

运行 `./bootstrap/Publish-Host.ps1 -PublishDir $workerBin -VerifyOnly` 可只读比对运行时版本与各文件摘要。2.0.0.2 的热更新基线为 .NET 8.0.31。修复目录使用 `bootstrap/refresh-runtime-catalog.py` 从微软发布元数据、对应的 win-x64 ZIP 和干净的自包含目录生成。CI 的 Release 自包含检查也会逐项比对。

核对历史基线时，用该版本发布包内的 `LauncherVI.Updates.dll` 调用 `UpdateRuntimeIdentity.Capture`，传入保留语言资源子目录的完整安装副本，再与签名更新清单的 `runtime` 比较。单拷 WinUI DLL 会漏掉 `.mui` 版本资源。v2.0.0.2 标签下的源码修复清单曾写 8.0.34，该文件未随正式包分发。实发版本及已签名的更新清单对应 8.0.31。增量更新不会替换运行时，切换补丁版本须另行安排完整安装包迁移。

### 首页弹幕重新启用

在 Windows 桌面会话中将 `GTAVI_TMP` 指向独立临时目录，使用带故障注入的 Debug 构建。测试使用临时设置及离线弹幕数据。默认以访客身份运行，加 `-SignedIn` 使用模拟账号。

```powershell
dotnet build LauncherVI.csproj -c Debug -p:Platform=x64 -p:LauncherModuleFaultTests=true -warnaserror
$bin = 'bin/x64/Debug/net8.0-windows10.0.22621.0'
& ./tests/module-isolation/verify-startup.ps1 -Bin $bin -DanmakuReload
& ./tests/module-isolation/verify-startup.ps1 -Bin $bin -DanmakuReload -SignedIn
```

检查首页弹幕按钮与头像同排、分隔线可见，点击按钮能打开并收起输入框。通过「设置 → 小组件」连续关闭和开启两轮。关闭时旧按钮、浮层和分隔线应一起消失，重新开启后按钮在设置面板背后不可点击，返回首页后只有一个浮层且新按钮可用。

挂载时查看 `[widgets] 已挂载内置弹幕`。回放完成后检查 `[modules] Danmaku reload passed` 和脚本退出码。弹幕在主进程运行，测试目录不应出现 `danmaku-worker` 标记。

可选的 CPU 对照只用于本地诊断。在单次测试进程中设置环境变量 `LAUNCHER_VI_PROBE_BADGE_CPU=1` 再执行上述模拟账号回放。等窗口稳定后，观察同一枚模拟身份徽章静止、播放动画、恢复静止三个阶段的 `Badge CPU` 日志。每段采样 5.5 秒，`cores` 为进程 CPU 时间除以实际经过时间。除以逻辑处理器数再乘 100 可折算为整机百分比。后台编译或窗口变动会影响对照，重复测试时保持窗口和环境一致。

### 热更新包与回滚

在 Windows 仓库根目录，用 PowerShell 7 运行以下命令。建议先将 `GTAVI_TMP` 指向空的项目盘临时目录，避免过长的路径影响助手进程启动。

```powershell
pwsh -NoProfile -File tools/Test-InstalledRuntime.ps1 -Configuration Release
```

1. 发布自包含的 x64 应用，校验修复清单中的文件和摘要。分别用客户端与打包脚本读取 .NET、WinUI、Windows SDK 版本，再与[已发布客户端基线](../../tests/shared-updater/Program.cs)比对。升级运行时须同时评估旧客户端的安装包迁移方案。
2. [分离调试符号](../../tools/Export-LauncherSymbols.ps1)时检查每个 Portable PDB 与 DLL 的 CodeView 标识，私有目录的 `index.json` 记录两者摘要。正式出包时单独保留 `.preview/private-symbols/` 下对应的构建，供离线定位源码行号。禁止把符号作为公开附件。
3. 复用安装器的打包函数生成完整应用 ZIP，由 .NET 8 规范化顺序、时间与压缩，再逐项对比路径、长度和 SHA-256。四个业务程序集、字体与许可文件必须齐全。遇到调试符号、运行时文件、重复项、错漏文件或仍被旧文件清理清单引用的路径时停止打包。
4. 使用一次性测试密钥、隔离目录和无界面探针，依次模拟启动失败回滚、重试成功和备份回收。检查应用文件、保留的用户文件和运行时。脚本会打印输出位置，不需要正式签名密钥或线上更新源。该检查不覆盖安装器交互、真实桌面启动或历史版本实机升级。

**WinUI 基线的来源**　Windows 的 [GetFileVersionInfo](https://learn.microsoft.com/windows/win32/api/winver/nf-winver-getfileversioninfow) 会合并语言资源中的字符串。2.0.0、2.0.0.1 和 2.0.0.2 三份完整发行包的 WinUI 主文件和 86 个语言文件逐项相同。美式英语显示 `3.1.8.2607`，其余 85 份资源显示 `3.1.8.2503`。固定版本字段均为 `3.1.8.0`，不能用它判断补丁是否相同。

打包时对每个文件生成一行记录，依次写入相对路径（转小写，分隔符为 `/`）、一个空格和大写 SHA-256。按 ordinal 排序，用 LF 连接且末尾不加换行，对 UTF-8 字节计算 SHA-256。核对[打包端摘要](../../tools/LauncherPayload.ps1)时只用经过验收的历史版本。客户端通过[更新模块](../../Updates/UpdateRuntimeIdentity.cs)单独核对主 DLL、`en-us` 和 `zh-CN` 的长度与摘要。两个版本字符串不能互换。切换语言、资源缺失与等长篡改均应覆盖。另用 `dotnet run --project Updates/test/UpdateChecks.csproj -c Release -- $env:GTAVI_TMP --coordinator-only` 验证手动、静默下载在校验中途取消、切换网络和开始游戏时的行为。

### 真实托盘与延迟退出

在有 Explorer 通知区的 Windows 桌面会话中，使用独立的临时目录发布 Debug 测试版本。保持目录权限不变。以下命令需匹配的 .NET 运行时。

```powershell
$out = Join-Path ([IO.Path]::GetTempPath()) ("LauncherVI-Tray-" + [guid]::NewGuid())
dotnet publish LauncherVI.csproj -c Debug -r win-x64 -p:LauncherSkipNativeBootstrap=true -p:LauncherModuleFaultTests=true -o $out
if ($LASTEXITCODE) { throw "Publish failed" }
& ./tests/module-isolation/verify-startup.ps1 -Bin $out -TrayExit -RequireTray
```

严格检查要求三次延迟退出均有托盘图标且窗口隐藏，恢复取消待退出状态，最后一个受控子进程退出后关闭窗口。若日志显示 Low 且注册错误为 5，单独运行不带 `-RequireTray` 的命令可验证任务栏回退。回退不计入真实托盘验收。完成后恢复普通 Debug 构建。

### 桌面启动入口

框架依赖 Debug 使用 `pwsh -NoProfile -File tests/module-isolation/verify-debug-hosts.ps1`，可用 `-Dotnet` 指定匹配的 dotnet.exe，分别验证 DLL 和 EXE。

自包含 win-x64 发布后，使用 `pwsh -NoProfile -File tests/module-isolation/verify-debug-hosts.ps1 -Published -Bin $publishDir`。脚本检查运行时配置和原生探针回执，再启动发布包中的 LauncherVI.exe，验证窗口响应、退出码和日志。发布入口由原生宿主加载同目录运行时。此检查不覆盖系统 dotnet 直接加载发布 DLL 或游戏内读档。
