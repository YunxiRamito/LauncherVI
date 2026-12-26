# LauncherV 代码评审报告

日期：2026-12-03
基线：`main` @ `d62c40a`（评审期间工作树干净，未修改任何源码）
构建：Debug，`net8.0-windows10.0.22621.0`，win-x64
性质：只读评审，不含补丁

> 状态：本报告中的 7 条缺陷已全部修复，修复内容见文末「修复记录」。下文保留评审时的原始判断，
> 并就地标注复核后需要更正的地方。

## 结论摘要

| 项 | 结果 |
| --- | --- |
| 构建 | `dotnet build LauncherVI.csproj -c Debug` 成功，0 错误 / 8 个 `PRI249` 警告 |
| 服务端测试 | `node --test server/test/*.test.js` 11 项全过 |
| 更新服务测试 | `node --test server/updates/test/update-feed.test.js` 4 项全过 |
| 桌面定向检查 | connection-smoke 17、engine-operations 6、themepack-store 3、version-display 全过 |
| 缺陷统计 | 2 高 / 3 中 / 2 低 |
| 核心盲区 | 没有测试把「UI 选项集」与「引擎 / 规范化合法值」关联起来 |

测试全绿却仍存在高严重级缺陷。现有测试集中在机制层（路径解析、解压安全、容量边界、往返安装），业务取值一致性完全没有守护，因此「界面能选的值」和「引擎真正接受的值」可以长期漂移而无人发现。

## 缺陷清单

| # | 级别 | 问题 | 主要位置 |
| --- | --- | --- | --- |
| 1 | 高 | 分辨率选项与适配器合法值不一致，用户选择被静默改写 | `LaunchParamsPane.xaml.cs:19-25`、`LaunchParamsFlyoutPane.xaml.cs:24-31`、`Engine/LauncherLaunch.cs:165,210-228` |
| 2 | 高 | 帧生成 `off`、预编译 `full/fast` 在保存时被 `Normalize` 抹掉 | `Engine/LauncherSettings.cs:282,300,399-403`、`PrecompilePane.xaml.cs:22-27` |
| 3 | 中 | 部署 / 预编译取消后仍提示「部署完成」 | `LauncherRepositoryPane.xaml.cs:437-450`、`PrecompilePane.xaml.cs:357-369`、`Engine/LauncherJob.cs:201-210` |
| 4 | 中 | `account` 协议激活绕过单实例，开出第二个窗口 | `App.xaml.cs:45-64`、`MainWindow.Protocol.cs:8-27` |
| 5 | 中 | 连接页探测取消依赖 `Unloaded`，关设置面板可能漏取消 | `ConnectionPane.xaml.cs:167-175,501`、`MainWindow.xaml.cs:76-81` |
| 6 | 低 | `assets/theme-player` 与 `assets/themeplayer` 双份同名资源 | `LauncherVI.csproj:32`、`LauncherThemePlayback.xaml.cs:434` |
| 7 | 低 | `version-display` 用 `args.Single()` 读 JSON，传错文件抛出难读异常 | `tests/version-display/Checks.cs.in:9` |

## 详细分析

### 1（高）分辨率选项与引擎合法值不一致

界面提供 `1440 / 1080 / 900 / 720 / 自定义` 五档；但 `Resources/adapters.json` 中全部 17 个声明了 `res` 的适配器（`adapters.json` 共 65 个适配器，其中 29 个带 `params`）的 `res` 声明都只有 `1440 / 1080to1440 / 4k`，默认值为 `1440`。

`Engine/LauncherLaunch.cs:210-228` 的 `ReconcileParams` 对 `select` 类型的非法值会回退到默认值，而这条回退只写一条 warning 日志，不产生任何界面提示。

由此产生三条失效路径：

- 选 1080p / 900p / 720p，实际一律按 1440 启动，界面显示与实际行为不符。
- 选「自定义」写入空字符串（`LaunchParamsFlyoutPane.xaml.cs:388` 无条件提交 Tag）。
- **（更正）** 空值并不会进入 `BuildLaunch`。`LauncherSettings.Normalize`（`LauncherSettings.cs:277`）在 `Save()` 时就把空串兜底成 `"1440"`，`ReconcileParams:218` 的 `current.Length == 0` 分支根本到不了。实际表现是「自定义被静默改成 1440」，而不是「映射成 2560x1440」。

`LaunchParamsPane.xaml.cs:204` 设置了 `tag.Length > 0` 才保存，所以设置页里「自定义」点下去完全没有效果；两者行为不一致。

建议测试：遍历两个 Pane 的每个分辨率选项，断言经 `ReconcileParams` 后值不变且属于适配器 `options`；并断言空值不会进入 `BuildLaunch`。

### 2（高）规范化白名单与 UI 选项集不一致

`Engine/LauncherSettings.cs` 的归一化白名单与界面选项从未对齐：

| 字段 | `Normalize` 接受值 | UI 实际提供值 |
| --- | --- | --- |
| `Params.FgType` | `auto` / `fsr` / `fsr4` / `dlss` / `dlssg` / `none` | `auto` / `dlss` / `fsr` / `off` |
| `Precompile.Mode` | `auto` / `used` / `all` | `auto` / `full` / `fast` |

`LauncherSettingsStore.Save`（`LauncherSettings.cs:399-403`）每次写入前都会先调用 `Normalize()`。因此：

- 在浮层选择「关闭帧生成」（写入 `off`），保存瞬间即被改回 `auto`。
- 在预编译页选择 Full 或 Fast，保存瞬间即被改回 `auto`。

用户重启后看到的是另一套值，且全程没有任何提示。注意 `adapters.json` 的 `fgType` 真实可选值也是 `auto/dlss/fsr/fsr4`，说明 UI 的 `off` 本身就不在引擎契约内，两边都需要对齐。

补充：`dlssg` 与 `none` 虽在 `Normalize` 白名单里，却既不是 UI 选项、也不在 `adapters.json` 契约内，属于白名单单方面多出来的值；同时白名单缺 `dlaa`、`ultraperformance`（`adapters.json` 的 `dlss.options` 包含它们），会把合法的 DLSS 档位也抹成 `quality`。

建议测试：对每个 Pane 的全部选项做「写入 → `Normalize` → 重新加载」往返断言；再加一条守卫，要求 UI 选项集必须是归一化白名单的子集。

### 3（中）取消操作仍报告部署完成

`LauncherRepositoryPane.xaml.cs:437-450` 的 `finally` 无条件执行 `job.Finish()` 并调用 `ShowActionNotice("repositoryDeployRecorded")`，对应文案为「部署完成，已登记为本地端口」（`launcher-strings.json:350`）。`PrecompilePane.xaml.cs:357-369` 同样在 `finally` 中无条件 `job.Finish()`。

`LauncherJob.Finish`（`LauncherJob.cs:201-210`）在状态已不是 `Running` 时静默返回，因此取消路径既不纠正状态，也拦不住后面的完成提示。

结果：用户在部署过程中点取消，会同时看到「已停止」和「部署完成，已登记为本地端口」两条互相矛盾的信息。

**（更正）** 预编译页的 `finally` 里并没有完成提示，只有空转的 `job.Finish()`；虚假的「部署完成」只发生在部署页。预编译页的问题是任务状态被记成 Done（实际已取消）。

建议测试：用可控桩覆盖 `Ok=false`、返回取消结果、抛 `OperationCanceledException` 三条路径，断言成功提示与 `Stats` 更新只在真正成功时发生。

### 4（中）账号协议激活绕过单实例回退

`App.xaml.cs:49` 中只有 `Open` 分支调用 `LauncherProtocol.TryReturnToRunningWindow()`；`Account` 分支直接 `new MainWindow()`，再通过 `MainWindow.Protocol.cs:8-21` 在新窗口里打开账号设置。

启动器已在运行时点击 `ramirinko://account`，会得到第二个主窗口。更麻烦的是 `LauncherAccountClient._accessToken` 是进程内静态字段（`LauncherAccountClient.cs:78`），两个进程各自持有独立登录态，出现同一账号的两套不一致状态。

现有 `tests/version-display` 只校验了 URL 解析与允许列表，没有覆盖这条运行期行为。

建议测试：先启动一个主窗口，再分别投递 `open` 与 `account`，断言进程数仍为 1 且原窗口切换到账号分类。

### 5（中，风险级）连接页探测的取消依赖可见性回调

`ConnectionPane.xaml.cs:167-175` 的 `Pane_Loaded` 有 `_startupProbeStarted` 保护，重复加载不会重启探测，这部分是正确的。但 `Pane_Unloaded` 只是 `_ = CancelPendingProbe()`，且 `_probeCancellation` 到 `:501` 才置空，没有关窗时的统一取消路径。

**（复核结论）** 已确认 `SettingsPane` 的子页切换用的是 `Visibility`（`SettingsPane.xaml.cs:1122-1127`），不是移出视觉树，因此 `Unloaded` 不会因切页触发。切换分类时有兜底（`:1151-1152` 调 `CancelPendingProbe()`），但关闭整个设置面板走 `CompleteAnimation:1861`，只设 `Collapsed` 并发 `Dismissed`，而 `MainWindow.xaml.cs:76-81` 的 `Dismissed` 处理器当时**不取消探测**——该风险成立，不是待确认项。

建议测试：模拟「启动探测后立即关闭设置」，断言探测被取消且不发布结果。

### 6（低）重复的主题播放器资源目录

`assets/theme-player/` 与 `assets/themeplayer/` 各含 8 个同名文件，`diff -rq` 与逐文件 MD5 均显示内容完全一致，两者都已纳入 Git。代码与 csproj 只引用无连字符的 `themeplayer`（`LauncherVI.csproj:32`、`LauncherThemePlayback.xaml.cs:434`），`tests/theme-player`、`tests/edition-renderer` 引用的也是 `themeplayer`。

带连字符的 `theme-player` 正是构建时 `PRI249: Invalid qualifier: THEME-PLAYER` 这 8 条警告的来源。清理该目录后 8 条警告全部消失（见修复记录）。

### 7（低）版本显示检查的入参错误不友好

`tests/version-display/Checks.cs.in:9` 使用 `args.Single()` 直接读文件内容并按 JSON 解析。传入非 JSON 文件时抛出 `JsonReaderException`（`'<' is an invalid start of a value`），而不是说明「应传入 launcher-strings.json」。属于可维护性问题。

## 缺失的测试

按投入产出排序，第一条能一次锁住缺陷 1 与缺陷 2：

1. **UI 选项集 ⊆ 合法值集**：断言各 Pane 的选项值必须是 `adapters.json` 的 `options` 子集，且必须被 `LauncherSettings.Normalize()` 原样保留。这条守卫可直接防止再次漂移。
2. **设置往返**：全选项写入 → `Save` → `Normalize` → 重新加载，断言值不变。
3. **取消三条路径**：`Ok=false` / 返回取消结果 / 抛 `OperationCanceledException`，断言成功提示与统计只在真正成功时更新。
4. **协议单实例**：预启主窗口后分别投递 `open` 与 `account`，断言进程仍为 1 且窗口切到账号分类。
5. **探测生命周期**：探针启动后立即关闭设置，断言被取消且不发布结果。

## 关于一次误报的更正

首轮评审中曾判断「`\A`/`\z` 被写成 `\\A`，导致更新签名校验与健康探测全盘失效」，涉及 `Updates/UpdateFeedClient.cs`、`UpdateHealthReporter.cs`、`UpdateTrustConfiguration.cs` 等文件。

经按字节复核，源码实际为 `@"\A...\z"`（每处反斜杠计数为 1，即正确写法），此前的判断是工具显示层将反斜杠加倍渲染造成的假象。相关代码正常，不应依据该结论做任何修改。

**（二次更正）** 本报告上一版在这里把源码写成了 `@"\\A...\\z"`，那同样是「反斜杠加倍」的渲染假象——用它去纠正同一个假象，结论虽然正确，引用的字面量却是错的。字节层面的正确写法就是单个反斜杠：`@"\A[a-z0-9-]{1,24}\z"`。

此类正则与转义的字面量，后续复核应统一以字节计数或实际运行结果为准，避免被渲染差异误导。

## 复现与验证方式

```powershell
# 构建（仓库没有 global.json，装有多个 SDK 时默认取最新，本机为 10.0.201；
# 评审记录里的 8.0.428 是当时手工指定的 SDK，如需复现请用 global.json 或 -p:… 锁定）
dotnet build .\LauncherVI.csproj -c Debug

# 服务端与更新服务
node --test .\server\test\server.test.js .\server\test\vi-console.test.js
node --test .\server\updates\test\update-feed.test.js

# 桌面定向检查（注意工作目录与参数要求）
dotnet run --project tests\connection-smoke\ConnectionSmokeChecks.csproj -c Debug
dotnet run --project tests\engine-operations\EngineOperationsChecks.csproj -c Debug -- "$env:TEMP/review-engine"
dotnet run --project tests\themepack-store\ThemePackStoreChecks.csproj -c Debug
dotnet run --project tests\version-display\VersionDisplayChecks.csproj -c Debug -- launcher-strings.json
dotnet run --project tests\adapter-contract\AdapterContractChecks.csproj -c Debug
```

注意事项：

- `engine-operations` 必须传入项目盘上的绝对临时目录，否则直接抛 `ArgumentException`；运行结束后需自行清理该目录。
- `shared-updater` 需要真实 `dist` 目录才能运行（`tests/shared-updater/Run-Checks.ps1`），属于预期设计，但在 CI 中需显式准备产物。
- **（更正）** `deploy-plan.test.ps1` **没有** `#requires -Version 7.0`（全仓 `.ps1` 都没有 `#requires`），「Windows PowerShell 5.1 下会因版本不匹配失败」的说法没有依据。该脚本本身只用到 PowerShell 5.1 可用的语法。
- `tests/edition-renderer` 需要两个媒体父目录作为参数，缺参时会打印 Usage 并失败，属于预期设计。
- 构建会按 mtime 改写 `Resources/compiled/*.gz`。评审中构建产生的 3 个改动已用 `git checkout` 还原，工作树保持干净。

## 修复记录

以下为本次修复的内容（同一分支，构建 0 错误 0 警告）：

| # | 修复 |
| --- | --- |
| 1 | 分辨率档改为契约内的 `1440 / 1080to1440 / 4k`，移除 `1080/900/720/自定义`；两个 Pane 的选项集统一到 `Engine/LauncherOptionSets.cs` |
| 2 | 帧生成档改为 `auto/dlss/fsr/fsr4`（移除契约外的 `off`，补上 `fsr4`）；预编译策略改为 `auto/used/all`（对应引擎的 `--used`/`--all`）；`Normalize` 白名单改为引用同一份 `LauncherOptionSets`，并补齐 `dlaa`/`ultraperformance`、去掉契约外的 `dlssg`/`none` |
| 3 | 部署页 `finally` 只在真正成功时提示「部署完成」，并按实际结果 `Finish(Done/Failed)`；预编译页同样按实际结果收尾 |
| 4 | 新增 `LauncherSingleInstance`：命名互斥体确定唯一窗口宿主，命名管道（`CurrentUserOnly`）把 `open`/`account` 激活投递给已运行实例并等待确认；`App` 在任何协议激活下都不再新开窗口 |
| 5 | `MainWindow` 的 `PreferencesPane.Dismissed` 处理器补调 `CancelPendingConnectionProbe()` |
| 6 | 删除重复的 `assets/theme-player/`（8 个文件，与 `themeplayer` 逐字节相同），8 条 `PRI249` 警告随之消失 |
| 7 | `Checks.cs.in` 显式校验入参数量与文件存在性，JSON 解析失败时给出「应传入 launcher-strings.json」的说明 |
| 测试 | 新增 `tests/adapter-contract`（55 条断言）：UI 选项集必须是 `Normalize` 白名单与 `adapters.json` 契约的子集，且白名单必须覆盖契约值 |
