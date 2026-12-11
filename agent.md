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

## 6. 文案本地化

四条语言表都要加：`launcher-strings.json` 的 `zh-CN` / `en` / `ja` / `zh-Hant`，
键名风格跟随现有前缀（`settingsXxx` / `appearanceXxx` / `repositoryXxx` / `consoleXxx`）。

改完**必须重压内嵌资源**，否则界面显示的是原始键名：

```powershell
pwsh -NoProfile -File tools/Compress-Resources.ps1 -Root "."
```

`Resources/compiled/*.gz` 是内嵌资源，是要提交的（不是构建产物）。

---

## 7. 提交前自检

```
dotnet restore LauncherVI.csproj --runtime win-x64
dotnet build LauncherVI.csproj -c Debug            # 0 error；记录并区分环境警告
dotnet run --project tests/repository-builds/RepositoryBuildChecks.csproj -c Debug
dotnet run --project tests/adapter-contract/AdapterContractChecks.csproj -c Debug
pwsh -NoProfile -File tools/Compress-Resources.ps1 -Root "."
```

构建被正在运行的启动器锁住时，不要为了验证去杀掉用户正在看的预览窗口。使用项目盘临时输出目录，避免污染 `bin`：

```powershell
$env:DOTNET_ROOT = "G:\DeepSeek DSH\.tools\dotnet"
$env:NUGET_PACKAGES = "G:\DeepSeek DSH\.nuget-packages"
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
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
pwsh -NoProfile -File tools\build-installer.ps1 -Version 0.2.3.0
pwsh -NoProfile -File tools\publish-update.ps1 -Version 0.2.3.0 -Channel alpha -Proxy http://127.0.0.1:7890
pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action release -Version 0.2.3.0 -Label 0.2.3 -ChangelogFile <说明.md>
```

GitHub / gtahub 的 release 标签用**发布标签**：`v0.2.3`（不带后缀）。
---

## 9. 运行时依赖：绝不允许更改运行时（铁律）

自更新 zip **不带运行时**，老用户升级时会拿 `manifest.json` 里的 `runtime` 指纹（`net=...;winui=...;sdk=...`）与本机已装运行时逐字比对。**只要运行时指纹变动（哪怕只是 .NET 8 的小补丁号从 `8.0.31` 漂移到 `8.0.33`），热更新就会被挡下，强迫所有老用户重新下载完整安装包。**

因此（铁律）：

- **禁止更换或升级运行时**：不仅不能升大版本（保持 `net8.0-windows10.0.22621.0`），**连 .NET 8 补丁号也不允许变动**。当前线上基准指纹为：
  `net=8.0.3126.42015;winui=3.1.8.2503;sdk=10.0.22621.55`（对应 `.NET 8.0.31` / SDK `G:\DeepSeek DSH\.tools\dotnet\sdk\8.0.425`）。
- **构建/出包必须钉死使用 `G:\DeepSeek DSH\.tools\dotnet`（SDK `8.0.425`）**：禁止顺手切到机器上其他更新的 SDK（如 `G:\PROJ_REPO\toolchain\dotnet\sdk\8.0.427` 会隐式把自包含运行时升成 `8.0.33`，导致 `net=` 指纹变化、老用户无法热更新）。测试工程也不许写 `net9.0`（`Updates/test/UpdateChecks.csproj` 已对齐回 8.0）。
- **发版前必核 `runtime` 指纹**：跑完 `tools\build-installer.ps1` 后，必须核对输出的 `运行时指纹` 与上一版线上 `manifest.json` 的 `runtime` 完全一致；不一致立刻停发并排查 SDK/包版本，绝不允许带漂移指纹推送到 R2 / GitHub / gtahub。
- **Windows App SDK 版本按需不动**：`Microsoft.WindowsAppSDK` 现在钉在 `1.8.260710003`，
  它要求的运行库下限是 `8000.921.1539.0` —— 这是官方 `aka.ms/.../latest` 真正能装到的版本。
  往上跳会让「安装器补齐运行时」补不上，出现装完还弹「缺运行时」
- 真要动，必须先经用户明确批准，并确认：**官方安装包能装到对应版本**、`bootstrap/Prereq` 的下限跟着改、老用户有明确的升级告知。

同理，`bootstrap/Prereq` 里的运行时下载地址也别随便换：优先直链，
`aka.ms/.../latest` 只作兜底（它曾经长期指向旧包，装出来的 DDLM 版本不够）。
---

## 10. 发版流程（推包）

五个环节要同时完成：**R2（更新源）、GitHub、gtahub、官网更新日志（`vi.ramirinko.top/changelog/`）、社区 QQ 群批量更新公告**。少一处就会出现“有的用户收得到更新、有的收不到，官网与客户端版本日志不同步，或群友不知道已发新版”。

### 10.1 改版本号

按第 8 节：标签 `0.2.2-alpha.1` ⇔ 四段 `0.2.2.1`。三个文件一起改：

```
LauncherVI.csproj                           Version / AssemblyVersion / FileVersion / InformationalVersion
bootstrap/Prereq/LauncherVI.Prereq.csproj   Version
```

发版前先确认工作树只包含本轮已审阅的代码、资源和文档，远端 `origin/main` 已 fetch 并与本地提交关系明确。不要把 `.preview/`、`.tmp/`、`tools/secrets/`、运行日志或用户数据提交进仓库。

### 10.2 出包

```powershell
# 必须先杀进程，否则 bin 被锁（MSB3027）
Get-Process LauncherVI -ErrorAction SilentlyContinue | Stop-Process -Force

# build-installer 里调用的是 `dotnet`，不设 DOTNET_ROOT/PATH 会找不到 SDK
$env:DOTNET_ROOT="G:\DeepSeek DSH\.tools\dotnet"
$env:NUGET_PACKAGES="G:\DeepSeek DSH\.nuget-packages"
$env:PATH="$env:DOTNET_ROOT;$env:PATH"

pwsh -NoProfile -File tools\build-installer.ps1 -Version 0.2.3.0
```

产物（`.preview\publish\` 下）：

```
setup\LauncherVI-Setup-0.2.2.1.exe
feed\LauncherVI-0.2.2.1.zip          更新包，根目录必须是 LauncherVI.exe
feed\manifest.json                   已签名清单
```

当前 `build-installer.ps1` 生成自包含安装包，安装包带 .NET/Windows App SDK 运行时。自更新 zip 按 `LauncherPayload.ps1` 分类，只带启动器自有文件，运行时留在安装目录。不要根据旧版 release 的体积或“全量更新包”描述手工改包内容，先以脚本的闸门和 zip 条目检查为准。

### 10.3 发到 R2（更新源）

```powershell
pwsh -NoProfile -File tools\publish-update.ps1 -Version 0.2.3.0 -Channel alpha -Proxy http://127.0.0.1:7890
```

它会：

1. 传 `launcher/packages/LauncherVI-0.2.2.1.zip` + 两个清单
2. 传 `launcher/setup/LauncherVI-Setup-0.2.2.1.exe`，**并且**写一份固定链接 `LauncherVI-Setup-latest.exe`
3. **清掉旧版本**：`packages/` 只留当前 zip，`setup/` 只留当前 exe 与 latest
4. 校验公网可读 + 包长度

发完确认 `manifest.json` 里的 `sha256` 与本地 zip 一致（脚本会打印，别跳过）。
如需在 R2 验证通过后直接顺带批量推送官网全部社区 QQ 群公告，可加 `-NotifyGroups`（兼容别名 `-NotifyGroup8`；建议先加 `-NotifyDryRun` 预览群表与正文）；若按标准顺序等 GitHub / gtahub / 官网更新日志全部就绪后再群发公告，按第 10.7 节执行。

### 10.4 GitHub release

**标签用发布标签，附件名用四段版本** —— 更新助手的包名正则是四段，附件名不能带 `-alpha`：

```powershell
gh release create "v0.2.2-alpha.1" `
  --title "Launcher VI 0.2.2-alpha.1" `
  --notes-file .preview\release-notes-0.2.2.1.md `
  --prerelease --target main `
  .preview\publish\setup\LauncherVI-Setup-0.2.2.1.exe `
  .preview\publish\feed\LauncherVI-0.2.2.1.zip `
  .preview\publish\feed\manifest.json
```

GitHub 最新的 `v0.2.1-alpha.5` release 已核对，实际约定是：目标为 `main`，标记为 Pre-release，标签使用 `v0.2.1-alpha.5`，附件使用四段文件版本 `LauncherVI-0.2.1.5.zip`、`LauncherVI-Setup-0.2.1.5.exe` 和 `manifest.json`。附件中不放带 `-alpha` 的文件名。发布说明开头同时写发布标签和清单/文件版本，并分为“新增”“修复”“更新说明”“累积内容”等小节。新版本照此结构生成说明，不能把 GitHub 标签直接当作 `-Version` 参数。

### 10.5 gtahub

先 mirror（把 main 与 tag 推过去），再建 release：

```powershell
pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action verify -Proxy http://127.0.0.1:7890
pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action mirror -Proxy http://127.0.0.1:7890
pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action release -Version 0.2.2.1 -Label 0.2.2-alpha.1 `
     -Prerelease -ChangelogFile .preview\release-notes-0.2.2.1.md -Proxy http://127.0.0.1:7890
```

`-Version` 管包名，`-Label` 管 tag 与标题。Forgejo 端若已有同名 release，默认不重建，需明确加 `-Update` 才更新文案或预发布标记。`-Action verify` 是只读前置检查。mirror 前先 `git fetch --tags`，再确认远端 main 和 tag 的提交关系。

### 10.6 官网更新日志同步（`vi.ramirinko.top/changelog/`，由 Agent 自动完成）

R2、GitHub Release 与 gtahub Release 发完后，**由 Agent 直接同步发布官网新版本更新日志**（无需用户手动去后台填写），让首页最新发版卡片、`/changelog/` 页面和 `/rss.xml` 保持一致：

1. 在网站源码目录 `gta6-pc-port-dashboard/` 更新 `api/_launcher-changelog-seed.js`（及 `api/launcher-changelog.json`），在 `releases` 顶部新增本版本的四语（`zh-CN` / `zh-TW` / `en` / `ja`）更新日志条目，并同步更新 `index.html` 的默认版本占位；
2. 运行 `node --check api/_launcher-changelog-seed.js && node --test test/launcher-changelog.test.js` 验证格式与 RSS 输出；
3. 若线上运行目录已存在覆盖文件，则优先通过控制台接口 `GET/PUT /api/admin/launcher/changelog`（带 `If-Match` 乐观锁）或 `POST /api/admin/launcher/changelog/import-github` 更新；否则直接用 `.preview/release-kit/` 打包 `api/_launcher-changelog-seed.js` 与 `index.html` 发布到 `vi`（main）与 `vix`（mirror），并同步推送至官网私密仓库 `YunxiRamito/LauncherVI-Web`；
4. 线上读回 `https://vi.ramirinko.top/api/launcher/changelog`、`https://vi.ramirinko.top/changelog/` 与 `https://vi.ramirinko.top/rss.xml` 确认新版本已生效。

### 10.7 推送社区 QQ 群批量更新公告（发版收尾必做）

R2、GitHub Release、gtahub Release 与官网更新日志全部读回确认后，使用工作区统一通知脚本实时拉取官网 `/api/content` 全部社区 QQ 群列表（主站不可达时自动回退镜像站），并与机器人已加入群列表求交集后节流批量推送更新公告：

```powershell
# 1) 先只读预览拉取到的官网群表、入群状态与公告正文（绝不发测试消息到群）
node ..\tools\notify-qq-groups.cjs launcher-release `
  --version 0.2.6.5 --label v0.2.6.5 `
  --notes-file ..\.preview\release-notes-0.2.6.5.md `
  --github-url "https://github.com/YunxiRamito/LauncherVI/releases/tag/v0.2.6.5" `
  --gtahub-url "https://git.gtahub.st/KitamaruRamito/LauncherVI/releases/tag/v0.2.6.5" `
  --dry-run

# 2) 确认群表与文案无误后去掉 --dry-run 正式批量推送（默认群间间隔 1800ms）
node ..\tools\notify-qq-groups.cjs launcher-release `
  --version 0.2.6.5 --label v0.2.6.5 `
  --notes-file ..\.preview\release-notes-0.2.6.5.md `
  --github-url "https://github.com/YunxiRamito/LauncherVI/releases/tag/v0.2.6.5" `
  --gtahub-url "https://git.gtahub.st/KitamaruRamito/LauncherVI/releases/tag/v0.2.6.5"
```

规则：
- 完整安装包链接默认使用固定地址 `https://dl.ramirinko.top/launcher/setup/LauncherVI-Setup-latest.exe`，**不要传带版本号的安装包 URL**。
- 默认动态发送至官网公布的全部社区群，未加入的群自动记为 `skipped_not_joined` 不中断整批；如需限定范围或对个别失败群补发，可传 `--groups <id1,id2>` 或 `--exclude-groups <id>`。
- 若需跳过独立命令，也可在 `tools\publish-update.ps1` 加 `-NotifyGroups`（兼容别名 `-NotifyGroup8`，配合 `-NotesFile`、`-NotifyGitHubUrl`、`-NotifyGroupIds`、`-NotifyDelayMs` 等参数；预览用 `-NotifyDryRun`）；脚本以 `--soft-fail` 调用，群通知偶发异常不会影响已完成的 R2 推包。
- 若某版本因运行时变化不能热更新，传 `--hot-update no`（或在 `publish-update.ps1` 加 `-NoHotUpdate`）。
- 凭据与连接配置全部由本机未入库配置文件 / 环境变量提供，禁止往脚本、发布说明或公告里写令牌、密码或私有主机信息。

### 10.8 踩过的坑

| 现象 | 原因 / 处理 |
|---|---|
| `MSB3027 文件被 LauncherVI(N) 锁定` | 启动器还开着，先杀进程再构建 |
| `sdk-not-found` / `NETSDK1045` | 没设 `DOTNET_ROOT` 与 `PATH`，脚本里调的是裸 `dotnet` |
| gtahub 返回 **HTTP 503 Maintenance** | 站点维护，不是我们的问题；过一会儿重试，GitHub 那边不受影响 |
| drift：R2 与 GitHub 附件字节不同 | 重新 build 会让 zip 字节变化。以本次最终构建产物为准，重新上传所有渠道，并用 SHA-256 校验；不要让 GitHub release、R2 和 gtahub 指向不同构建 |
| `launcher-strings.json.gz` 冲突 | 二进制资源不手工合并，跑 `tools\Compress-Resources.ps1 -Root "."` 重新生成 |
| `.preview\publish\setup` 里的安装包忽然没了 | 有脚本/清理把它当临时文件删了。出包后立刻发版，别隔太久 |

### 10.9 发版后自检

1. R2：`manifest.json` 的 payload `version` / `sha256` / `sizeBytes` 与本地 zip 一致，固定安装包链接可读，旧包清理结果符合脚本输出
2. 老版本启动器点「检查更新」能收到（清单版本大于本机 `FileVersion`），并能区分安装包与自更新 zip 的 runtime 指纹
3. 安装后版本角标显示发布标签（`0.2.5`），文件属性和清单使用四段版本 `0.2.5.0`
4. GitHub 与 gtahub 的 release 均指向 `main` 对应提交，附件齐全且 SHA-256 与本地最终产物一致（exe / zip / manifest）
5. GitHub release 正文包含标签与文件版本，更新说明、修复和累积内容与实际改动一致
6. 官网 `vi.ramirinko.top/changelog/`、首页最新发版卡片及 `/rss.xml` 已同步发布对应版本更新日志
7. 已通过 `..\tools\notify-qq-groups.cjs launcher-release`（或 `publish-update.ps1 -NotifyGroups`）动态拉取官网社区 QQ 群并批量发送更新公告，且下载链接使用 `LauncherVI-Setup-latest.exe` 固定地址，不是带版本号的那条
---

## 11. 仓库维护：端口 EXE 发布到 Cloudflare R2

这一节管的是**端口仓库**（`TrustNo1/Darner`、`ReTerryDavis/ReVIctory` 这些）的制品发布，
和启动器自己的发版（第 10 节）是两条线。凭据不写进仓库文件：Cloudflare API token 从
环境变量 `CLOUDFLARE_API_TOKEN` 取（本机在 `token.txt`），SSH 用
`.server-access/port-tracker-vps-ed25519`。

### 11.1 数据在哪

| 东西 | 位置 |
|---|---|
| 线上索引 | `/srv/launcher-api/repos.json` |
| 母版副本 | `/root/GTAVI WEB/launcher_repo/repos.json` |
| 制品 | Cloudflare R2 桶 `launcher-assets`，公开域 `https://dl.ramirinko.top/<objectKey>` |
| 对象键 | `<RepoDir>/<版本>/<文件名>` |
| 站点 | `/opt/port-tracker/current`（`port-tracker.service`），`current` 是 `releases/` 里的软链；**目录改动按 mtime 自动重读，不用重启** |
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
%LOCALAPPDATA%\LauncherVI-devtools\app          唯一一份 payload，用脚本刷新
%LOCALAPPDATA%\LauncherVI-devtools\data-<名字>   每次测试一个，几百 KB
```

```powershell
# 构建后刷新那一份（增量，只补变化的文件）
pwsh -NoProfile -File tools\Update-DevCopy.ps1

# 跑一次验证：换数据目录即可，不要再复制 payload
$env:LAUNCHER_VI_DATA         = "$env:LOCALAPPDATA\LauncherVI-devtools\data-test1"
$env:LAUNCHER_APPEARANCE_DIR  = "$env:LOCALAPPDATA\LauncherVI-devtools\data-test1"
Start-Process "$env:LOCALAPPDATA\LauncherVI-devtools\app\LauncherVI.exe"
```

### 12.2 为什么副本必须在 C 盘

`G:\DeepSeek DSH` 带 Low 完整性标签：从那里启动的进程是 Low IL，写不了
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
