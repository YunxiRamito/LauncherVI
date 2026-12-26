# 工坊兼容清单签名

仅用于已审核的 Kerosene LARP 和 LeonidaSub VISE 包。此工具离线运行，不下载、不执行、不发布安装包。签发前核对上游发布来源、许可、安装布局、权限和菜单语义。需要新依赖、部署逻辑、菜单字段或新字幕库的版本仍须先更新启动器。

## 运行

从启动器源码根目录使用 .NET 8，在受管任务中把输入和输出路径传给以下命令。私钥文件应放在源码树外、仅签发者可读的受保护位置。使用专用 RSA 3072 位 PEM 私钥。工具只认可与启动器内置工坊公钥匹配的密钥。

```powershell
$project = 'tools/WorkshopCompatibility/WorkshopCompatibility.csproj'
dotnet run --project $project -c Release -- sign $payload $keyPath $output $keroseneZip $leonidaZip
dotnet run --project $project -c Release -- verify $output $keroseneZip $leonidaZip
```

`sign` 后依次传入清单、私钥、未存在的输出文件，再按 `entries` 的顺序为每项提供一个最终 ZIP。工具逐项核对 ZIP 的实际 SHA-256 和包内结构，使用 RSA-PSS/SHA-256 签署原始 UTF-8 字节，调用启动器的校验逻辑复验后才写入。签发结果包含 Base64 编码的 `payload` 和 `signature`。请保留这份输出，重新签名会改变文件摘要。

`verify` 只传签发结果时验证签名、格式和有效期。传入全部 ZIP 时还逐包复核。任一命令失败返回非零退出码，停止发布。上线前后都应验签，并比对远端读回的清单文件 SHA-256 与签发时的输出。

## 清单内容

编写无 BOM 的 UTF-8 JSON。顶层包含 `schema`（固定为 `launcher-vi.workshop-compatibility.v1`）、严格递增的正整数 `revision`、UTC Unix 秒数 `issuedAt` 和 `expiresAt`（最长 90 天）以及完整 `entries` 数组。所有摘要采用 64 位小写十六进制 SHA-256。

每条记录包含 `id`、原始版本号 `version` 和最终工坊 ZIP 的 `packageSha256`。两款 Mod 均使用 `vise-plugins`，唯一依赖为 `community.vise`。在目录里把 `{version}` 换为同一个版本号。

| ID | 工坊包地址 | 核对要点 |
| --- | --- | --- |
| `community.kerosene` | `https://dl.ramirinko.top/workshop/mods/community.kerosene/{version}/Kerosene-{version}-larp.zip` | 必须是 LARP 包，复核原有菜单配置与设置读写语义。 |
| `community.leonidasub` | `https://dl.ramirinko.top/workshop/mods/community.leonidasub/{version}/LeonidaSub-{version}-vise.zip` | 使用最终重打包的 VISE ZIP，保留许可证和示例配置，排除玩家 TOML。 |

LeonidaSub 另填 `asiBytes`、`asiSha256`（包内 `plugins/LeonidaSub.asi` 的字节数及摘要）、`exampleSha256`（`plugins/LeonidaSub.example.toml` 的摘要）、`subtitleManifestSha256`（受支持的上游字幕清单摘要）。`WORKSHOP.txt` 应包含唯一一行 `Subtitle-Manifest-SHA256: <摘要>`。

## 上线前核对

对照即将发布的完整工坊目录，使用包含这项功能的启动器检出进行离线预检。先运行上面的 `verify` 并传入所有最终 ZIP，再运行以下检查。使用绝对路径，目录应含两款 Mod，另行确认最低启动器版本对应已发布的兼容客户端。

```powershell
dotnet run --project tests/workshop-store/WorkshopStoreChecks.csproj -c Release -- --compatibility-catalog $output $catalog
```

线上复核时使用启动器的 `LauncherVI/<版本号>` User-Agent 请求主备站 `/api/launcher/extensions`。普通网页请求可能省略下载地址，不能代替完整目录预检。

发布签名清单并从公开地址读回验签后，才切换工坊目录。启动器只在遇到符合条件的新增版本时从 `https://dl.ramirinko.top/workshop/compatibility/v1.json` 获取清单。成功后最多缓存 15 分钟再检查，失败后等待 1 分钟重试。离线时继续使用未过期的签名快照，过期后仅保留其修订号下限。请在到期前续签仍需支持的条目。

## 回退

每版为完整快照。恢复旧的已审核集合时使用更大的修订号和新的有效期，重新核包、签发并读回。要撤回所有在线追加项，签发 `entries` 为 `[]` 的更高修订版，两条命令均不传 ZIP。内置支持范围保持不变。不要用历史签名文件覆盖新版本。
