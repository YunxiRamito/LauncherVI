# 仓库分发系统（公开说明）

[返回文档目录](../README.md) · [端口版本与启动契约](../repository-launch-contracts.md)

启动器（Launcher VI）的仓库、版本和构建不打包进客户端，而是运行时从本站目录接口读取。这一套东西分三块：

| 组成 | 作用 | 谁提供 |
|---|---|---|
| **目录索引** `GET /repos` | 仓库列表、版本、每个构建的元数据与下载标识 | 本站（JSON 文件，改完即生效） |
| **制品存储** | 每个构建的 EXE（按 `仓库/版本/构建` 分目录） | 本站私有存储，或对象存储（R2 / S3） |
| **下载端点** `/api/launcher/downloads/<assetId>` | 鉴权、额度、Range 续传，按 `assetId` 找到制品 | 本站 |

客户端**只认 `assetId`**，永远不要让它直接拼存储路径或直链。

- 目录与契约字段：[catalog-schema.md](catalog-schema.md)
- 发布一个构建：[publishing.md](publishing.md)
- 下载端点行为：[endpoint-contract.md](endpoint-contract.md)
- [2.0 主题制作、导入和投稿](../theme-v2.md)
- [1.x 媒体包分发与兼容目录](themes.md)
- [工坊 VISE 脚本包](vise-scripts.md)
- [运维手册（脱敏版）](operations.md)

## 想一起维护，先看这三条

1. **元数据必须对着二进制核实**。`settings[].apply` 里写的开关要能在 `port.exe <子命令> --help` 里找到；写错的表现是客户端报 `unexpected argument '--xxx'`。
2. **发布前先剥离符号**。同一份源码，没 strip 的包通常是 strip 后的 4–5 倍大（例子：96.9 MB → 20.2 MB）。
3. **`sizeBytes` 与 `sha256` 必须精确**。对不上时下载端会回 `503 asset_mismatch`，而不是发错字节。

## 示例

[目录样例](../../data/catalog-example/) 里有一份真实形状的版本元数据（Darner `20261202_3`），可以直接照抄结构。
[发布脚本目录](../../scripts/publishing/) 里是发布、清理、切换索引、修正契约的脚本，默认路径都改成了占位符，按自己的部署替换。
