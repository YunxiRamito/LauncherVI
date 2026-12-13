---
name: launcher-vi-workshop
description: Author, test, and package Launcher VI extensions — plugins (LauncherVI.PluginApi v8 with frozen v6/v7 compat), game Mods (ZIP & IModProvider), and .vitheme theme packs — plus ramirinkovi:// deep links and LauncherVI-devtools single-copy debugging.
---

# Launcher VI 创意工坊扩展开发指南（插件 / Mod / 主题包）

本技能随 `LauncherVI.exe` 一并安装在启动器目录的 `.agents/skills/` 下，涵盖 **启动器插件（`LauncherVI.PluginApi` v8）**、**游戏 Mod（ZIP 与 `IModProvider`）**、**`.vitheme` 主题包**、**`ramirinkovi://` 深度链接** 以及 **本地单副本调试规范**。

官网在线文档与投稿入口：`https://vi.ramirinko.top/workshop/docs/` 与 `https://vi.ramirinko.top/workshop/`。

---

## 1. 三类扩展选型速览

| 扩展类型 | 载体格式 | 放置/安装位置 | 适用场景 |
| --- | --- | --- | --- |
| **启动器插件** | 目录含 `plugin.json`（可选 .NET 8 DLL） | `<DataDir>/plugins/<plugin-id>/`（用户安装，热更新不覆盖）；内置插件位于 `<安装目录>/plugins/` | 主页小组件、命令栏扩展、浮层覆盖（Overlay）、主题调色、联机/弹幕集成、带逻辑的游戏 Mod 注入器 |
| **声明式纯 JSON 插件** | 目录仅含 `plugin.json`（无 DLL） | `<DataDir>/plugins/<plugin-id>/` | 仅展示启动器只读数据（`{token}` 绑定）的小组件，零编译拖入即用 |
| **游戏 Mod** | ZIP 压缩包 或 实现 `IModProvider` 的插件 | 创意工坊下载导入或插件挂载 | 注入命令行参数、环境变量，或在游戏目录内投放/替换文件（支持 `.pre-mod` 无损备份还原） |
| **主题包** | `.vitheme`（严格校验的 ZIP 容器，根含 `theme.json`） | `%LOCALAPPDATA%\Ramirinko\LauncherVI\Themes`（或 `LAUNCHER_THEME_DIR`） | 启动器开场视频/帧动画、游戏启动过渡音乐、UI 按钮音效、弹幕主题强调色 |

---

## 2. 启动器插件开发（`LauncherVI.PluginApi` v8）

### 2.1 契约版本与前后兼容规则（`PluginContract`）
- 当前宿主契约版本：`PluginContract.Version = 8`（仅引用 `LauncherVI.PluginApi.dll`，**禁止**直接引用 `LauncherVI.exe` / `LauncherVI.dll`）。
- **核心推荐接口 `IPluginHostV8`**（仅 6 个稳定成员，供长期演化）：
  - `Manifest`（已校验的 `PluginManifest`）
  - `Log`（`IPluginLog`，归类写入启动器日志）
  - `Launcher`（`ILauncherInfo` 只读快照：版本、语言、仓库计数、进度里程碑、存档槽位、活动任务、硬件负载采样）
  - `Services`（`IPluginServices` 强类型服务容器：`TryGet<T>()` / `Get<T>()` / `Has<T>()`）
  - `HasCapability(string capability)`
  - `RequestRefresh()`（通知宿主合并重绘组件，支持高频调用）
- **向后兼容承诺**：旧的 `IPluginHost`（v6/v7 形态）在 v8 中**冻结保留、不删除任何成员**（v9 前不删），老插件零改动即可继续加载；新插件可在 `ILauncherPlugin.Initialize(IPluginHost host)` 中直接调用 `host.Services.Get<IPluginHostV8>()` 或统一通过 `host.Services.TryGet<T>()` 获取服务。
- **清单版本号必填**：
  - `contractVersion`：编译所针对的契约版本（新插件填 `8`；省略或 `0` 虽兼容加载但会记告警，且无法防护未来不兼容）。
  - `minimumContractVersion`：插件依赖的最低契约版本（例如用到 `Services` 填 `7`，用到 `IPluginHostV8` 填 `8`），避免在旧启动器上加载后才抛出 `MissingMethodException`。

### 2.2 `plugin.json` 清单规范

```json
{
  "id": "com.example.myplugin",
  "name": "My Plugin",
  "version": "1.0.0",
  "author": "YourName",
  "description": "One-line summary safe to display as-is.",
  "entryAssembly": "MyPlugin.dll",
  "entryType": "MyPlugin.PluginEntry",
  "contractVersion": 8,
  "minimumContractVersion": 8,
  "defaultEnabled": true,
  "overlay": false,
  "capabilities": [
    "storage.write",
    "net:https://api.example.com"
  ],
  "mods": [],
  "widgets": [],
  "settings": {
    "title": "Settings",
    "titles": { "zh-CN": "插件设置", "zh-Hant": "外掛設定", "en": "Settings", "ja": "設定" },
    "fields": [
      {
        "key": "refreshSec",
        "type": "number",
        "default": 5,
        "min": 1,
        "max": 60,
        "step": 1,
        "label": "Refresh interval (s)",
        "labels": { "zh-CN": "刷新间隔（秒）", "zh-Hant": "重新整理間隔（秒）", "en": "Refresh interval (s)", "ja": "更新間隔（秒）" }
      }
    ]
  }
}
```

- **声明式插件**：将 `entryAssembly` 与 `entryType` 同时留空，并在 `widgets` 中声明至少一个 `DeclarativeWidget`（只填一半会被 `PluginManifest.IsLoadable` 拒绝）。
- **默认开关礼仪**：若插件会主动联网或绘制全窗口浮层（`overlay: true`），建议设置 `"defaultEnabled": false`，由玩家在「设置 → 插件」显式开启。
- **声明式配置表单（`settings`）**：支持 `bool`、`enum`（须含非空 `options`）、`number`（支持 `min`/`max`/`step`）、`string` 四种类型；键值统一以 `string → string` 写入插件自己的 `settings.json`。实现 `IPluginSettingsObserver.OnSettingsChanged()` 可在玩家修改设置后即时热生效（在 UI 线程触发，务必短小且不抛异常）。

### 2.3 能力权限矩阵（`PluginCapabilities`）
未在清单 `capabilities` 中声明的能力一律拒绝；以下 3 项改变宿主行为的能力还会受「设置 → 插件」中的玩家总开关二次门控。能力被拒时，`Services.TryGet<T>()` 返回 `null`，插件应优雅降级而非报错崩溃。

| 能力标识 | 用途 | 需声明？ | 玩家总开关 |
| --- | --- | --- | --- |
| `theme.read` | 读取当前主题色板与外观快照 | 免费授予 | 无 |
| `window.notify` | 弹出启动器原生通知窗（`ShowNotice`） | 免费授予 | 无 |
| `theme.override` | 覆盖色板画刷（禁把 `SurfaceBrush` 设全透明）或安装 `.vitheme` | 是 | 「允许插件改主题」 |
| `mods.launch` | 通过 `IModProvider` 向游戏启动注入参数、环境变量或文件 | 是 | 「允许插件挂载 Mod」 |
| `storage.write` | 读写插件私有隔离目录（`IStorageService`） | 是 | 「允许插件写自己的数据目录」 |
| `net:<origin>` | 外联访问指定来源（如 `net:https://vi.ramirinko.top`） | 是 | 走 `IHttpAccess` 自动遵守玩家代理/镜像配置 |

### 2.4 常用宿主服务与扩展接口
- **可按类型从 `host.Services.TryGet<T>()` 获取的服务**：
  - `IHttpAccess`：遵循玩家「连接」代理设置的 HTTP 客户端（禁止绕过自建裸 `HttpClient`）。
  - `IThemeService`：读取 `ThemeSnapshot`、监听 `Changed`、列出/切换/安装/卸载主题包、覆盖单个画刷。
  - `IStorageService`：路径受限在插件目录内（自动拦截 `..`、绝对路径与盘符），卸载插件时数据随目录一并清除。
  - `IHostWindowState`、`IPluginAccount`（检查 `SignedIn`，匿名时平滑降级）、`ISystemService`（共享硬件负载采样器）、`ILauncherEvents`（`LanguageChanged` / `RepositoryChanged`）、`IRankBadgeService`（直接索取带金属薄膜动效的官方身份徽章，勿自绘）、`IFilePickerService`、`IPluginBus`（插件间进程内消息总线）。
- **可选能力接口**（由插件入口类按需实现）：
  - `IWidgetProvider`（动态组件）、`ICommandProvider`（工具栏命令）、`IOverlaySurfaceProvider`（浮层，须配合清单 `overlay: true`）、`IModProvider`（Mod 注入）、`ILaunchObserver`（监听 `OnGameLaunching` / `OnGameStarted` / `OnGameExited`）、`IPluginSettingsObserver`（配置热更新）。

---

## 3. 游戏 Mod 规范（ZIP 与 `IModProvider`）

### 3.1 `IModProvider` 契约与依赖/冲突校验（`Mods.cs` / `LauncherModMerge.cs`）
- `GetMods()` 在加载时调用，声明该插件提供的 `ModDefinition` 列表（含 `Id`、`Name`、`Version`、`Description`、`RepositoryId`、`EnabledByDefault`、`DependsOn`、`ConflictsWith`），同时需在 `plugin.json` 的 `mods` 同步声明以便禁用状态下也能展示。
- `Contribute(ModLaunchContext context)` 在每次游戏启动前于 **UI 线程** 调用，必须快速返回（文件准备请提前缓存），返回的 `ModContribution` 包含：
  - `ActiveMods`：**必填**（声明本次真正激活的 `ModDefinition.Id` 列表，供宿主执行依赖与冲突图校验）。
  - `Arguments`：追加至游戏命令行 argv。
  - `Environment`：附加至游戏子进程环境变量。
  - `Files`：文件操作列表（`ModFileAction`）。
  - `Notes`：写入启动日志供玩家查看。
- **整份拒绝原则**：若 `ActiveMods` 包含未登记 id、缺少 `DependsOn` 依赖或触发 `ConflictsWith` 冲突，宿主将拒绝该插件的整份贡献并写入可读提示，绝不应用一半。
- **参数冲突可见性**：不同插件对同一开关（`--flag` / `-f` / `--flag=val`）给出不同值时，宿主不会擅自重排或删除 argv，而是将冲突写入启动备注供玩家与排障人员辨识。

### 3.2 文件安全围栏与 `.pre-mod` 无损备份还原（`LauncherModFiles.cs`）
所有 `ModFileAction` 必须遵守严格围栏：
1. `RelativeTarget` 必须为相对路径且严格落在 `GameDirectory` 内部；拒绝任何 `..` 逃逸与符号链接 / Reparse Point。
2. `ModFileActionKind.Copy` 的 `SourcePath` 必须位于该插件自身目录或其私有数据目录内，拒绝复制宿主机任意路径文件。
3. **自动备份与卸载还原**：
   - `Copy` 首次覆盖游戏目录内已有文件时，自动把原件备份为 `<target>.pre-mod`；再次覆盖时保持原备份不动。
   - 卸载或禁用 Mod 时，通过 `ModFileActionKind.Restore` 自动把 `<target>.pre-mod` 还原并删除备份（无备份时明确返回错误而非静默成功）。
   - 其他动作：`EnsureDirectory`、`TouchDirectory`、`Delete`（拒绝删除符号链接）。

### 3.3 纯文件 ZIP Mod 打包与投稿要点
- 明确标注兼容的移植仓库（`targetRepos`，如 `skuza-oss/vodka`、`gamingwithhomie/larp`、`Decbuan/Larp-D`、`cgz12345/larp-nomesh-patch` 等），避免玩家误装到不兼容端口触发 `0xC0000005`。
- 若覆盖端口原生配置文件或 DLL，务必提供清晰卸载还原步骤或利用 `.pre-mod` 机制。

---

## 4. `.vitheme` 主题包规范（`LauncherThemePackStore.cs` / `themes.md`）

### 4.1 归档与校验红线
- `.vitheme` 本质为标准 ZIP 归档，大小上限 **256 MB**，根目录必须包含 `theme.json`。
- **零冗余文件原则**：归档内**每一个文件都必须在 `theme.json` 中被明确引用**（未引用的杂文件会被 `LauncherThemePackStore` 整包拒收；需要保留的惰性附带素材可声明在 `optionalFiles` 中）。
- **不可原地覆盖同 ID**：已安装相同 `id` 时拒绝直接覆盖；更新版本需变更目录 `version`（客户端先校验下载新包 SHA-256，再卸载旧包并安装新包）。

### 4.2 `theme.json` 核心字段

```json
{
  "schemaVersion": 1,
  "id": "vi-custom-neon",
  "displayName": "Vice Neon",
  "gameVariant": "vi",
  "danmakuColorId": "mint",
  "danmakuAccent": "#FF5C9D",
  "frameDurationMilliseconds": 42,
  "loadingTextLayout": "bottom-left",
  "launcherIntroVideo": "intro/opening.mp4",
  "gameLaunchAudioTracks": ["audio/launch-01.ogg"],
  "gameLaunchIntroFrames": ["frames/intro-001.webp"],
  "gameLaunchLoopFrames": ["frames/loop-001.webp"],
  "buttonSounds": [
    { "profileId": "vi", "profileLabel": "GTA VI", "id": "selected", "label": "Confirm", "file": "sfx/click.wav" },
    { "profileId": "vi", "profileLabel": "GTA VI", "id": "select",   "label": "Focus",   "file": "sfx/select.wav" },
    { "profileId": "vi", "profileLabel": "GTA VI", "id": "progress", "label": "Slider",  "file": "sfx/drag.wav" },
    { "profileId": "vi", "profileLabel": "GTA VI", "id": "back",     "label": "Back",    "file": "sfx/back.wav" },
    { "profileId": "vi", "profileLabel": "GTA VI", "id": "toggle",   "label": "Toggle",  "file": "sfx/toggle.wav" }
  ]
}
```

- `id`：小写 ASCII slug（字母/数字/单个连字符，≤64 字符）。
- `gameVariant`：仅允许 `iv` / `v` / `v-legacy` / `v-new` / `ol` / `vi`。
- `launcherIntroVideo` 与 `launcherIntroAudio` **互斥**（视频自带音轨，不可同时声明）。
- 同一媒体文件不能被两个播放/音效字段重复引用。
- **按钮音效标准动作 ID（`LauncherThemeSoundPlayer`）**：`selected`（点击确认）、`select`（移动焦点/选择设置）、`progress`（拖动进度条）、`back`（返回取消）、`toggle`（开关切换）。

---

## 5. `ramirinkovi://` 协议与创意工坊投稿

- **自定义协议路由**：`ramirinkovi://open`、`ramirinkovi://account`、`ramirinkovi://repo/...`、`ramirinkovi://theme/...`、`ramirinkovi://plugin/...`、`ramirinkovi://mod/...`。本地调试可通过安装目录的 `Register-LauncherProtocol.ps1` / `Unregister-LauncherProtocol.ps1` 管理注册表项。
- **创意工坊在线投稿（`https://vi.ramirinko.top/workshop/`）**：
  - 需登录官网账号，每个账号同一时间最多允许 **5 条待审**投稿。
  - 投稿卡片与清单建议同步提供简体中文（`zh-CN`）、繁體中文（`zh-Hant`）、English（`en`）、日本語（`ja`）四语文案，缺失时会按语言回退链补齐。
  - 审核重点：最小能力声明、外联域名与说明一致、无逃逸路径写入、无未授权闭源加壳二进制。

---

## 6. 本地单副本调试与发版自检（`LauncherVI-devtools`）

由于自包含构建产物单份约 560 MB，且部分同步盘/工作区目录带有 Low Integrity Level（Low IL）会导致启动器误报无权写 `%LOCALAPPDATA%`，开发测试插件/Mod/主题包时应采用**单一固定副本 + 独立轻量数据目录**：

```powershell
# 1) 在源码仓库内增量同步唯一调试副本到 %LOCALAPPDATA%\LauncherVI-devtools\app
pwsh -File tools\Update-DevCopy.ps1

# 2) 将正在开发的插件放入调试副本的 plugins/<your-id>/ 目录后，用隔离数据目录启动
$devRoot = Join-Path $env:LOCALAPPDATA 'LauncherVI-devtools'
$env:LAUNCHER_VI_DATA        = "$devRoot\data-myplugin"
$env:LAUNCHER_APPEARANCE_DIR = "$devRoot\data-myplugin"
Start-Process "$devRoot\app\LauncherVI.exe"
```

### 发布前最小自检清单
1. `plugin.json` / `theme.json` 为严格 UTF-8 无尾逗号 JSON，`contractVersion` 与 `minimumContractVersion` 声明准确。
2. 仅声明实际用到的 `capabilities`，且在玩家关闭某项总开关时（`TryGet<T>() == null`）不崩溃、给出清晰降级提示。
3. 开启 → 使用 → 禁用 → 重启全流程无未捕获异常；若涉及 `IModProvider`，验证 `.pre-mod` 备份生成与 `Restore` 还原干净。
4. 插件 DLL 仅引用 `LauncherVI.PluginApi.dll`，未把 `Microsoft.Windows.SDK.NET.dll`、`WinRT.Runtime.dll`、`Microsoft.Web.WebView2.*` 等宿主运行库误打进插件目录。
5. 四语标签/说明（`zh-CN` / `zh-Hant` / `en` / `ja`）与适配仓库列表核对准确。
