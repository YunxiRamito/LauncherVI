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
  "extras": [ /* 首次启动可补的可选文件 */ ],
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

## extras[]：首次启动可补的可选文件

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

客户端在启动前检查 `target/marker` 是否存在；不存在且 `settingKey` 的取值不在 `skipWhen` 里，就弹窗询问，用户同意后跑 `command`（端口自己的子命令）。取消勾选或点「暂时跳过」只作用于这一次启动，下次启动仍会重新检查并再问一次（避免"误点跳过导致必装组件永远补不上"）。

### 分组与默认勾选：`kind`

弹窗按可选的 `kind` 字段把清单分成「可选组件」与「Mod」两栏，默认勾选策略也跟着分：

| `kind` | 语义 | 默认勾选 |
|---|---|---|
| 缺省 / `component` | 运行库、DLSS / FSR、编译器之类（缺了端口可能直接起不来） | 勾选 |
| `mod` | 会改变游戏行为的 Mod（修改器、内容解锁等） | **不勾选**，玩家自己勾了才装 |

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

`kind` 可以省略：客户端会看 `target` / `marker` 里有没有 `mods` 这一级目录，有就按 Mod 处理；显式写了 `kind` 则以它为准。老客户端读到不认识的字段会忽略，不影响整条 extras 的解析。

## 进度契约（可选，按需补）

```json
"progress": [
  { "stage": "precompile", "pattern": "(?<current>\\d+)\\s+of\\s+(?<total>\\d+)", "band": [30, 95], "indeterminate": false },
  { "stage": "startup",    "pattern": "(?<percent>\\d+)\\s*%",                 "band": [95, 99], "indeterminate": true }
]
```

端口不打这些也能用——客户端的解析器已经认常见形态（`N shaders in the cache`、`file x of y`、`N of M pipelines`、`x %`）。写了 `progress` 就自动套用，不必改客户端。

## `launchProfile`：端口专项启动配置档（可选）

仓库对象和版本对象均可附带可选字段 `launchProfile`，用于为特定端口指定或定制 Launcher VI 的数据驱动专项设置页、按键编辑器与首次启动弹窗：

| 取值形态 | 示例 | 语义 |
|---|---|---|
| 内置配置档 ID 字符串 | `"vodka"` / `"larp-d"` / `"revictory"` / `"mandy"` / `"vida"` / `"larp-upstream"` | 绑定到内置 `launch-profiles.json` 中对应 ID 的专项配置档 |
| 显式停用 | `"none"` 或 `false` | 强制关闭专项配置档，回退到传统 `settings[]` 经典启动参数界面 |
| 增量补丁对象（`extends`） | `{ "extends": "vodka", "removeOptions": [...], "overrideOptions": { ... }, "extraPages": [...] }` | 基于某个内置配置档增删或覆盖选项、存储路径与附加页面，无需升级客户端 |
| 完整内联对象 | `{ "id": "custom-port", "storage": { ... }, "pages": [ ... ] }` | 直接在目录里声明完整专项配置档（四语文案与存储契约同内置格式） |

### 解析优先级（`LauncherPortProfiles.ResolveForRepo`）

1. **版本级** `version.launchProfile`
2. **仓库级** `repo.launchProfile`
3. **本地覆盖**：端口安装目录下的 `launch-profile.json`，或其 `version.json` 中的 `launchProfile`
4. **内置自动匹配**：启动器内嵌 `launch-profiles.json` 的 `matchRepos` / `matchPatterns`

命中 `"none"` / `false` 或上述四级均未命中时返回 `null`，客户端保持经典启动参数界面与原始启动计划 100% 不变；生效时以「仅覆盖」方式合并专项环境变量与参数，不会删除 `version.json` 中原有的底层默认环境变量。
