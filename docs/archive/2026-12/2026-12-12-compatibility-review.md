# 兼容层设计审查（2026-12-12）

范围：`LauncherVI` 0.3.3.6 的「兼容层」——约 6200 行，分三个子系统：

| 子系统 | 文件 | 行数 |
| --- | --- | --- |
| 插件契约兼容 | `LauncherVI.PluginApi/*` + `src/Plugins/LauncherPluginHost.cs`、`PluginHostServices.cs`、`PluginExtras.cs` | ~2400 |
| 端口/版本契约适配 | `LauncherVersionContract.cs`、`LauncherAdapters.cs`、`LauncherPortProfiles.cs`、`LauncherRepositoryInstall.cs` | ~3250 |
| 存档/设置/数据布局迁移 | `LauncherSaves.cs`、`LauncherSettings.cs`、`LauncherAppearance.cs`、`LauncherPaths.cs` | ~2800 |

方法：三路并行通读（每条都落到文件行号）+ 人工抽验关键结论。**这份报告只谈设计，不重复已知 bug**——
插件层的 bug 已在 PR #79/#80/#81/#87 修完。

---

## 一、跨系统的四个病根

三路审查独立给出了同一个结论形状：**单点质量高，但"同一件事"在系统里通常有 2–4 份实现，且没有一处
被指定为权威。** 具体分成四类：

### 病根 1 · 双重真相（最普遍，每个子系统都有）

| 概念 | 有几份真相 | 位置 |
| --- | --- | --- |
| 画笔键 | 3 套词表且互不包含 | 契约 `ThemeBrushKeys.All`(8) / 宿主 `PluginPaletteKeys.Overridable`(18) / `UiNode` 的 tone 词表（契约里根本没定义，`danger` 映射到三套表里都没有的 `RepositoryNewBadgeBrush`） |
| 插件能力判定 | 4 个实现 | facade switch / `CanThemeOverride`·`CanLoadMods`·`CanUseStorage` / storage 的 `allowWrite` lambda / `RestoreBrushOverrides` 内联判断；而 `ShowNotice`、`Bus`、`Http`、`Account` 完全不校验 |
| 存档目录 | 3 个互不引用的解析器 | `ResolveSavesDir`(读设置) / `ResolveSavesDirFor`(按 repo 猜) / `ResolveRuntimeSavesDir`(读 env)——后者决定游戏行为却不读 `settings.Saves.Dir` |
| 启动参数/环境 | 3 个来源无优先级 | `version.json settings[]` / `adapters.json params+env` / `launch-profiles.json options`；胜负由 `portProfile is null` 这种存在性判断隐式决定，两条路径的优先级方向还相反 |
| 端口画像 | 4 份手写清单 | 进程名表 / `IsLarpRepo` / `PortHints` 正则 / `LauncherHeadless.Known`；新增端口要同时命中 4 张表 |
| 「设置」文件 | 6 份、3 个根 | `appearance.json`/`connection.json` 钉死 `%LOCALAPPDATA%\Ramirinko\LauncherVI`，`settings.json`/`window-bounds.json`/`dashboard-cards.json`/托盘偏好在 `DataDir` → **「迁移数据目录」对 UI 设置不成立** |
| 通知语义 | 2 条实现链 | `IPluginHost.ShowNotice` 与 `IHostWindowState.ShowNotice` 各一条，改通知行为要改两处 |

### 病根 2 · 版本演进只有「上界」，没有「弃用」

- 插件契约只有一个整数版本，`IsLoadable` 只拒绝「太高」，**从不拒绝「太旧」**。
- `contractVersion` 的缺省值是 `PluginContract.Version`（= 宿主当前版本）：忘记写这个字段的插件永远通过门禁，
  未来 v7 时同一份清单会静默变成「声明 v7」——**宿主失去了「这个插件是哪个版本编译的」这条归因信息**。
- 端口退役没有任何清理机制：`adapters.json`、profiles、进程名表、home 正则、headless 表、clone 字典各自独立，
  只能人肉逐表删；留下的僵尸条目不会报错也不会被测试发现。

### 病根 3 · 迁移是「读的副作用」，没有状态机

- `LauncherSettings.Load()` 里的 v1/v2/v3 迁移只改内存对象，**返回后不落盘**，靠调用方恰好 Save 兜底——
  「只迁一次」实际是「每次启动重跑」；v3 迁移动作是 `Compiled.Clear()`，Save 失败一次用户就永久回到
  「每次启动重新编译着色器」。
- `LauncherAppearance.Load()` 里跑 `MigrateLegacyFileIfNeeded`（读的副作用），7 个调用点都可能触发，包括 UI 线程
  窗口构造时。
- 数据目录迁移没有「完成」概念：`CopyDataTree` 逐文件吞异常，随后**无条件**写锚点（已抽验：`File.WriteAllText`），
  断电/被杀 → 锚点指向新目录但 `settings.json` 可能没复制过去 → 下次启动读到默认值。
- 存档目录替换靠「旧目录改名 aside → 新目录 rename」，两次 Move 之间中断只剩 `*.rollback-*`，而
  `SlotPattern` 不匹配带后缀的名字 → 存档「消失」，且没有启动期恢复逻辑。

### 病根 4 · 测试保护的是「枚举」，不是「契约语义」

- `adapter-contract` 名字叫契约，实际只比三份常量表，连引擎都不编译；真正测引擎的用例在 `repository-builds`，
  用自写 fixture，覆盖了「展开对不对」，没覆盖「冲突时谁赢」。
- 66 条 `adapters.json` 与真正有专属配置档的 6 个端口**几乎不相交**（5 个不在前者）——最需要保护的端口恰好
  测试与参数合法化都够不着。
- 插件契约测试只链接 5 个无 WinUI 的契约文件，完全没覆盖默认接口方法语义、facade 能力判定、tone 词表一致性、
  声明式组件投影。
- 迁移路径（`data-root.txt` 锚点、appearance/connection 迁移、`DefaultsVersion`、`QuarantineCorruptSettings`、
  `ReplaceDirectory` 中断态）全部无测试。

---

## 二、各子系统最该先动的条目

### 插件契约兼容（12 条中优先级最高的 4 条）

1. **双向版本边界** `PluginManifest.cs:147-158`：加 `requiresContract`（下限），`IsLoadable` 同时拒绝太低；
   给每个接口成员记 `[IntroducedInContract(n)]`，CI 用反射比对上版程序集，多成员却没 bump 就失败。
2. **`contractVersion` 缺省值改 0** `PluginManifest.cs:82`：0 = 未声明，按最低版本处理并记 Warn；
   README 同步改成「必填」。
3. **能力判定收敛成一处** `Capabilities.cs` + facade + `CanXxx` + storage lambda：单一
   `PluginCapabilityPolicy.Decide(manifest, capability, prefs)`；`ShowNotice`/`Publish` 也走它；
   能力表改成「强制/可选/免费」三档数据。
4. **`IPluginHost` 拆域** `Contracts.cs:109-192`：19 个成员绑在一个接口上，v7 加任何服务都要全体 bump；
   改成 `host.Services.Get<T>()`，新服务只 bump 服务所在接口。

### 端口/版本契约适配（12 条中优先级最高的 3 条）

1. **合并优先级显式化**：抽 `MergeLaunchSources(contract, adapter, profile)` 单点 + precedence 表 +
   黄金用例（输入三份数据 → 期望 argv/env 快照）。这是另外 4 条问题的根。
2. **删掉影子实现**：`BuildLeonidaParamEnv`（C# 一份、JSON 一份，已经漂移：`balanced` 折成 0.6 vs 0.6667）；
   `LauncherSaves.UsesDirectDataDir`（与 profile 的 `dataLayout` 抢权威）。
3. **特殊规则升数据**：`vodka-mfg` 62 行专属补丁（`SpecialRule: "vodka-mfg"`）改成通用
   `rule: {when, then}` 求值器，否则第 2 家端口会写第二份 62 行。

**「新增一个端口要改几处」的实测**：只走 version.json 契约 = 0 处代码；要专属设置页 + 存档差异 + 无窗口运行
（近三个端口的典型组合）= **9 处左右、跨 6 个文件**，其中至少 6 处是 C#。

### 存档/设置/迁移（12 条中优先级最高的 3 条）

1. **`Saves.Dir` 语义拆分** `LauncherSaves.cs:407-497`：把「启动器侧浏览根」与「游戏运行根」显式命名
   （`LibrarySavesDir` / `RuntimeSavesDir`），别让 `Saves.Dir` 冒充游戏目录——现在它可以和游戏实际读的
   目录永久不一致且不报警。
2. **迁移落盘 + 状态**：`Load` 返回「是否迁移」，强制写回；数据目录锚点带状态
   （`migrating:<dir>` / `done:<dir>`），复制失败阻止写指针；锚点改原子写。
3. **设置收根**：6 份设置归到 `DataDir` 下（保留一次性 copy 迁移）；短期至少在「迁移数据目录」对话框列出
   不会被带走的东西。

---

## 三、优先级路线（建议）

| 优先级 | 事项 | 为什么先做 |
| --- | --- | --- |
| P0 | 插件契约：双向版本边界 + `contractVersion` 缺省改 0 + 成员快照测试 | 第一次「改成员形状」时，否则旧插件会在 `Initialize` 里抛 `MissingMethodException`，且无法归因版本 |
| P0 | 端口层：`MergeLaunchSources` + precedence 表 + 黄金用例 | 它让后面所有「加数据就行」的承诺成立；不做的话第 4 次配置变更会再交一次学费 |
| P1 | 能力判定单点化 | 能力模型是唯一可能被误当信任边界的东西，4 个判定点意味着它现在不可信 |
| P1 | 迁移状态机（settings 落盘、锚点状态、`*.rollback-*` 启动恢复） | 不崩、只静默丢数据的那类故障，最难查 |
| P2 | 画笔/tone 词表收进契约；`IPluginHost` 拆域；端口 registry；设置收根 | 结构性债务，改一次疼一次，但不紧急 |
| P2 | 测试补齐（契约逻辑测试项目、迁移测试、迁移/冲突优先级） | 上面每一件都需要它来防回归 |

---

## 四、抽验记录（人工核对过的结论）

| 结论 | 核对结果 |
| --- | --- |
| `contractVersion` 缺省 = 宿主当前版本 | ✅ `PluginManifest.cs`：`public int ContractVersion { get; set; } = PluginContract.Version;` |
| `ShowNotice` 定义两份 | ✅ `Contracts.cs:182` 与 `IOverlaySurfaceProvider.cs:132` |
| facade 的 `ShowNotice` 不查能力 | ✅ `LauncherPluginServices.cs:381-382` 直接 `Bridge.ShowNotice(...)` |
| `danger` 映射到三套词表都没有的键 | ✅ `LauncherWidgetsSurface.cs:936`：`"danger" => _brush("RepositoryNewBadgeBrush")` |
| 存档有三个解析器 | ✅ `LauncherSaves.cs:407 / 434 / 464` |
| 数据目录锚点无条件写 | ✅ `LauncherPaths.cs:241-254`：复制后直接 `File.WriteAllText(DataRootAnchorFile, root)`，不校验复制完整性 |
| 外观文件钉死在 LOCALAPPDATA | ✅ `LauncherAppearance.cs:184`：`Path.Combine(localAppData, "Ramirinko", "LauncherVI")` |
| `launch-profiles.json` 数据规模 | ✅ 1.9 MB、6 份 profile、schemaVersion + profiles，字段含 `storage/keybindSchema/pages` |

---

## 五、一句话总结

**加法阶段安全，减法阶段没有护栏。** 这套兼容层的单点设计（可收集 ALC、纯函数式契约展开、profile 的
option→target 求值、`ReplaceSaveContainer`、`QuarantineCorruptSettings`）都说明作者知道正确姿势；
问题不是「不懂」，是**同一件事有多份实现、且没有一处被指定为权威**。

下一次改布局/改契约时，症状大概率不是崩溃，而是「静默读到空的东西」——存档列表空了、外观回默认、
预编译标记反复丢失。这三种现象现在没有一条会报错。
