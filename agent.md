# agent.md · 界面控件开发约定

> 开始修改前先读 [开发总规范](docs/development/README.md) 和 [贡献指南](CONTRIBUTING.md)。界面设计与验收见 [WinUI 设计](docs/development/design.md)，下文第 1–6 节可查现有控件用法。第 7–15 节列出兼容和维护边界。代码示例以目标分支为准。

新增控件时，先用下面的现象检查是否漏接现有界面机制。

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

## 6. 本地化与启动配置

四语键和占位符按 [WinUI 设计](docs/development/design.md) 核对。端口专项配置以 [launch-profiles.json](launch-profiles.json) 和 [LauncherPortProfiles](src/Engine/LauncherPortProfiles.cs) 为准，避免在页面里再维护一份仓库名单。检查内置配置、旧缓存、云端显式条目及离线回退。修改选项时同步检查默认值、依赖、环境变量映射和已有用户选择。

修改 JSON 后按照[资源检查](docs/development/verification.md#界面和资源)重新生成内嵌文件。新增控件种类或执行逻辑需要客户端支持，单独更新目录数据不能替代代码变更。

**设置项搜索**

- 增删设置时同步检查搜索入口和定位。常规 XAML 用同名前缀的 `FooLabel`、`FooTitle` 或 `FooHeading` 和 `FooToggle` 等控件，说明用 `FooHint` 或 `FooDescription`。不规则命名可以通过 `AutomationProperties.SetLabeledBy` 关联。搜索直接复用本地化后的标签和固定选项。
- 新页面在 `SettingsPane.Search.cs` 的 `BuildSettingIndex` 接入内容根。动态行和折叠分组复用页面定义及稳定键，参考 `IndexNotificationSettings` 和 `IndexLaunchSettings`。移除项目时一起删除专用映射。索引不采集用户填写的值、路径、密钥或通知正文。
- `dotnet run --project tests/settings-search/SettingsSearchChecks.csproj` 可在后台检查四语检索、动态增删和控件标签覆盖。

## 7. 提交与合并

从目标分支新建独立分支，日常代码、文档和资源改动走 PR。先读[贡献指南](CONTRIBUTING.md)，按[验证方法](docs/development/verification.md)记录真实执行结果。纯文档改动检查链接、命令和公开范围，静态审查不改业务代码。

## 8. 版本号

普通功能和修复只更新 [CHANGELOG 未发布记录](CHANGELOG.md#未发布)。发布时核对[主项目](LauncherVI.csproj)、[引导程序](bootstrap/Prereq/LauncherVI.Prereq.csproj)、发布标签、清单与产物名。当前主项目使用四段版本号，历史版本的解析和排序以 [UpdateVersion](Updates/UpdateVersion.cs) 为准，不用字符串排序。

## 9. 运行时兼容

维护现有发布线时锁定 .NET SDK 8.0.425。构建前检查 `dotnet --version`。不得顺带修改目标框架、Windows App SDK、运行时补丁版本或自包含发布参数。自更新包依赖已安装的运行时，发布前要核对运行时指纹。发现变化应停止发布并查明原因，不能通过跳过校验解决。普通 CI 构建通过不能证明发布包可热更新。

## 10. 发布边界

发布属于单独的维护任务。代码合并不会自动授权签名、上传、部署、替换更新源或发送公告。发布负责人按维护流程核对版本、四语说明、签名、包大小与摘要、更新源读回和回滚基线。安装包、增量更新和回退能力分别验收。参见[更新模块](Updates/README.md)。

## 11. 端口与仓库

以[端口版本与启动契约](docs/repository-launch-contracts.md)和[分发文档](docs/distribution/README.md)为准。核对构建选择、最低启动器版本、工作目录、参数和依赖。未知契约不能静默套用旧模板。测试使用合成目录和无副作用的替身。

## 12. 调试副本

在项目盘使用隔离目录，用 `LAUNCHER_VI_DATA` 指向专用测试数据。不得把真实存档、日常配置或登录数据当成可清理的测试样本。不要终止不属于本任务的进程。结束后只清理本任务创建且已释放的临时资源。

## 13. 数据目录

[目录与存储](src/Settings/GameDirectoryPane.Storage.cs)负责展示和收集选择，路径解析及迁移检查见 [LauncherPaths](src/Engine/LauncherPaths.cs)。区分数据目录、游戏目录、部署根和每个端口的缓存。用户指定目标时检查绝对路径、根目录、重解析点、目录嵌套和受保护位置。先验证复制结果再切换位置，保留旧数据和失败恢复信息。清理前显示实际范围。

## 14. 扩展兼容

调整插件、Mod 菜单、配置方案或主题包格式时，更新相应[扩展开发文档和示例](docs/README.md#扩展开发)。PR 中列出新旧版本的行为与不兼容项。

## 15. 故障跟踪

按[故障分类](docs/launch-failure-reports.md)区分部署、启动、界面和游戏进程异常。公开 Issue 只使用脱敏复现信息。故障记录的访问和归档由维护者另行处理。仅提交 PR 或改进诊断提示时，不能将原故障标为已修复。
