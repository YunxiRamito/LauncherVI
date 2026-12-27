# 1.x 媒体包分发与兼容目录

2.0 主题请看[主题制作与投稿](../theme-v2.md)。2.0 目录使用 `theme-packs/themes-v2.json`，与旧目录分开。以下内容用于维护已发布的 1.x 数据和旧客户端。1.x 新补丁隐藏在线主题入口，仍保留本地导入和已安装的内容。

面向：想把官方 `.vitheme` 主题包放到对象存储、让用户在「设置 → 个性化 → 主题包」里直接下载安装的人。

本地导入入口**保留**：用户仍然可以用「安装 .vitheme 主题包」选文件。在线下载只是多了一条路，装完还是走同一个 `LauncherThemePackStore`（归档体积、每文件必须被引用、不覆盖同 ID 目录等规则一条都没放松）。

## 一、存储布局

公共域名 `https://dl.ramirinko.top`（R2 自定义域），对象键固定三层：

```
theme-packs/themes.json                                 目录（客户端唯一入口）
theme-packs/<id>/<version>/<file>.vitheme               主题包本体
theme-packs/<id>/preview.webp                           预览图（可选）
```

- `<id>`、`<version>` 必须和目录里登记的一致；客户端会核对对象键，**对不上就整条跳过**，避免目录把 A 主题指到 B 文件上。
- 主题包本体是不可变对象（`Cache-Control: public, max-age=31536000, immutable`）。换版本请换 `<version>`，不要原地覆盖同一路径 —— 覆盖会让已经下载过的人拿到旧缓存。
- `themes.json` 短缓存（`public, max-age=60`），改完一分钟内生效。

## 二、目录字段

```json
{
  "schemaVersion": 1,
  "updatedAt": "2026-12-03T10:00:00.000Z",
  "packs": [
    {
      "id": "vi-classic",
      "displayName": "GTA VI",
      "gameVariant": "vi",
      "version": "20261203_1",
      "sizeBytes": 91500000,
      "sha256": "9f2c…（64 位小写十六进制）",
      "url": "theme-packs/vi-classic/20261203_1/vi-classic.vitheme",
      "previewImage": "theme-packs/vi-classic/preview.webp",
      "description": { "zh-CN": "迈阿密霓虹", "en": "Vice City neon" }
    }
  ]
}
```

| 字段 | 必填 | 规则 |
|---|---|---|
| `id` | 是 | 小写 ASCII slug（字母/数字/单个连字符，≤64），必须与包内 `theme.json` 的 `id` 相同 |
| `displayName` | 是 | 非空、≤128、无控制字符 |
| `gameVariant` | 是 | `iv` / `v` / `v-legacy` / `v-new` / `ol` / `vi` |
| `version` | 是 | `[0-9A-Za-z][0-9A-Za-z._-]{0,63}`，发布版本名（如 `20261203_1`） |
| `sizeBytes` | 是 | 主题包字节数，>0 且 ≤ 1 GiB（1,073,741,824 字节） |
| `sha256` | 是 | 64 位十六进制，必须与上传的字节一致 |
| `url` | 是 | 对象键，或以目录同源（scheme+host+port）的绝对 https URL |
| `previewImage` | 否 | 对象键或同源 URL，`.webp/.png/.jpg/.jpeg`；客户端目前只解析不拉取 |
| `description` | 否 | `{ 语言: 文本 }`，每语言 ≤512 字符；显示时按当前语言，缺了就回落 `zh-CN` |
| `schemaVersion` | 否 | 缺省视为 1；出现非 1 时客户端整份拒收（看不懂未来格式） |
| `updatedAt` | 否 | 运维时间戳，客户端忽略 |

### 客户端容错规则

- **坏条目跳过，不整份失效**：缺字段、类型不对、`gameVariant` 不认识、`sizeBytes` ≤0 或超上限、`sha256` 不是 64 位 hex、URL 跨域/带 `..`/不在 `theme-packs/` 下、对象键与 `id`+`version` 对不上、`id` 重复 —— 单条丢弃并计入 `Skipped`，其余照常显示。
- **整份拒收**只有四种情况：不是 JSON、根不是对象、`packs` 不是数组、`schemaVersion` ≠ 1。此时界面显示「在线主题列表获取失败」+ 重试按钮，本地导入按钮仍然可用（不会整块空白）。
- 目录最多读 256 条、文档最多 1 MB，超出部分忽略。
- 主题包解压后总大小最多 2 GiB，单个媒体文件最多 64 MiB，`theme.json` 最多 1 MiB。归档超过 256 MiB 或解压后超过 512 MiB 时，请设置 `minLauncherVersion` 为 `1.0.3` 或更高版本。

## 三、发布（`scripts/publishing/launcher-theme-publish.cjs`）

### 1. 写 spec

```json
{
  "packs": [
    {
      "file": "C:/packs/vi-classic.vitheme",
      "id": "vi-classic",
      "version": "20261203_1",
      "displayName": "GTA VI",
      "gameVariant": "vi",
      "description": { "zh-CN": "迈阿密霓虹", "en": "Vice City neon" },
      "previewImage": "C:/packs/preview.webp"
    }
  ]
}
```

单个对象（不带 `packs` 数组）也可以。`sizeBytes` / `sha256` **不用手填**：脚本自己算，并写进目录。

### 2. 先 dry run

```powershell
node scripts/publishing/launcher-theme-publish.cjs spec.json --dry-run
```

只做本地计算，不联网、不读凭证，打印将要上传的对象键、体积、哈希：

```json
{
  "dryRun": true,
  "catalogKey": "theme-packs/themes.json",
  "uploads": [
    {
      "key": "theme-packs/vi-classic/20261203_1/vi-classic.vitheme",
      "sizeBytes": 91500000,
      "sha256": "…",
      "md5": "…",
      "url": "https://dl.ramirinko.top/theme-packs/vi-classic/20261203_1/vi-classic.vitheme"
    }
  ],
  "entries": [ { "id": "vi-classic", "version": "20261203_1", "sizeBytes": 91500000, "sha256": "…" } ]
}
```

### 3. 真上传

```powershell
$env:LAUNCHER_R2_ACCOUNT_ID       = "<账号 ID>"
$env:LAUNCHER_R2_ACCESS_KEY_ID    = "<R2 访问密钥 ID>"
$env:LAUNCHER_R2_SECRET_ACCESS_KEY= "<R2 私密密钥>"
$env:LAUNCHER_R2_BUCKET           = "launcher-assets"    # 可省，默认就是这个

node scripts/publishing/launcher-theme-publish.cjs spec.json
```

顺序不能换（目录永远最后改）：

1. 本地实测 `sizeBytes` / `sha256` / `md5`，不合规直接失败；
2. SigV4 签名 `PUT` 到 R2（`https://<account>.r2.cloudflarestorage.com/<bucket>/<key>`）；
3. 公开地址 `HEAD` 核对 `Content-Length` 与 `ETag`（单段 PUT 的 etag 就是本地 md5），再 `Range GET` 前 64 字节比对内容；
4. 回读 `themes.json` → 同 `id` 替换、新 `id` 插入、按 `displayName` 排序 → `PUT` → 再回读，逐条核对 `sha256` / `sizeBytes` / `version` / `url`。

任何一步失败：删除本次上传的对象，并把 `themes.json` 恢复成上传前的原文。已有目录若解析不了（不是 JSON / 没有 `packs`），脚本**拒绝覆盖**。

`--public-origin https://staging.example` 可以指到别的域名做预演（默认 `https://dl.ramirinko.top`）。

### 4. 上传后回读这些地址

```powershell
# 目录：能取到、能解析、条目哈希正确
curl.exe -s https://dl.ramirinko.top/theme-packs/themes.json

# 包本体：200 + Content-Length 等于 sizeBytes + ETag 等于本地 md5
curl.exe -sI https://dl.ramirinko.top/theme-packs/vi-classic/20261203_1/vi-classic.vitheme

# 包本体头 64 字节：内容与本地一致（ZIP 的 'PK' 开头）
curl.exe -s -r 0-63 https://dl.ramirinko.top/theme-packs/vi-classic/20261203_1/vi-classic.vitheme -o head.bin
```

## 四、客户端做哪些校验

拉目录（`LauncherThemeCatalog`）：

1. `GET theme-packs/themes.json`，20 秒超时、最多 1 MB；
2. 逐条校验（规则见上），坏条目丢弃；
3. 按 `displayName` 排序后进列表。状态：未安装 / 已安装 / 有更新（本次目录版本 ≠ 上次安装记录的版本）。

下载（`LauncherThemeCatalogClient`）：

1. 落 `<id>-<version>.vitheme.part`（临时文件，永远不会被当成包）；
2. 服务端 `Content-Length` 与 `sizeBytes` 不符 → 立刻失败；
3. 边下边数，超过 `sizeBytes` 立刻失败；
4. 下完再核一遍长度 + 全量 `SHA-256`；
5. 通过后才改名成 `<id>-<version>.vitheme`，交给 `LauncherThemePackStore.InstallArchiveAsync`；
6. 装成功后删掉下载文件；安装记录（`%LOCALAPPDATA%…/cache/theme-packs/installed.json`）只用来判断「有更新」，与主题目录分开存（store 不允许主题目录里有多余文件）。

失败路径：

| 情况 | 处理 |
|---|---|
| 网络断 / 超时 / 非 200 | `Network`：删 `.part`，行内提示「网络中断，已删除临时文件」 |
| 服务端声明的长度与 `sizeBytes` 不符 | `SizeMismatch`：删 `.part`，提示「下载内容校验失败，已丢弃文件」 |
| 收够但字节数不足 / 超过 | `SizeMismatch`，同上 |
| `SHA-256` 不符 | `HashMismatch`：删 `.part`，绝不进入安装 |
| 用户点取消 | `OperationCanceledException`：删 `.part`，提示「已取消下载」，不留残文件 |
| 磁盘不可写 | `Storage`：提示具体错误 |
| 归档被 store 判为不合格 | 下载文件**保留**并给出路径，可改用本地导入重试 |

「有更新」的安装流程：新包先下载并校验完，再 `Uninstall` 旧目录，然后安装新包（store 不允许覆盖同 ID）。因为校验在前，唯一剩下的失败窗口是解压/校验归档本身；那种情况会保留下载文件并提示路径，用户可手动导入。

## 五、密钥从哪来

只从环境变量取，仓库里**不允许**出现账号 ID、Access Key、Secret：

```
LAUNCHER_R2_ACCOUNT_ID        Cloudflare 账号 ID
LAUNCHER_R2_ACCESS_KEY_ID     R2 API 令牌的 Access Key ID
LAUNCHER_R2_SECRET_ACCESS_KEY R2 API 令牌的 Secret Access Key
LAUNCHER_R2_BUCKET            桶名（默认 launcher-assets）
```

R2 令牌权限只需要目标桶的「对象读写」。桶需要绑定自定义域 `dl.ramirinko.top` 并开放公共读取。

## 六、常见坑

| 现象 | 原因 |
|---|---|
| 客户端列表里没有新主题 | `themes.json` 缓存 60 秒；或 `url` 的对象键与 `id`/`version` 不一致（该条被跳过） |
| 列表整个空 + 提示失败 | `themes.json` 不是合法 JSON，或 `schemaVersion` ≠ 1 |
| 下载一定失败并提示校验 | `sha256` / `sizeBytes` 与实际上传字节不一致（重新跑脚本，别手改目录） |
| 状态一直是「已安装」而不是「有更新」 | 只改了包没换 `version`；版本号相同就视为同一份 |
| 覆盖了同名对象但用户拿到旧包 | 主题包路径是不可变缓存；换 `version` 目录重发 |
