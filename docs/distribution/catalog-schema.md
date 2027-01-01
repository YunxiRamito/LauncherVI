# 目录与版本契约

`GET /repos` 返回一个仓库对象数组。客户端解析时**必须容错**：缺字段当作"不支持"，坏条目跳过，绝不因为一条坏数据整份目录失效。

## 仓库对象

```json
{
  "repo": "Owner/Name",
  "gpuVendor": "Nvidia",
  "category": "Nvidia",
  "icon": "https://example.com/assets/repo-icons/name.png",
  "title":        { "zh-CN": "…", "zh-TW": "…", "en": "…", "ja": "…" },
  "description":  { "zh-CN": "…", "zh-TW": "…", "en": "…", "ja": "…" },
  "launchProfile": "vodka",
  "versions": [ /* 版本对象，新的在前 */ ]
}
```

`category` 只允许 `Nvidia` / `AMD` / `Intel`；四语标题与简介不可用简体自动生成其它语言。`launchProfile` 为可选字段（见下文「`launchProfile`：端口专项启动配置档」）。

## 版本对象

```json
{
  "name": "20261202_3",
  "label": "v0.5.5",
  "builtAt": "2026-12-03T00:00:00Z",
  "publishedAt": "2026-12-03T00:00:00Z",
  "builds": [ /* 构建对象 */ ],
  "executable": { /* 等于 builds[0].executable，供旧读者使用 */ },
  "settings": [ /* 可调设置 */ ],
  "launch": { /* 启动契约 */ },
  "shaderCache": { /* 预编译契约 */ },
  "extras": [ /* 启动前检查的可选组件与必需运行库 */ ],
  "launchProfile": "vodka"
}
```

### 版本名、`label` 与 `publishedAt`

- `name`：机器键，格式 `<上游日期>_<当天第几次构建>`，例如 `20261202_3`。目录名、`assetId`、`storagePath` 与已装识别都用同一个键；同一上游版本重新构建就递增次数。
- `label`（可选）：面向玩家展示的版本号（如 `v0.5.5`、`v1.3.1-rc.4`）；客户端与官网优先显示 `label`，缺失时回退按 `name` 格式化。
- `publishedAt`（可选，ISO 8601 UTC）：线上目录发布时间的唯一真相（上游 Release 的发布时间，自编构建可与 `builtAt` 相同），用于渲染构建发布时间标签，避免克隆旧版本时沿用过时时间。

### 构建对象

```json
{
  "id": "nvidia-rtx",
  "label": { "zh-CN": "NVIDIA 专用构建", "…": "…" },
  "gpuCompatibility": { "vendors": ["Nvidia"], "architectures": [], "models": [] },
  "requires": ["NVIDIA DLSS runtime"],
  "executable": {
    "assetId": "darner-20261202_3-exe",
    "fileName": "darner.exe",
    "sizeBytes": 20221952,
    "sha256": "59ec4f75…",
    "entryPoint": "darner.exe",
    "storagePath": "launcher_repo/Darner/20261202_3/darner.exe",
    "configFile": "launcher_repo/Darner/20261202_3/version.json"
  }
}
```

- 只有**产物确实不同**（编译期 feature、厂商 SDK）才拆 `builds[]`；同一份字节不许包成两个厂商版本。
- `gpuCompatibility` 的空数组表示该维度不限，不表示探测成功。

## settings[]：可调设置

```json
{
  "key": "resolution",
  "label":       { "zh-CN": "分辨率", "…": "…" },
  "description": { "zh-CN": "…", "…": "…" },
  "type": "select",
  "default": "1440",
  "options": ["1440", "1080to1440", "4k"],
  "apply": { "kind": "argument", "name": "--res" }
}
```

`type`：`select` / `boolean` / `integer` / `number` / `text` / `path`。
`apply.kind`：

| kind | 行为 |
|---|---|
| `argument` | 生成独立 argv 项。`boolean` 为真时推 `apply.value`（缺省用 `apply.name`）；其它类型推 `apply.name` + 值 |
| `environment` | 写进子进程环境变量，值为设置的当前值 |

**硬要求**：这些开关必须能在二进制自己的 `--help` 里找到。写不存在的开关，客户端会报 `unexpected argument`。

## launch：启动契约

```json
{
  "workingDirectory": "{installDir}",
  "executable": "{installDir}/darner.exe",
  "arguments": ["play", "{gameExe}"],
  "environment": { "DARNER_HOME": "{dataDir}" },
  "readyMarker": { "mode": "window", "timeoutSeconds": 120 },
  "singleInstance": true,
  "installLayout": "insideGame"
}
```

占位符：`{installDir}` `{gameDir}` `{gameExe}` `{cacheDir}` `{dataDir}` `{userCacheDir}` `{repoSlug}` `{setting:<key>}`。
参数顺序是「子进程命令 → 设置派生开关」：`darner.exe play <exe> --res 1440` 合法，反过来会被 clap 拒绝。

## shaderCache：预编译契约

```json
{
  "supported": true,
  "settingKey": "",
  "environmentVariable": "DARNER_CACHE_DIR",
  "defaultPath": "{cacheDir}",
  "precompile": {
    "arguments": ["preload", "{gameDir}", "--all"],
    "workingDirectory": "{installDir}",
    "environment": { "DARNER_WINDOW_OFFSCREEN": "1" }
  }
}
```

- `supported: false` + `precompile: null` 表示这个端口没有预编译步骤（它自己在启动时翻译），客户端就不显示「编译着色器」。
- 少写 `--all` 只会预热"用得着的那部分"，剩下的在游戏里现编译，直接掉到个位数帧率。

## extras[]：启动前检查的组件

### 必需运行库 `required`（默认关闭）

只在已确认依赖的版本上把组件声明为 JSON 布尔值 `"required": true`。该字段属于版本级 `extras[]`，会作用于该版本的所有构建。若仅部分构建需要，请先拆分版本契约。缺省、`false` 或字符串不会启用必需检查。旧客户端仍按可选组件处理。

- 只支持非 Mod 的 `source.kind = "files"`。每个文件都需有效下载地址和 64 位十六进制 SHA-256。目标须为当前端口安装目录或其子目录，推荐 `target = "{installDir}"`。每个组件 ID 和每个目标文件路径都应唯一。
- 必需项独立于可选清单，不使用已记住的勾选、`marker`、显卡筛选、`settingKey` 或 `skipWhen`。不会回退到端口命令。清单无效时停止该版本的启动，不影响其他版本。
- 客户端按实际文件路径和摘要检查。文件缺失或损坏时，确认后才下载，逐个校验并替换，再复核整批。失败后可重试或取消。仅缺件且未发生完整性错误时，下载失败后还可选择仅本次继续。这个选择不写入配置，下次点击启动会重新检查。

### 可选组件

```json
{
  "id": "dlss",
  "title": { "zh-CN": "需要 NVIDIA DLSS 文件", "…": "…" },
  "body":  { "zh-CN": "…", "…": "…" },
  "downloading": { "zh-CN": "正在下载 NVIDIA DLSS 文件…", "…": "…" },
  "target": "{dataDir}/nvidia-sdk",
  "marker": "sl.interposer.dll",
  "command": ["get-dlss"],
  "settingKey": "dlss",
  "skipWhen": ["off"]
}
```

客户端在启动前检查 `target/marker` 是否存在；不存在且 `settingKey` 的取值不在 `skipWhen` 里，就弹窗询问，用户同意后跑 `command`（端口自己的子命令）。取消勾选或点「暂时跳过」只作用于这一次启动，下次启动仍会检查并重新询问。

Windows 内部版本号高于 `19045` 时，客户端不展示或自动下载可选的 `d3d12`（D3D12 Agility SDK）。`19045` 及以下沿用原流程。若端口在新版 Windows 上也必须使用本地 SDK，请按上面的必需运行库契约声明 `required: true` 和文件清单，仅在标题中写「必装」不会触发必需检查。

### 分类：`kind`（可选）

弹窗把 extras 分成两步：第一页「可选组件」，第二页「Mod」。两页各自的勾选互不影响，最后点「下载选中组件 (N)」一次性安装两页选中的项；只有一类时不分页，保持原来的单页清单。

| `kind` | 语义 | 默认勾选 |
|---|---|---|
| 缺省 / `component` / `runtime` / `graphics` | 运行库、DLSS / FSR、着色器等（缺了端口可能起不来） | 勾选 |
| `mod` / `trainer` / `cheat` | 修改器、内容解锁等会改变游戏行为的 Mod | **不勾选** |

```json
{
  "id": "worldsmith",
  "kind": "mod",
  "title": { "zh-CN": "WorldSmith 修改器（F8）", "…": "…" },
  "target": "{installDir}",
  "marker": "mods/worldsmith.dll",
  "source": { "kind": "zip", "url": "https://…/worldsmith.zip" }
}
```

`kind` 可以不写：客户端会看 `target` / `marker` 里有没有 `mods` 这一层目录，有就按 Mod 处理（WorldSmith 这类老契约靠这条兜底）；显式写了 `kind` 则以它为准，写 `component` 能把放在 `mods/` 下的组件拉回组件页。老客户端读到不认识的字段会忽略，不影响整条 extras 的解析。

## 进度契约（可选，按需补）

```json
"progress": [
  { "stage": "precompile", "pattern": "(?<current>\\d+)\\s+of\\s+(?<total>\\d+)", "band": [30, 95], "indeterminate": false },
  { "stage": "startup",    "pattern": "(?<percent>\\d+)\\s*%",                 "band": [95, 99], "indeterminate": true }
]
```

端口不打这些也能用——客户端的解析器已经认常见形态（`N shaders in the cache`、`file x of y`、`N of M pipelines`、`x %`）。写了 `progress` 就自动套用，不必改客户端。

## `launchProfile` 与云端 `launch-profiles.json`：端口专项启动配置档（可选）

Launcher VI 的端口专项设置页、主界面右栏浮层与首次启动弹窗**完全由 JSON 驱动**（页面数量、标题/描述/图标 `iconGlyph`、分区、每个选项的名称/描述/默认值/依赖条件与控件类型均定义在配置档 JSON 中）。

- **云端目录**：`https://api.ramirinko.top/launch-profiles.json`（R2 对象 `launch-profiles.json`，`Cache-Control: public, max-age=30`；客户端启动前与 `/repos` 并发条件对比 `If-None-Match`，打开参数页/浮层时后台静默同步，点击「刷新配置」立即拉取；本地缓存于 `<DataDir>\launch-profiles-cache.json`，断网或 404 时优雅回退到内嵌 `Resources/compiled/launch-profiles.json.gz`）。
- **支持的控件类型（`options[].kind`）**：`toggle`（开关）、`checkbox`（复选框）、`radio`（单选框组，支持可选 `layout: "horizontal" | "vertical"`）、`select`（下拉选择框）、`number`（数字输入框）、`text`（文本输入框）、`path`（路径输入框 + 浏览）、`keybinds`（键鼠键位表）。

仓库对象和版本对象均可附带可选字段 `launchProfile`，用于为特定端口指定或微调专项配置档：

| 取值形态 | 示例 | 语义 |
|---|---|---|
| 配置档 ID 字符串 | `"vodka"` / `"larp-d"` / `"revictory"` / `"mandy"` / `"vida"` / `"larp-upstream"` | 绑定到云端/内置 `launch-profiles.json` 中对应 ID 的专项配置档 |
| 显式停用 | `"none"` 或 `false` | 强制关闭专项配置档，回退到传统 `settings[]` 经典启动参数界面 |
| 增量补丁对象（`extends`） | `{ "extends": "vodka", "removePages": [...], "addOptions": [...], "removeOptions": [...], "overrideOptions": { ... }, "extraPages": [...] }` | 基于某个配置档增删页面或选项、覆盖默认值/文案/存储路径，无需升级客户端 |
| 完整内联对象 | `{ "id": "custom-port", "storage": { ... }, "pages": [ ... ] }` | 直接在目录里声明完整专项配置档（四语文案与存储契约同内置格式） |

### 解析优先级（`LauncherPortProfiles.ResolveForRepo`）

1. **版本级** `version.launchProfile`
2. **仓库级** `repo.launchProfile`
3. **本地覆盖**：端口安装目录下的 `launch-profile.json`，或其 `version.json` 中的 `launchProfile`
4. **云端/内置自动匹配**：云端同步（或内嵌兜底）的 `launch-profiles.json` 中的 `matchRepos` / `matchPatterns`

命中 `"none"` / `false` 或上述四级均未命中时返回 `null`，客户端保持经典启动参数界面与原始启动计划 100% 不变；生效时以「仅覆盖」方式合并专项环境变量与参数，不会删除 `version.json` 中原有的底层默认环境变量。
