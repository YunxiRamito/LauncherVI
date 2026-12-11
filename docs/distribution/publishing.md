# 发布一个构建

面向：拿到一个 EXE，想让它出现在 `GET /repos` 里、能被启动器直接下载安装的人。

具体部署路径（服务器地址、密钥、目录）不进仓库；脚本里的默认值都是 `/path/to/...` 占位符，按自己的环境替换或用环境变量覆盖：

```
LAUNCHER_CATALOG        目录索引文件路径
LAUNCHER_CATALOG_TARGETS 需要同步的多份索引，分号分隔
LAUNCHER_ASSETS         制品根目录
LAUNCHER_R2_ACCOUNT_ID  对象存储账号（用 --storage r2 时必需）
```

## 一、准备元数据

在 `data/launcher-catalog/<仓库目录名>/<版本>/` 放 `version.json` 与 `builds.json`（结构见 [catalog-schema.md](catalog-schema.md)）。最省事的做法是复制上一个版本再改。

要改：`version`、`builtAt`、`source.commit`、`executable.*`（`assetId` / `fileName` / `sizeBytes` / `sha256` / `storagePath` / `configFile`），以及按需补充 `label`、`publishedAt` 与可选 `launchProfile`。

- 若新版本或仓库需要指定/调整端口专项启动配置档，可在 `version.json` 或发布 `spec.json` 中设置 `launchProfile`（以及仓库级 `repoLaunchProfile`）：支持内置配置档 ID（如 `"vodka"`、`"larp-d"`）、显式停用（`"none"` / `false`）、内联对象（完整配置或 `extends` 补丁）；在 `spec.json` 中显式设为 `null` 可清除从旧版本继承的 `launchProfile`。
- 从 `version.json` 重建整份 `repos.json` 时，`launcher-catalog.cjs` 会透传并校验版本级 `launchProfile` 及仓库级 `repo.json` / `repoLaunchProfile`，不会再丢弃该字段。

## 二、剥离符号（必做）

没 strip 的包通常是 strip 后的 4–5 倍大：

```powershell
# Windows：mingw 的 strip，或 llvm-strip
strip --strip-all darner.exe
```

Rust 项目更推荐构建端直接配置：

```toml
[profile.release]
debug = false
strip = "symbols"
lto = "thin"
codegen-units = 1
```

实测：96.9 MB → 20.2 MB、101.2 MB → 16.8 MB、85.2 MB → 14.7 MB。
个别项目剩下的体积不是符号（例如内嵌资源），strip 降不下去就得真重构建。

## 三、算哈希与大小

```powershell
(Get-Item darner.exe).Length
(Get-FileHash darner.exe -Algorithm SHA256).Hash.ToLower()
```

这两个值必须和最终上传的那份字节一致，否则下载端会回 `503 asset_mismatch`。

## 四、发布

```powershell
# 本地后端：上传前先把文件放到制品目录，或让脚本带 --file 一起搬
node scripts/publishing/launcher-publish.cjs spec.json

# 对象存储：先上传 + HEAD 校验，回读成功后才改索引
node scripts/publishing/launcher-publish.cjs spec.json --storage r2 --file .\darner.exe
```

脚本做的事（顺序不能换）：

1. 校验本地文件的 `sizeBytes` / `sha256` 与 spec 一致；
2. （r2）PUT 到对象存储，比对返回的 etag；
3. （r2）HEAD 公开地址，`200` 且 `Content-Length` 等于登记值才算上线；
4. 备份索引 → 把新版本 unshift 到 `versions[0]` → 同步母版副本 → 回读校验；
5. 若对外目录托管在对象存储（如 R2 桶中的 `repos` 对象），须在更新本地 `repos.json` 并通过校验后**重新上传 `repos` 对象**（必要时同步更新 `downloads.json`），客户端才能拉到新版本与最新的 `launchProfile`。

失败会删掉刚上传的对象并从备份恢复索引。

`--check` 可以只做一致性检查：目录里的 `sizeBytes` 与下载端点返回的长度是否一致。

## 五、清理旧版本

```powershell
node scripts/publishing/launcher-prune.cjs prune-spec.json   # 先 dryRun: true 看清单
```

`keepRecent` 控制每个仓库保留几个版本；会同时删索引条目与制品目录，并打印释放的字节数。删掉就不能回滚到那一版，本地留一份 `packages/` 更稳。

## 六、验收清单

```
1. GET  /repos            → 新版本是 versions[0]
2. HEAD <download>/<id>   → 200，Content-Length = 登记的 sizeBytes
3. GET  <download>/<id> -r 0-65535 → 206 + Content-Range，头两字节是 MZ (77,90)
4. GET  不带 Range        → 200；中断后能续传
5. 不带 Authorization     → 计游客额度；超额 → 429 + Retry-After
6. 带失效令牌             → 401，不降级成游客
7. 目录改动               → 立即生效，不需要重启服务
```

## 七、常见坑

| 现象 | 原因 |
|---|---|
| `503 asset_mismatch` | `sizeBytes` 与磁盘文件不一致（strip 之后忘了重算） |
| `404` | `assetId` 不在索引里，或 `storagePath` 指向不存在的文件 |
| 客户端看不到新版本 | 只改了一份索引，服务端读取的那份没更新 |
| `unexpected argument '--xxx'` | `settings[].apply` 里的开关在 `--help` 里不存在 |
| 启动后掉帧 | 预编译少了 `--all`，管线在游戏里现编译 |
| 包比上游大好几倍 | 没 strip |
