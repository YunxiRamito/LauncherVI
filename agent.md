# agent.md · 界面控件开发约定

给以后动前端的人（和 AI）看的。这里只写**必须遵守的硬约定**和它们对应的真实 API，
不写设计理念。违反其中任何一条，界面上都会出现肉眼可见的不一致：

- 圆角不跟窗口风格（Win10 还留着圆角）
- 图标在 Win11 上变成实心/方框
- 换了主题色但某个面板还是旧色
- 键盘走位跳格、按 Enter 打不开
- 面板开了没声音、或连按 ESC 叠音

---

## 1. 创建按钮与容器

**用现成样式，别自己拼**：

| 用途 | 用什么 |
|---|---|
| 主界面实心按钮 | `Template="{StaticResource SolidSurfaceButtonTemplate}"` |
| 设置页卡片 | `Style="{StaticResource AppearanceCardStyle}"` |
| 设置左栏分类按钮 | `Style="{StaticResource CategoryButtonStyle}"` |
| 设置页标签文字 | `Style="{StaticResource AppearanceLabelStyle}"` |
| 设置页下拉 | `Style="{StaticResource AppearanceComboBoxStyle}"` |
| 日志页按钮 | `Style="{StaticResource SavesActionButtonStyle}"`（仓库页同名风格） |

**颜色一律从调色板取**，不要写死色值：

```csharp
SetBrush(Root.Resources, "LineBrush", _palette.Line);      // MainWindow.Appearance.cs
var line = (Brush)Root.Resources["LineBrush"];
```

调色板来源是 `LauncherPalette`，主题色由 `LauncherAppearanceSettings` 决定。
写死颜色在切换主题色（罪城粉 / 蓝调 / 用户自选）时会被漏掉。

**弹窗和浮层需要单独传主题**。WinUI 的 Popup 有独立的资源查找范围，单设 RequestedTheme 只能切换明暗。设置页把当前 LauncherPalette 和窗口风格交给 LauncherDialogTheme.FromPalette，弹窗统一用 LauncherDialog.Create。强调文字用 Accent，实色控件用 ControlAccent 和 OnAccent 配对，避免用半透明卡片反推背景。Flyout 和 MenuFlyout 在 Opening 中准备好内容后调用 LauncherDialog.ApplyFlyoutPalette。新增控件的模板资源在共用工厂补齐，避免在某个业务面板单独覆盖。

使用原生滚动表单时，将标题字符串传给 `LauncherDialog.Create` 并指定 `useNativeTitle: true`，让 WinUI 管理标题和滚动区域。正文直接传入表单容器，不要再嵌套 `ScrollViewer`。需要显示结果时走现有的 `LauncherDialog.ShowSerializedAsync` 或 `TryShowSerializedAsync`，避免多个弹窗争用同一个窗口。

**构建检查 VI0001**。主项目在 `PrepareForBuild` 之前运行 `tools/Test-DialogTheme.ps1`，设计器加载时跳过。在启动器检出根目录执行 `pwsh -NoProfile -File tools/Test-DialogTheme.ps1` 可单独复查。脚本扫描 `src/` 下的 C# 和 XAML，拦截常见的直接构造、显式类型的 `new()` 和 `<ContentDialog>` 标签。遇到 VI0001 时，按报错文件和行号将创建逻辑移到共用工厂，并确认传入的是当前窗口的调色板。

现有例外只覆盖工厂自身、使用独立调色板的 AI 弹窗，以及删除存档时遇到 COM 异常的系统确认框。脚本同时核对例外的数量与调用路径。迁移旧弹窗时同步收紧脚本中的对应条目。脚本做静态文本检查，无法验证运行时资源、控件状态和间接创建的弹窗。

验收时将 Windows 强调色和启动器自选色设成明显不同的颜色，实际打开弹窗和二级浮层。分别在深浅色下核对底色、主次按钮、勾选及半选、悬停与按下，换色后重新打开，再核对方角、圆角和系统高对比度。只看页面截图或网页预览无法验收原生弹窗。

**AutomationId 必须给**，且要稳定：

```xml
AutomationProperties.AutomationId="SettingsGeneralButton"
```

不要依赖自动生成的 `btn-xxx-1a2b`（每次运行都会变，UI 自动化会失效）。

---

## 2. 圆角：一律不写死

窗口风格切 Win10 时全局要变直角，切 Win11 恢复设计圆角。硬编码 `CornerRadius` 是
漏网的主要原因。

**XAML 里**：能不加就不加。需要卡片/按钮造型时用样式，不要逐个元素写 `CornerRadius`。
确实必须写死的（例如图标底、标记条），保持字面量即可 —— 圆角引擎会把它当"设计值"登记。

**代码里动态创建的控件**，建完立刻过一遍：

```csharp
LauncherCornerStyle.Sweep(row.Card);                 // 整棵子树
LauncherCornerStyle.Apply(badge, Border.CornerRadiusProperty, 6);  // 单个属性
```

`LauncherCornerStyle`（`src/MainWindow/LauncherCornerStyle.cs`）只登记**设计值**，
Win11 切回来靠这张表还原；主题资源与 `TemplateBinding` 驱动的元素不进表，跟着
`ControlCornerRadius` / `OverlayCornerRadius` 走。

**弹出层**（Popup / Flyout / 覆盖层）不在主可视树上，要在打开时补一次：
参考 `MainWindow.Tasks.cs` 里 `SyncCornerRadiiAfterLayout(ParamsFlyout)`、
`MainWindow.Themes.cs` 的 `DropDownOpened` 补扫。

---

## 3. 图标字体

```xml
<FontIcon Glyph="&#xE713;" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" FontSize="21" />
```

- **必须**写这个带回退的字体栈，不要写死 `Segoe MDL2 Assets`
- 运行时会按窗口风格覆盖：Win11 → Fluent Icons，Win10 → 纯 MDL2
- **要"两种风格看起来一致"的图标**（例如存档图标，同一码位在 Fluent 里是实心），
  加 `Tag="KeepLegacyIconFont"`，表示不要跟随窗口风格：

```xml
<FontIcon x:Name="SavesIcon" Glyph="&#xE8B7" FontFamily="Segoe MDL2 Assets"
          Tag="KeepLegacyIconFont" />
```

---

## 4. 音效接入

面板不自己播声音，只发事件，由主窗口统一播：

```csharp
// 面板侧
public event EventHandler<string>? SoundRequested;
SoundRequested?.Invoke(this, "selected");

// 主窗口侧（已接好，新增面板照抄一行）
ParamsFlyout.SoundRequested += (_, id) => PlayThemeSound(id);
```

**action id 语义**（`src/Theme/LauncherThemeSoundPlayer.cs` 的 `FindSound`）：

| id | 用在哪 |
|---|---|
| `selected` | 按下/点击，**含一级进二级** |
| `select` | 同层内移动选中项 |
| `progress` | 拖动进度 |
| `back` | 返回 / 关闭 / ESC |
| `toggle` | 开关 |

规则：

- 换层：一级 → 二级用 `selected`，二级 → 一级用 `back`
- 不要在同一次交互里叠发两声音效
- 面板已在关闭中时不要再发（连按 ESC 不许叠音）
- 确认/提交类操作不套 `back`

---

## 5. 键盘与焦点

**主界面**的走位是登记制的：

```csharp
_spatialControls.AddRange(new Control[] { GreetingAvatarButton, RepositoryPicker,
    SettingsButton, LaunchButton, ForceStopButton, ParamsButton });
_mainFocusFrost.Attach(control);        // 焦点霜化，否则键盘焦点没视觉
```

新增可聚焦控件要同时做三件事，少一件就会跳格或没焦点框：

1. 加进 `_spatialControls`
2. `_mainFocusFrost.Attach(...)`
3. 需要特例走向时在 `FindSpatialNeighbor` 里显式返回（例如快捷栏关闭时
   「一键部署 ← 设置 ← 账号」这条链）

**面板**打开后要把焦点交给第一个可操作项，且必须延后到布局之后
（刚撕掉 `Collapsed` 的元素立刻 `Focus` 会被丢掉）：

```csharp
DeferFocus(SearchToggle, FocusState.Programmatic);   // LauncherRepositoryPickerPanel
```

**Enter 打开**：自定义 `ControlTemplate` 的按钮要自己处理 `KeyDown`，不要指望
默认行为；处理完把 `args.Handled = true`，否则同一个键会被下层再消费一次。

**返回键**：二级页面先回一级，再退出（见 `SettingsPane.ShowCategoryList()`）。
不要一步退到底。

---

## 6. 文案本地化与端口专项配置档

四条语言表都要加：`launcher-strings.json` 的 `zh-CN` / `en` / `ja` / `zh-Hant`，
键名风格跟随现有前缀（`settingsXxx` / `appearanceXxx` / `repositoryXxx` / `consoleXxx`）。

**设置项搜索**

- 增删设置时同步检查搜索入口和定位。常规 XAML 用同名前缀的 `FooLabel`、`FooTitle` 或 `FooHeading` 和 `FooToggle` 等控件，说明用 `FooHint` 或 `FooDescription`。不规则命名可以通过 `AutomationProperties.SetLabeledBy` 关联。搜索直接复用本地化后的标签和固定选项。
- 新页面在 `SettingsPane.Search.cs` 的 `BuildSettingIndex` 接入内容根。动态行和折叠分组复用页面定义及稳定键，参考 `IndexNotificationSettings` 和 `IndexLaunchSettings`。移除项目时一起删除专用映射。索引不采集用户填写的值、路径、密钥或通知正文。
- `dotnet run --project tests/settings-search/SettingsSearchChecks.csproj` 可在后台检查四语检索、动态增删和控件标签覆盖。

**端口专项启动配置档（`launch-profiles.json` — 云端热同步 + 本地兜底）**：
- 内置 6 套数据驱动配置档（`vodka`、`larp-d`、`revictory`、`mandy`、`vida`、`larp-upstream`），编译时以逻辑名 `LauncherVI.PortProfiles` 内嵌自 `Resources/compiled/launch-profiles.json.gz`，同时在线托管于 **`https://api.ramirinko.top/launch-profiles.json`**（R2 桶 `launcher-assets` 对象 `launch-profiles.json`）；
- **云端热更新**：每次启动游戏前（与 `repos` 目录并发 `If-None-Match` 条件请求，4 秒超时）、打开启动参数页/右栏浮层（30 秒节流后台检查）或点击「刷新配置」按钮时自动对比云端 JSON；有更新时原子写入本地缓存 `<DataDir>\launch-profiles-cache.json` + `.meta.json` 并热刷新界面，304 零开销复用，404/断网沿用本地缓存或内嵌基线；日后增删端口页面、页面标题、分区、选项与控件类型**只需更新云端 `launch-profiles.json` 上传 R2，无需重新打包发版启动器**；
- **全 JSON 驱动 UI 结构**：页面数量、页面标题/描述/图标（`pages[]`）、分区（`sections[]`）、每个选项的名称/描述/默认值/依赖条件与 WinUI 3 控件类型均完全由 JSON 描述，支持 `toggle`（开关）、`checkbox`（复选框）、`radio`（单选框组，可选 `layout: "horizontal"|"vertical"`）、`select`（下拉选择框）、`number`（数字输入框）、`text`（文本输入框）、`path`（路径选择框）、`keybinds`（键鼠映射表）；`extends` 补丁还支持 `removePages`、`addOptions`、`removeOptions`、`overrideOptions`、`extraPages`；
- 增删选项、选择项或页面文案时必须同批维护 `zh-CN` / `zh-Hant` / `en` / `ja` 四语字段（避免 `label == description` 重复或裸 ASCII 键名），且所有 INI 键、CLI 开关与环境变量均须与端口二进制实测一致，禁止跨端口泄漏不支持的标志；
- 未命中配置档或显式声明 `launchProfile: "none"` / `false` 的仓库必须保持 `ResolveForRepo(...) == null`，确保经典启动参数界面与启动行为 100% 不变。

改动 `launcher-strings.json` 或 `launch-profiles.json` 后**必须重压内嵌资源**，否则界面仍读取旧的压缩资源：

```powershell
pwsh -NoProfile -File tools/Compress-Resources.ps1 -Root "."
```

`Resources/compiled/*.gz`（含 `launcher-strings.json.gz` 与 `launch-profiles.json.gz`）是内嵌资源，是要提交的（不是构建产物）。

---

### 启动器崩溃回执强制流程

开始任何启动器维护前，先用本机既有 SSH 配置检查主站与备用站的崩溃回执 `open/` 目录。有待处理回执时优先分析并修复；只读取脱敏所需字段，原始回执、私密路径和凭据不得进入仓库或公开 PR。修复完成并通过本批最小验证、修复 PR 已提交后，即可清理**已由该修复明确解决**的对应节点 `open/<fingerprint>.json`，不必等待正式发版；未解决或根因不确定的回执必须保留。清理后在对应节点同目录 `HANDOFF.md` 追加结构化记录：UTC 日期、指纹、受影响版本、根因、修复提交、PR、发布版本（尚未发布时写“未发版”）、已清理节点。该交接文件只留在对应节点，不得提交到公开仓库。
## 7. 提交与合并铁律（日常改代码走 PR，纯发版可直接推 main）

- **日常代码、资源、文档与重构改动禁止直接向 `main` 裸推**：一律从最新 `main` 切出独立分支，推送到远端后创建 Pull Request（等待 CI 通过或完成本批最小范围验证），再通过 PR 合并入 `main`。
- **发版（Release）例外**：所有待发功能与修复 PR 均已合并进 `main` 后，纯发版 bump 提交（仅更新 `LauncherVI.csproj`、`bootstrap/Prereq/LauncherVI.Prereq.csproj` 版本号与 `CHANGELOG.md`）**无需额外开 Release PR**，确认工作树干净、资源已重压且本地构建/校验通过后，可直接提交并推送到 `main`，随后立即执行第 10 节推包流程。

### 提交前自检

遵循「最小范围测试」原则，按本批改动范围运行对应校验，并用锁定 SDK `8.0.425` 构建：

```powershell
$env:DOTNET_ROOT = "<pinned-dotnet-8.0.425-root>"
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"

pwsh -NoProfile -File tools/Compress-Resources.ps1 -Root "."
dotnet build LauncherVI.csproj -c Debug -p:Platform=x64 --no-restore   # 0 error；记录并区分环境警告

# 按改动模块挑选对应单测（更新引擎/存档测试须传项目盘独立临时目录，UpdateChecks 不加 -p:Platform=x64）
dotnet run --project Updates/test/UpdateChecks.csproj -c Release -- "<项目盘临时目录>"
dotnet run --project tests/repository-builds/RepositoryBuildChecks.csproj -c Release
dotnet run --project tests/plugin-manifest/PluginManifestChecks.csproj -c Release
dotnet run --project tests/adapter-contract/AdapterContractChecks.csproj -c Release
dotnet run --project tests/engine-operations/EngineOperationsChecks.csproj -c Release -- "<项目盘临时目录>" --downloads-and-saves
```

构建被正在运行的启动器锁住时，不要为了验证去杀掉用户正在看的预览窗口。使用项目盘临时输出目录，避免污染 `bin`：

```powershell
dotnet build LauncherVI.csproj -c Debug --no-restore `
  -p:OutDir=".tmp\buildout\" -p:IntermediateOutputPath=".tmp\obj-main\"
```

`NU1900` 这类 NuGet 漏洞索引缓存权限警告不等同于代码编译失败，要在交付记录中注明。`NETSDK1112`、缺少 SDK/runtime 包和锁文件属于环境阻断，不能写成“已验证”。

然后真机看一眼：**Win11 与 Win10 各切一次**，确认这张表里没有一项是坏的：

| 检查项 | 期望 |
|---|---|
| 圆角 | Win10 全直角，切回 Win11 恢复设计圆角 |
| 图标 | 两个风格都不出现方框/实心错位 |
| 主题色 | 换成罪城粉/其它预设，面板颜色跟着变 |
| 键盘 | Tab/方向键不跳格，Enter 能打开，ESC 能退一层 |
| 音效 | 按下有声、返回有声，连按 ESC 不叠音 |

---

## 8. 版本号规则

三处数字必须对得上，别凭感觉填：

| 位置 | 取值 | 例子 |
|---|---|---|
| `<Version>` / `<InformationalVersion>` | 发布标签 | `0.2.3` |
| `<AssemblyVersion>` / `<FileVersion>` | 四段内部版本 | `0.2.3.0` |
| 清单 `version` / 包文件名 | 与 `FileVersion` 一致 | `0.2.3.0` |

**发布标签从 `0.2.3` 起不带后缀**：不再写 `-alpha` / `-rc`，一个版本就是一个正式号。
旧标签（`0.2.2-rc.9` 这些）只留在历史 release 里，新包一律 `X.Y.Z`。

**映射规则（`Updates/UpdateVersion.MapReleaseLabel`）**：

```
X.Y.Z          →  X.Y.Z.0     （正式版，第四段 0）
X.Y.Z-alpha.N  →  X.Y.Z.N     （历史标签，仍可比）
X.Y.Z-rc.N     →  X.Y.Z.N     （历史标签，仍可比）
```

所以：

- 出包时标签 `0.2.3` 对应的四段版本是 `0.2.3.0`
- 下一个版本 → `0.2.4` / `0.2.4.0`；同一版本要重发才用第四段递增（`0.2.3.1`）
- 更新客户端靠这个比较：清单标签先归一成四段，再和本机 `FileVersion` 比

出包命令（`-Version` 必须给**四段**版本，因为更新包的包名要匹配
`LauncherVI-[四段].zip`，更新助手会按这个正则校验）：

```powershell
pwsh -NoProfile -File tools\build-installer.ps1 -Version 0.3.2.0
pwsh -NoProfile -File tools\publish-update.ps1 -Version 0.3.2.0 -Channel alpha -Proxy http://127.0.0.1:7890
pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action release -Version 0.3.2.0 -Label 0.3.2 -Title "Launcher VI 0.3.2" -Stable -ChangelogFile <说明.md>
```

GitHub / gtahub 的 release 标签用**发布标签**：`v0.3.2`（不带后缀，且正式版不要标 Pre-release，确保 GitHub `releases/latest/download/manifest.json` 指向最新版本）。
---

## 9. 运行时依赖：绝不允许更改运行时（铁律）

自更新 zip **不带运行时**，老用户升级时会拿 `manifest.json` 里的 `runtime` 指纹（`net=...;winui=...;sdk=...`）与本机已装运行时逐字比对。**只要运行时指纹变动（哪怕只是 .NET 8 的小补丁号从 `8.0.31` 漂移到 `8.0.33`），热更新就会被挡下，强迫所有老用户重新下载完整安装包。**

因此（铁律）：

- **禁止更换或升级运行时**：不仅不能升大版本（保持 `net8.0-windows10.0.22621.0`），**连 .NET 8 补丁号也不允许变动**。当前线上基准指纹为：
  `net=8.0.3126.42015;winui=3.1.8.2503;sdk=10.0.22621.55`（对应 `.NET 8.0.31` / 锁定 SDK `8.0.425`）。
- **构建/出包必须钉死使用 SDK `8.0.425`**：通过 `DOTNET_ROOT` / `LAUNCHER_DOTNET` 固定到本机 `8.0.425` 工具链目录，禁止顺手切到机器上其他更新的 SDK（例如 `8.0.427` 会隐式把自包含运行时升成 `8.0.33`，导致 `net=` 指纹变化、老用户无法热更新）。测试工程也不许写 `net9.0`（`Updates/test/UpdateChecks.csproj` 已对齐回 8.0）。
- **发版前必核 `runtime` 指纹**：跑完 `tools\build-installer.ps1` 后，必须核对输出的 `运行时指纹` 与上一版线上 `manifest.json` 的 `runtime` 完全一致；不一致立刻停发并排查 SDK/包版本，绝不允许带漂移指纹推送到 R2 / GitHub / gtahub。
- **Windows App SDK 版本按需不动**：`Microsoft.WindowsAppSDK` 现在钉在 `1.8.260710003`，
  它要求的运行库下限是 `8000.921.1539.0` —— 这是官方 `aka.ms/.../latest` 真正能装到的版本。
  往上跳会让「安装器补齐运行时」补不上，出现装完还弹「缺运行时」
- 真要动，必须先经用户明确批准，并确认：**官方安装包能装到对应版本**、`bootstrap/Prereq` 的下限跟着改、老用户有明确的升级告知。

同理，`bootstrap/Prereq` 里的运行时下载地址也别随便换：优先直链，
`aka.ms/.../latest` 只作兜底（它曾经长期指向旧包，装出来的 DDLM 版本不够）。
---

## 10. 发版流程（推包）

六个环节要同步完成：**R2（主更新源）、GitHub Release（同时作为第 4 路更新源）、gtahub Release、VI / VIX 双站更新镜像、官网四语更新日志（`vi.ramirinko.top/changelog/`）、社区 QQ 群批量更新公告**。少一处就会出现“四源测速选到旧版本、部分用户收不到更新、官网与客户端版本日志不同步，或群友不知道已发新版”。

> **脱敏与零密钥原则**：所有 API Token、签名私钥、SSH 私钥、账号 ID 与私有主机地址一律仅存于本机未入库配置文件或环境变量，禁止写入仓库源码、文档、发布说明或提交记录。

### 10.1 改版本号与变更记录

按第 8 节：正式版标签 `0.3.2` ⇔ 四段 `0.3.2.0`（同版本热修递增第四段，如 `0.3.1.1`）。三处同步更新：

```
LauncherVI.csproj                           Version / AssemblyVersion / FileVersion / InformationalVersion
bootstrap/Prereq/LauncherVI.Prereq.csproj   Version
CHANGELOG.md                                顶部新增本次版本条目
```

发版前先确认所有待发 PR 均已合入 `main`、工作树只包含本次发版 bump 与已审阅内容，远端 `origin/main` 已 fetch 并与本地提交关系明确；若改过 `launcher-strings.json` 或 `launch-profiles.json`，务必先跑 `tools\Compress-Resources.ps1 -Root "."`。纯发版 bump 提交直接提交并推送到 `main` 即可（无需再开 Release PR）。不要把 `.preview/`、`.tmp/`、`tools/secrets/`、运行日志、运维脚本或用户数据提交进仓库。

#### 发版更新日志格式与口吻约定（Release Notes，面向玩家）

GitHub Release、gtahub Release、R2 `notes/<四段版本>.md` 及同步到官网的更新说明，**统一以 `v0.2.6` 的版式为严格格式基准**，不要自由发挥成其它排版：

1. **严格 Markdown 格式约定**：
   - **顶部元信息**：固定只放两行普通文本（第一行末尾留两个空格强制换行），**禁止**在正文开头重复写 `Launcher VI X.Y.Z` 大标题，也**禁止**把这两行包成 `- ` 无序列表；
   - **分节标题**：统一用二级标题 `## `（**禁止**用加粗文字冒充标题，也**禁止**跳级用 `###`），固定按以下顺序排列（无内容的小节可省，`## 更新说明` 永远必留且垫底）：
     1. `## 新增`
     2. `## 优化`（可选；体量小时可并入 `## 新增` 或 `## 修复`）
     3. `## 修复`
     4. `## 更新说明`
   - **列表层级与标点**：
     - 重点功能使用 `- **加粗主题**：` 领起，下挂 **2 空格缩进**的二级子项（`  - **子项名**：说明；`），同组子项前几条用分号 `；`，最后一条用句号 `。`；
     - 简短的独立改动/修复用单层 `- ` 一句话讲清，不硬拆子项；
     - 含社区 PR 时，在对应条目主题后以括号致谢，如 `（感谢 **@用户名**，PR #XX）`；
     - 版本号、标签与安装包文件名统一用反引号 `` `...` `` 包裹；
   - **`## 更新说明` 固定两条**：第 1 条说明旧版启动器内点「检查更新」即可增量热更新（无需重下完整安装包）；第 2 条给出全新安装包文件名（`LauncherVI-Setup-<四段版本>.exe` / `LauncherVI-Setup-latest.exe`）。
2. **玩家口吻与用词要求（少术语、不板正、可卖萌）**：
   - **尽量避免专业术语与源码黑话**：不要在 Release Notes 里堆类名、文件名、字段名、底层 API 词或“契约闭环 / 状态机 / 渲染管线 / 边界门禁”这类工程黑话，全部翻译成玩家打开启动器能直观感受到的变化；
   - **语气自然轻松，不需要端着**：像跟群友安利新版本一样亲切，适度带一点俏皮语气、颜文字或少量小表情卖个萌（如 `(｡･ω･｡)`、`✨`）完全可以，但要克制、别满屏刷 emoji 影响阅读；
   - 仓库里的 `CHANGELOG.md` 面向维护者，可保留必要的技术定位摘要；对外发布的 Release Notes 严格遵守本节格式与口吻。
3. **标准模板（直接照抄结构填内容）**：

```markdown
发布标签：`vX.Y.Z`  
清单 / 文件版本：`X.Y.Z.0`

## 新增

- **重点功能主题**：
  - **子亮点一**：用大白话讲清楚玩家能看到/用到的变化；
  - **子亮点二**：说明怎么操作或带来了什么爽点。
- **另一个独立新功能**：一句话说清效果。

## 修复

- 修复了玩家会遇到的具体问题一（感谢 **@贡献者**，PR #XX）；
- 修复了具体问题二。

## 更新说明

- 已安装旧版启动器的朋友，直接打开点击「检查更新」即可一键热更新至 `X.Y.Z.0`，不用重新下载大包；
- 全新安装请下载 `LauncherVI-Setup-X.Y.Z.0.exe`（或固定链接 `LauncherVI-Setup-latest.exe`）。
```

### 10.2 出包与指纹验收

```powershell
# 必须先杀进程，否则 bin 被锁（MSB3027）
Get-Process LauncherVI -ErrorAction SilentlyContinue | Stop-Process -Force

# 固定使用 SDK 8.0.425（防运行时指纹漂移）
$env:DOTNET_ROOT = "<pinned-dotnet-8.0.425-root>"
$env:LAUNCHER_DOTNET = "$env:DOTNET_ROOT\dotnet.exe"
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
& $env:LAUNCHER_DOTNET --version   # 必须输出 8.0.425

pwsh -NoProfile -File tools\build-installer.ps1 -Version 0.3.2.0
```

产物（工作区 `.preview\publish\` 下）：

```
setup\LauncherVI-Setup-0.3.2.0.exe
feed\LauncherVI-0.3.2.0.zip          自更新包（仅含启动器自有文件，根目录必须是 LauncherVI.exe）
feed\manifest.json                   RSA-PSS 签名清单
feed\manifest-mirror.json            兼容 <=0.3.1.1 老客户端的同内容签名清单
```

出包后立即解码 `feed\manifest.json` 里的 `payload` 核验三项：
1. `version` 与 `LauncherVI.dll` 的 `FileVersion` 均为四段目标版本（如 `0.3.2.0`）；
2. `runtime` 与线上基准完全一致（`net=8.0.3126.42015;winui=3.1.8.2503;sdk=10.0.22621.55`）；
3. `sizeBytes` / `sha256` 与本地 `LauncherVI-0.3.2.0.zip` 一致。

当前 `build-installer.ps1` 生成自包含安装包（带 .NET / Windows App SDK 运行时），自更新 zip 按 `LauncherPayload.ps1` 分类只带启动器自有文件。不要手工增删 zip 内文件，以脚本闸门为准。

### 10.3 发到 Cloudflare R2（主更新源 `dl.ramirinko.top`）

标准入口（从 `tools\secrets\cloudflare-r2.token` 或环境变量 `CLOUDFLARE_API_TOKEN` 读凭据）：

```powershell
pwsh -NoProfile -File tools\publish-update.ps1 -Version 0.3.2.0 -Channel alpha -NotesFile ..\.preview\release-notes-0.3.2.0.md -Proxy http://127.0.0.1:7890
```

必须上传并核验以下 **6 个对象**（先传载荷再传清单，确保客户端不会在载荷未就绪时拉到新清单）：

1. `launcher/packages/LauncherVI-<四段版本>.zip`（`Content-Type: application/zip`）
2. `launcher/setup/LauncherVI-Setup-<四段版本>.exe`（`Content-Type: application/octet-stream`）
3. `launcher/setup/LauncherVI-Setup-latest.exe`（固定下载直链，与带版本号 exe 同字节）
4. `launcher/notes/<四段版本>.md`（`Content-Type: text/markdown; charset=utf-8`）
5. `launcher/manifest.json`（`Content-Type: application/json`）
6. `launcher/manifest-mirror.json`（**必须同步保留并更新**，供 `<=0.3.1.1` 老客户端兼容）

随后清理 R2 中旧版本的 `packages/` 与 `setup/`（仅留当前版本与 `LauncherVI-Setup-latest.exe`），并对上述 6 个公网地址逐一 `HEAD` 校验可达与字节长度。

> **代理兜底**：若 `wrangler` 在代理环境下出现长时间卡死，可直接改用 Cloudflare R2 REST API（`curl.exe -X PUT --upload-file ... --proxy http://127.0.0.1:7890` + `Authorization: Bearer <token>`），逐一核对响应 `result.etag` 与本地 `Get-FileHash -Algorithm MD5` 一致即可，稳定性与速度均显著优于 `wrangler`。

### 10.4 GitHub Release（同时作为第 4 路受信任更新源）

**标签用发布标签，附件名用四段版本，且正式版绝不加 `--prerelease`** —— 自 `0.3.2` 起启动器把 `https://github.com/YunxiRamito/LauncherVI/releases/latest/download/manifest.json` 纳入四源测速，而 GitHub 的 `/releases/latest/` 只指向最新的**非草稿、非预发布** Release，且同目录下扁平解析 `LauncherVI-<四段版本>.zip`：

```powershell
gh release create "v0.3.2" `
  --title "Launcher VI 0.3.2" `
  --notes-file ..\.preview\release-notes-0.3.2.0.md `
  --target main `
  ..\.preview\publish\setup\LauncherVI-Setup-0.3.2.0.exe `
  ..\.preview\publish\feed\LauncherVI-0.3.2.0.zip `
  ..\.preview\publish\feed\manifest.json
```

发布说明保持结构清晰（新功能 / 修复 / 界面改动），避免把 GitHub 标签（`0.3.2`）直接当作 `build-installer.ps1` 的 `-Version` 参数（必须是四段 `0.3.2.0`）。

### 10.5 gtahub Release

先 `mirror`（把 `main` 与 tag 同步到 gtahub），再建正式 Release（使用 `-Stable` 开关）：

```powershell
pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action verify -Proxy http://127.0.0.1:7890
pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action mirror -Proxy http://127.0.0.1:7890
pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action release -Version 0.3.2.0 -Label 0.3.2 `
     -Title "Launcher VI 0.3.2" -Stable -ChangelogFile ..\.preview\release-notes-0.3.2.0.md -Proxy http://127.0.0.1:7890
```

`-Version` 管包名，`-Label` 管 tag 与标题。Forgejo 端若已有同名 release，默认不重建，需明确加 `-Update` 才更新文案或发布标记。`-Action verify` 是只读前置检查。

### 10.6 同步 VI & VIX 双站更新镜像（`vi.ramirinko.top` / `vix.ramirinko.top`）

启动器四源更新会将主站 `https://vi.ramirinko.top/api/launcher/update/manifest.json` 与镜像站 `https://vix.ramirinko.top/api/launcher/update/manifest.json` 作为国内低延迟镜像源。每次发版须同步更新双站的 4 份文件（使用工作区私有 `.preview/` 同步脚本，不提交进本公共仓库，不重启站点服务）：

- 公开接口契约（均须响应 `Cache-Control: no-transform` 且**零 `Content-Encoding`**，避免触发客户端防压缩校验）：
  - `GET/HEAD /api/launcher/update/manifest.json`
  - `GET/HEAD /api/launcher/update/latest`
  - `GET/HEAD /api/launcher/update/packages/LauncherVI-<四段版本>.zip`
  - `GET/HEAD /api/launcher/update/setup/LauncherVI-Setup-latest.exe`
  - `GET/HEAD /api/launcher/update/notes/<四段版本>.md`
- **原子切换顺序**：先上传 `.zip` / `LauncherVI-Setup-latest.exe` / `<ver>.md` / `manifest.json` 到暂存目录 → 远端逐一校验 SHA-256 → 先原子 `mv` 载荷文件 → **最后原子 `mv` `manifest.json`** → 清理旧版 zip → 公网 `Accept-Encoding: identity` 回读 `manifest.json`、`/latest` 及 zip `Content-Length`。

### 10.7 官网四语更新日志同步（`vi.ramirinko.top/changelog/`，由 Agent 自动完成）

上述 4 路发版源就绪后，同步发布官网更新日志，让首页最新发版卡片、`/changelog/` 页面和 `/rss.xml` 保持一致：

1. 在网站源码目录 `gta6-pc-port-dashboard/` 更新 `api/_launcher-changelog-seed.js`（及 `api/launcher-changelog.json`），在 `releases` 顶部新增本版本的四语（`zh-CN` / `zh-TW` / `en` / `ja`）更新日志条目，并同步更新 `index.html` 的默认版本占位；
2. 运行 `node --check api/_launcher-changelog-seed.js && node --test test/launcher-changelog.test.js` 验证格式与 RSS 输出；
3. 使用 `.preview/release-kit/` **仅打包 `api/_launcher-changelog-seed.js` 与 `index.html`**（`prepare.py` 出于运行态保护不打包 `.json` 文件，线上运行时直接由 seed JS 生效），依次 `preflight` → `stage` → `activate main` → 核验主站 → `activate mirror` → `cleanup`（若线上运行目录已有后台手改覆盖文件，则优先通过控制台带 `If-Match` 接口更新）；
4. 同步记录至 `gta6-pc-port-dashboard/change.md`，并线上读回主备两站 `https://vi.ramirinko.top/api/launcher/changelog`、`https://vix.ramirinko.top/api/launcher/changelog` 与 `https://vi.ramirinko.top/rss.xml` 确认新版本已生效。

### 10.8 推送社区 QQ 群批量更新公告（发版收尾必做）

R2、GitHub Release、gtahub Release、VI / VIX 更新镜像与官网更新日志全部读回确认后，使用工作区统一通知脚本实时拉取官网 `/api/content` 全部社区 QQ 群列表（主站不可达时自动回退镜像站），并与机器人已加入群列表求交集后节流批量推送更新公告：

```powershell
# 1) 先只读预览拉取到的官网群表、入群状态与公告正文（绝不发测试消息到群）
node ..\tools\notify-qq-groups.cjs launcher-release `
  --version 0.3.2.0 --label 0.3.2 `
  --download-url "https://dl.ramirinko.top/launcher/setup/LauncherVI-Setup-latest.exe" `
  --github-url "https://github.com/YunxiRamito/LauncherVI/releases/tag/v0.3.2" `
  --gtahub-url "https://git.gtahub.st/KitamaruRamito/LauncherVI/releases/tag/v0.3.2" `
  --summary "<一句话摘要>" --note "<要点1>" --note "<要点2>" `
  --dry-run

# 2) 确认群表与文案无误后去掉 --dry-run 正式批量推送（默认群间间隔 1800ms）
```

规则：
- 完整安装包链接默认使用固定地址 `https://dl.ramirinko.top/launcher/setup/LauncherVI-Setup-latest.exe`，**不要传带版本号的安装包 URL**。
- 默认动态发送至官网公布的全部社区群，未加入的群自动记为 `skipped_not_joined` 不中断整批；如需限定范围或对个别失败群补发，可传 `--groups <id1,id2>` 或 `--exclude-groups <id>`。
- 若需跳过独立命令，也可在 `tools\publish-update.ps1` 加 `-NotifyGroups`（预览用 `-NotifyDryRun`）；脚本以 `--soft-fail` 调用，群通知偶发异常不会影响已完成的 R2 推包。
- 若某版本因运行时变化不能热更新，传 `--hot-update no`（或在 `publish-update.ps1` 加 `-NoHotUpdate`）。
- 凭据与连接配置全部由本机未入库配置文件 / 环境变量提供，禁止往脚本、发布说明或公告里写令牌、密码或私有主机信息。

### 10.9 踩过的坑

| 现象 | 原因 / 处理 |
|---|---|
| `MSB3027 文件被 LauncherVI(N) 锁定` | 启动器还开着，先杀进程再构建 |
| `sdk-not-found` / `NETSDK1045` 或 `runtime` 指纹漂移 | 没钉死 SDK `8.0.425`，务必设 `DOTNET_ROOT`、`LAUNCHER_DOTNET` 与 `PATH` 并核验 `dotnet --version` |
| `wrangler` 传 R2 卡死数分钟 | 代理下 `wrangler` 偶发挂起；改用 `curl.exe -X PUT --upload-file --proxy` 调 R2 REST API 并逐一比对 ETag 与本地 MD5 |
| GitHub 更新源仍返回旧版本 | 误给 `gh release create` 加了 `--prerelease` 导致 `/releases/latest/download/manifest.json` 未切换，或漏传 `manifest.json` / `LauncherVI-<四段版本>.zip` |
| `prepare.py` 报 `disallowed file type: api/launcher-changelog.json` | 官网 overlay 只打包 `api/_launcher-changelog-seed.js` 与 `index.html`，不要把 `.json` 放进 `files.json` |
| `UpdateChecks` / `EngineOperationsChecks` 启动报错 | 两者需传入项目盘独立临时目录参数；`UpdateChecks` 不传 `-p:Platform=x64` |
| gtahub 返回 **HTTP 503 Maintenance** | 站点维护，不是我们的问题；过一会儿重试，GitHub 那边不受影响 |
| drift：多源附件字节不同 | 重新 build 会让 zip 字节变化。以本次最终构建产物为准，同步上传 R2 / GitHub / gtahub / VI / VIX 并用 SHA-256 校验 |
| `launcher-strings.json.gz` 冲突 | 二进制资源不手工合并，跑 `tools\Compress-Resources.ps1 -Root "."` 重新生成 |
| `.preview\publish\setup` 里的安装包忽然没了 | 有脚本/清理把它当临时文件删了。出包后立刻发版，别隔太久 |

### 10.10 发版后自检

1. **R2**：`manifest.json` / `manifest-mirror.json` 的 payload `version` / `runtime` / `sha256` / `sizeBytes` 与本地 zip 一致，固定安装包链接与 `notes/<ver>.md` 可读，旧包已清理
2. **GitHub & gtahub**：均指向 `main` 对应提交且为正式 Release（非 Pre-release），附件齐全且 SHA-256 与本地最终产物一致；验证 `https://github.com/YunxiRamito/LauncherVI/releases/latest/download/manifest.json` 返回新版本
3. **VI & VIX 更新镜像**：双站 `/api/launcher/update/manifest.json`、`/latest`、`/packages/LauncherVI-<ver>.zip`、`/setup/LauncherVI-Setup-latest.exe`、`/notes/<ver>.md` 均返回 `200` 且无 `Content-Encoding`
4. **客户端升级验证**：老版本启动器点「检查更新」能收到新版本并校验 `runtime` 指纹；安装后标题栏显示发布标签（`0.3.2`），文件属性与清单为四段版本（`0.3.2.0`）
5. **官网更新日志**：主备两站 `/api/launcher/changelog`、`/changelog/`、首页最新发版卡片及 `/rss.xml` 均已回读确认新版本
6. **社区 QQ 群公告**：已通过 `..\tools\notify-qq-groups.cjs launcher-release` 批量推送至官网全部社区群，下载链接使用 `LauncherVI-Setup-latest.exe` 固定地址

---

## 11. 仓库维护：端口 EXE 发布到 Cloudflare R2

这一节管的是**端口仓库**（`TrustNo1/Darner`、`ReTerryDavis/ReVIctory`、`skuza-oss/vodka` 这些）的制品发布，
和启动器自己的发版（第 10 节）是两条线。凭据不写进仓库文件：Cloudflare API token 从
环境变量 `CLOUDFLARE_API_TOKEN`（或本机未入库凭据文件）取，SSH 复用本机既有配置。

### 11.1 数据在哪

| 东西 | 位置 |
|---|---|
| 线上索引与母版副本 | 见工作区私密维护文档（两份必须同时更新并回读） |
| 制品 | Cloudflare R2 桶 `launcher-assets`，公开域 `https://dl.ramirinko.top/<objectKey>` |
| 对象键 | `<RepoDir>/<版本>/<文件名>` |
| 站点重载 | 目录改动按 mtime 自动重读，不用重启服务 |
| 仓库里的 `data/launcher-catalog` | **旧快照，不能当线上真源** |

两份 `repos.json` 必须同时改，改完回读。

### 11.2 推包（不需要 S3 凭据，也不需要 wrangler）

```powershell
curl.exe -X PUT --upload-file <exe> `
  -H "Authorization: Bearer $env:CLOUDFLARE_API_TOKEN" `
  -H "Content-Type: application/octet-stream" `
  -H "Content-Disposition: attachment; filename=<文件名>" `
  -H "Cache-Control: public, max-age=31536000, immutable" `
  "https://api.cloudflare.com/client/v4/accounts/<ACCOUNT>/r2/buckets/launcher-assets/objects/<objectKey>"
```

- 返回的 `etag` 就是对象 MD5，和本地 `Get-FileHash -Algorithm MD5` 对上才算传好
- 这四个头会存成对象元数据，**传完改不了，只能重传**
- VPS 到 R2 的 S3 端点握手失败，别走 S3；从本机经 `7890` 代理传，实测 5 MB/s

### 11.3 契约字段

- 每个 `executable` 写 `storage: "r2"`、`objectKey`、`publicUrl`，`storagePath` 留着当回滚
- `launch.arguments` 必须和二进制真实子命令一致：victory 系是
  `run {gameDir}/game_scarlett_master.exe --execute`（**没有 `play`**），Darner 才有 `preload` / `play`
- 环境变量前缀先对二进制 `strings` 实测（`VICTORY_*` / `JAXE_*` / `LEONIDA_*`），不要猜
- **布尔开关别用 `type: "boolean"`**：Leonida 的读法是「值不等于 `0` 就算开」，`false` 也会被当成开。
  改用 `select` + 选项 `["1","0"]`
- `shaderCache.precompile.arguments` **不要写 `--jobs {jobs}`**：老启动器不会摘空占位符，
  会剩一个裸 `--jobs`，clap 直接 exit 2
- 想要管线预热：`launch.environment` 加 `<前缀>_PIPELINE_BOOK=1`，否则端口从不写
  `known-pipelines.bin`，预热永远空转
- 可选组件 `extras[].source` 让启动器代下（走它自己的代理 / 断点续传 / SHA-256），
  `command` 保留做兜底；`sizeBytes` 要填真实值，它是上限核对
- **可选 `launchProfile` 专项配置档契约**：仓库对象与版本对象均可声明可选字段 `launchProfile`，取值为内置配置档 ID 字符串（如 `"vodka"`、`"larp-d"`、`"revictory"`、`"mandy"`、`"vida"`、`"larp-upstream"`）、显式停用（`"none"` / `false`）或内联配置档 / `extends` 补丁对象；解析优先级为 `version.launchProfile` → `repo.launchProfile` → 安装目录本地 `launch-profile.json` / `version.json` → 内置 `launch-profiles.json` 自动匹配。未命中或停用时回落经典启动参数界面。详情见 `docs/distribution/catalog-schema.md`。

### 11.4 发布后必验

```powershell
# 期望 302 指向 dl.ramirinko.top
curl.exe -sS -o NUL -D - "https://console.vi.ramirinko.top/api/launcher/downloads/<assetId>"

# 期望 206
curl.exe -sS -r 0-65535 -o NUL "https://console.vi.ramirinko.top/api/launcher/downloads/<assetId>"
```

再整包下载一次，SHA-256 与目录登记值比对。

### 11.5 坑

- 另一个会话会用 `-contract` 后缀的备份重写 `repos.json`，刚写的字段会被抹掉；
  **改完立刻回读**，必要时重铺
- 图标只认 `https://vi.ramirinko.top/assets/repo-icons/<owner>.png`；给别的地址会回落到
  头像接口并 404
- 汉化只有带 `locales/` 的仓库能做（Darner）；victory 系（ReVIctory、VIda、Mandy、jaxe、foxhound）
  没有 i18n，界面文字只能等上游
---

## 12. 调试副本：只留一份，别再往 C 盘堆

自包含产物**一份就 ~0.56 GB**（自带 .NET + Windows App SDK）。过去每验证一次就在
`%LOCALAPPDATA%` 下新建一个 `LauncherVI-xxx` 副本，跑十几次就吃掉七八个 GB，
而且没人回收 —— 用户侧看到的就是「C 盘反复被填满」。

### 12.1 固定位置（一个副本 + 多个小数据目录）

```
%LOCALAPPDATA%\LauncherVI-devtools\app          唯一一份自包含 payload，用脚本或自包含 Debug 发布刷新
%LOCALAPPDATA%\LauncherVI-devtools\data-<名字>   每次测试一个，几百 KB
```

```powershell
# 构建后刷新那一份（或直接自包含 Debug 发布到 app 目录，确保同目录含 hostfxr.dll / WindowsAppRuntime）
pwsh -NoProfile -File tools\Update-DevCopy.ps1

# 跑一次验证：换数据目录即可，不要再复制 payload（无头/自动截图验收可加 LAUNCHER_VI_PROBE=1 并设 telemetry.consentState="declined"）
$env:LAUNCHER_VI_DATA         = "$env:LOCALAPPDATA\LauncherVI-devtools\data-test1"
$env:LAUNCHER_APPEARANCE_DIR  = "$env:LOCALAPPDATA\LauncherVI-devtools\data-test1"
Start-Process "$env:LOCALAPPDATA\LauncherVI-devtools\app\LauncherVI.exe"
```

> WinUI 3 界面自动化截图请使用 `PrintWindow(hWnd, hdc, 2)`（`PW_RENDERFULLCONTENT`），并通过 UI Automation 按进程 ID 匹配主窗口（宽度 > 500），避免误抓隐藏托盘窗口或触发 `CopyFromScreen` 句柄错误。

### 12.2 为什么副本必须在 C 盘

如果项目所在工作盘带有 Low 完整性标签，从那里直接启动的进程会是 Low IL，写不了
`%LOCALAPPDATA%`，会误报「安装位置受限 / 日志无法写入」。所以副本放 C 盘，
但**只需要一份**。

### 12.3 收尾

```powershell
pwsh -NoProfile -File tools\Clean-DevCopies.ps1 -DryRun   # 先看能省多少
pwsh -NoProfile -File tools\Clean-DevCopies.ps1            # 真删（不含正式 LauncherVI 与 devtools）
```

### 12.4 规矩

- **禁止**再写 `Copy-Item bin\... %LOCALAPPDATA%\LauncherVI-<随意名字>`；要跑就复用上面那份
- 每个 agent 用**自己的数据目录名**（`data-<agent>`），互不干扰
- 验证完把 `data-*` 删掉，`app` 留着
- 交付报告里如果 mention 了副本路径，必须是 `LauncherVI-devtools` 下那一份

---

## 13. 数据目录：能搬走，旧版缓存能清

启动器私有的一切（设置、日志、端口私有着色器缓存）都在**数据目录**里，默认
`%LOCALAPPDATA%\LauncherVI`。端口缓存的具体位置是
`<数据目录>\ports\<端口>\home\cache`（`LauncherPrecompile.PrivateCacheDir`），
部署目录（deployRoot）在别的盘也挡不住这一份落在 C 盘 —— 所以数据目录必须能搬。

### 13.1 搬的机制（只有指针文件）

```
%LOCALAPPDATA%\LauncherVI\data-root.txt     指向自定义数据目录的固定指针，永远留在默认目录
```

解析优先级（`LauncherPaths.ResolveDataDir`）：

```
LAUNCHER_VI_DATA 环境变量  >  data-root.txt  >  默认目录
```

- 界面入口：**设置 → 通用 →「数据目录」**（`SettingsPane.Storage.cs` → `LauncherPaths.SetDataDir`）
- **只写指针，默认不复制历史数据**；勾了「把现有数据复制过去」才整棵树复制（占用中的文件跳过并计数）
- **旧目录一律不删**，界面上明写「旧目录仍在 X，确认没问题后可自行删除」
- **重启才生效**：缓存、日志、设置文件路径都是启动时定的，中途切换只影响此后的写入
- 「恢复默认位置」= 删掉 `data-root.txt`（`LauncherPaths.RestoreDefaultDataDir`）
- 指针指向的目录**被手动删了**：回落到默认目录 + 一条 `[paths]` warning（不崩、不清指针，
  把目录建回来或重新选位置即可恢复）

保护（`LauncherPaths.SetDataDir`，全部拒绝并回一句人话）：

| 拒绝 | 原因 |
|---|---|
| 非绝对路径 / 盘符根 | 一眼看错就写进 `D:\` 的风险 |
| 安装目录（含子目录） | 更新会整个替换安装目录 |
| deployRoot / 游戏目录 / 仓库·着色器位置，及其上级 | 清缓存时容易连带伤到端口与存档 |
| 默认数据目录里面 / 当前数据目录里面 | 指针链与"搬到子目录"都会自指 |
| 建不出目录、写不进文件 | 当场试写一个文件再删，权限问题在选择那一刻暴露 |

### 13.2 旧版缓存：保留谁、清谁

P1-3 之前缓存按版本分：`<数据目录>\ports\<端口>\<版本>\home\cache`。
现在同端口所有版本共用 `<端口>\home\cache`，旧的那几份再也不会被读到，只剩占地方。

- 判定与保护**只在 `LauncherDataCleanup` 里**（`TryParseVersionCachePath` / `IsSafeToDelete`），
  别在各处再抄一遍：路径必须正好是 `<ports>\<端口>\<版本>\home\cache` 四级，
  新布局（没有版本那一段）、`<ports>` 之外的目录一律不算
- **保留**：`launcher-builds.json` 或 `settings.json` 的 `Installed` 里登记过的版本
  （`LauncherPrecompile.OldCacheKeepVersions`）+ 该端口下版本名最新的一份（有缓存的那几份里取最新）
- **可删**：其余版本的那份 `home\cache`。只删这一棵：端口本体、`home` 下的其它内容、配置、存档不碰
- 两个入口：
  - 设置 → 通用 →「旧版缓存」：先列将删路径与可省空间，确认后才删，结果写日志
  - 启动日志一句 `[cleanup] 发现可清理的旧版缓存 N 份 / X`（**只报不删**，后台线程量大小）
- 删除逐条写日志（路径 / MB / 保留原因），失败只 warn 不抛

### 13.3 文案

新键（`settingsDataDir*` / `settingsOldCache*`）要合进 `launcher-strings.json` 四语表再
`tools\Compress-Resources.ps1`；缺键时界面用 `SettingsPane.Storage.cs` 里 `StorageText(key, 兜底)`
的中文默认值，不会露出裸键名。

---

## 14. 创意工坊编写文档同步铁律（插件 / Mod / 主题包）

只要改动以下三个扩展系统中的任意一个，**必须同步更新官网编写文档 `../gta6-pc-port-dashboard/workshop-docs.html`**（路由 `/workshop/docs/`）以及四语词条（`assets/i18n-pages.js`）：

1. **插件系统**：`LauncherVI.PluginApi` 契约版本（`PluginContract.Version`）、`plugin.json` 字段、`PluginCapabilities` 权限名、插件安装目录或加载规则。
2. **Mod 系统**：工坊 Mod ZIP 结构、`workshop-installed.json` 台账与路径规则、`IModProvider` 注入契约。
3. **主题包系统**：`.vitheme` 归档结构、`theme.json` 字段、`themes.json` 索引规范、音效 action id 或体积上限。

---

## 15. 启动器崩溃回执闭环（维护前必查）

- Launcher VI 内置的崩溃与自更新回退上报链路会在脱敏后向官网 `POST https://vi.ramirinko.top/api/launcher/crash-report`（备用 `https://vix.ramirinko.top/api/launcher/crash-report`）提交匿名崩溃回执，由服务端按指纹去重并私密归档在运维侧待处理目录（不提供任何公开读取或删除接口）。
- 具备服务端维护权限的 Agent 在开始启动器开发或例行维护前，应优先巡检运维侧待处理崩溃回执（`open/`）；对应问题修复、完成最小范围验证并提交修复 PR 后，即可删除已由该 PR 明确解决的 `<fingerprint>.json` 回执文件（无需等待正式发版）；根因不确定或仍未解决的回执必须保留，并在运维侧 `HANDOFF.md` 追加结构化交接记录（日期、指纹、受影响版本、根因、修复提交、发布版本）。
- 严禁将原始崩溃回执、玩家本机用户名/路径、令牌、Cookie 或任何服务器私密坐标写入公开的 `GTAVI_LAUNCHER` 仓库。
