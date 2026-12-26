# 插件层审计与修复计划（2026-12-11）

目标版本：**0.3.1**（`ca13627`）。方法：契约层 / 宿主层 / 集成层三路独立通读 + 交叉核实（每条都落到文件行号），
再由一人复核高危项；审计期间顺带发现并先行修复了「插件从任意线程改画刷」的线程问题（见 `feat/plugin-brush-thread-safe` 首个提交）。

结论先说：**单插件异常隔离做得扎实**（逐插件 try、逐订阅者 try、清单解析全兜底），
缺口集中在两类——
「**路径不止一条**」（启动、退出、能力开关都有旁路），
以及「**注释即规范，但注释与实现漂移**」（声明式插件、总线线程模型、能力门槛）。

---

## 一、发现总表

### P1 · 会真出错或让承诺失效

| # | 位置 | 问题 | 影响 |
| --- | --- | --- | --- |
| 1 | `PluginManifest.IsLoadable` | 要求 `EntryAssembly` 非空，`LoadOne` 的声明式分支永远不可达 | 只写 JSON 的插件装不上，与 README 承诺矛盾 |
| 2 | `MainWindow.CustomRepository` | 自定义仓库启动不经过插件管线（无 `ApplyMods`/`NotifyLaunching`/`NotifyStarted`，却有 `NotifyExited`） | Mod 静默失效；插件状态机错乱 |
| 3 | `MainWindow.SeriesS` / `MainWindow.Larp` | 自动重试新起进程只发 Exited、不发 Started，也不重跑 `ApplyMods` | 重试局没有 Mod；Started/Exited 不成对 |
| 4 | `PluginHostServices.ActivateThemePack` | 不检查 `theme.override`（同类 Install/Uninstall/OverrideBrush 都检查） | 零能力插件可整体换外观，玩家开关失效 |
| 5 | `PluginStorageService` | 写权限在构造时快照成 `readonly bool` | 关掉「允许写数据目录」对已加载插件无效 |
| 6 | `LauncherPluginHost.FolderFor` | 找不到插件 id 时回退到内置插件根 | 插件被禁用后写到共享根目录，隔离边界消失 |
| 7 | `LauncherPluginHost._brushOverrides` | 跨线程无锁 `Dictionary`，而契约允许任意线程改画刷 | 并发读写在渲染路径上损坏字典 |
| 8 | `UiNodeRenderer` | `node.Glyph.Length` 无空值判断 | 声明式 widget 写 `"glyph": null` 直接 NRE |
| 9 | `ApplyModFileAction` | 越界只做字符串前缀；不解析 junction；`root` 带尾分隔符时全线误拒；`SourcePath` 无约束 | 可写出游戏目录 / 合法目标被误拒 |
| 10 | `Extras.IPluginBus` 注释 | 同时写「UI 线程投递」和「同步投递」，实现是发布方线程 | 插件照文档写会在 handler 里碰 UI 崩 |

### P2 · 一致性与健壮性（择要）

- `Guard<T>` 全仓零调用；注释承诺的「回调抛错自动禁用」不存在，`Failures` 永不增长
- `LoadOne` catch 分支二次 `_plugins.Add`（`RestoreBrushOverrides` 抛错即触发）
- `UiNodeRenderer` 无深度/节点上限，畸形树可 `StackOverflow`
- `SetBrush` 的插件覆盖绕过高对比度
- `PluginsPane.ApplyPalette` 末尾无条件 `Refresh()`，每次重绘重建整表（丢焦点/输入）
- Number 设置项程序化 clamp 触发 `ValueChanged`，打开菜单即写盘
- `NotifyExited` 在强停 / 关窗 / 启动抛异常三条路径缺失
- 浮层命中测试是容器级开关（一个 overlay 要点击，整层吞掉主页点击）
- 浮层可见性依赖 `ThemePlayback.HasLauncherRun` 瞬态值，没有订阅动画结束
- Mod 环境变量可覆盖宿主保留键（`saveDir`/`cacheDir`），存档目录在 Mod 之前解析
- `PluginSettingsStore`：id 转义多对一、无锁、文件损坏时用空字典覆盖原文件
- `PluginAccountService` 续期回调 `ConfigureAwait(false)`，`Changed` 可能在后台线程派发

---

## 二、三批修复计划

### 第一批 · 边界收敛（低风险，纯防御）

1. 修 `IsLoadable`：允许 `entryAssembly` 与 `entryType` 同时为空（声明式插件），但要求至少一个 widget；同步补清单测试。
2. `ActivateThemePack` 补 `CanThemeOverride`。
3. `PluginStorageService` 的写权限改为每次调用现读（`Func<bool>`）。
4. `FolderFor` 找不到插件时返回空串，`StorageService` 对空目录一律拒绝（不静默回退）。
5. `UiNodeRenderer`：`Glyph`/`Children` 空值兜底 + 深度上限 32 + 节点数上限（越限降级为占位）。
6. `Guard` 接到三个真正的插件回调入口（surface 创建、overlay 创建、widget 渲染），失败计数开始生效；
   达到阈值只记一次「插件反复失败」日志（不禁用，避免行为突变）。

### 第二批 · 启动与退出记账（中风险，动启动流程）

1. 抽一个窗口内的会话助手：`BeginPluginSession(plan, repo)` 负责 `ApplyMods → NotifyLaunching`，
   `MarkPluginSessionStarted(process)` 负责 `NotifyStarted`，`EndPluginSession(exitCode)` 负责 `NotifyExited` 并清状态。
2. 自定义仓库启动接入同一条助手。
3. Series S / Larp 重试：对重试进程重跑 `ApplyMods`（参数去重已有）+ `NotifyLaunching/Started`。
4. 补漏：强停、关窗、启动抛异常三条路径在会话未结束时补发一次 `NotifyExited`（`ExitCode = -1`）。

### 第三批 · 安全与语义加固（中风险，可单独回滚）

1. `ApplyModFileAction`：`root` 先 `TrimEndingDirectorySeparator`；改用 `LauncherPaths.TryResolveFileInside`
   （含 reparse point 检查）；`SourcePath` 限制在插件目录/数据目录内；`Delete` 拒绝递归删除含 reparse point 的目录。
2. `_brushOverrides` 加锁；`BrushOverrideFor`/`AllBrushOverrides`/`SetBrushOverride` 全部走同一把锁。
3. 总线契约注释改为「同步、在 Publish 调用线程执行」，写明 64 KB 是字符数且超限截断并记日志。
4. 顺手项：`_plugins.Add` 去重、高对比度下忽略插件画刷覆盖、`PluginsPane.ApplyPalette` 不再重建整表。

---

## 三、验证矩阵

| 项目 | 方法 | 通过标准 |
| --- | --- | --- |
| 构建 | `dotnet build LauncherVI.csproj -c Debug` | 0 错误 0 警告 |
| 契约测试 | `tests/plugin-manifest` | 全 PASS（新增声明式插件、总线语义、深度上限用例） |
| 仓库/适配器 | `tests/repository-builds`、`tests/adapter-contract` | 全 PASS |
| 线程 | 后台线程压力插件（每 120ms 改 18 个画刷） | 零 `RPC_E_WRONG_THREAD`，连续 200+ 轮 |
| 启动记账 | 主链路 / 自定义仓库 / Series S 重试各起一次 | 日志里 Launching 与 Exited 成对，Started 紧跟 Launching |
| 能力开关 | 关掉主题/存储开关后运行插件 | 覆盖立即撤下、写盘被拒，无需重启 |
| 声明式插件 | 放一个只有 `plugin.json` 的 widgets 插件 | 加载成功并出现在画布 |

## 四、明确不在本次范围

- **信任模型**：插件与宿主同进程、同一用户身份，能力开关与文件围栏都是「防误操作」而非安全沙箱；
  真要隔离需要独立进程 + IPC / AppContainer，属于另一个量级的改动。
- 设置页的键盘可达性（动态控件未登记焦点）、`PluginUiRenderer` 死代码清理：留作后续清理项。

## 五、与已有 PR 的关系

`feat/plugin-brush-thread-safe`（PR #79）原本只含线程修复；本计划把三批改动追加到同一分支，
让「插件层边界收敛」一次性可评审、可回滚。
