# Launcher VI 差分构建器

构建器只在发布端运行。它使用与[更新器](../../Updates/README.md)相同的 .NET 8 ZIP 写入和补丁解码代码。无需把构建器或外部压缩工具装到玩家电脑。发布端应使用与客户端相同的 Windows x64 运行时和锁定的 SDK，避免跨平台 ZIP 标头或压缩实现差异。

## 离线复验

从仓库根目录执行，`$work` 指向已有的独立临时目录。输入均为应用 ZIP，包含启动器文件及资源，排除共享运行时。输出路径必须尚不存在。旧包可以沿用历史格式。目标 ZIP 必须在计算正式摘要和签名前完成规范化，切勿改写已经发布的 ZIP。

```powershell
$project = 'tools/DeltaBuilder/DeltaBuilder.csproj'
dotnet run --project $project -c Release -- canonicalize "$work/raw.zip" "$work/target.zip"
dotnet run --project $project -c Release -- "$work/old.zip" "$work/target.zip" "$work/binary.delta"
dotnet run --project $project -c Release -- "$work/old.zip" "$work/target.zip" "$work/files.delta" --files-only
dotnet run --project $project -c Release -- verify "$work/old.zip" "$work/target.zip" "$work/binary.delta"
dotnet run --project tests/delta-archive -c Release -- "$work"
```

发布 CLI 采用 `SmallestSize`，把额外压缩开销留在发布机。自动化测试可以用 `Optimal` 缩短构建时间，解码协议保持一致。两种补丁在生成过程中都会重新合成目标 ZIP，并比对完整长度与 SHA-256。独立的 `verify` 可以再次检查已有补丁。上述命令不签名、不上传。正式发行使用[签名工具](../New-LauncherDelta.ps1)核实基线和签发差分索引，继续保留完整 ZIP。

## LVD1 格式

开头为 ASCII `LVD1`，随后是一个 Brotli 数据流。整数使用小端序，除另注明的字段外均为有符号 32 位。数据流以目标文件数量开头，每条记录按以下顺序排列。

| 字段 | 内容 |
|---|---|
| 路径 | 无符号 16 位 UTF-8 字节数及路径字节，以正斜杠分隔 |
| 目标长度 | 解压后的文件长度 |
| 模式 | 单字节，0 为完整数据，1 为复用，2 为二进制复制与插入 |
| 基线 | 仅模式 1、2 含旧文件长度和 32 字节 SHA-256，读取安装目录的同名文件核对 |
| 内容 | 模式 0 写入目标字节，模式 1 没有内容，模式 2 按指令重建到目标长度 |

模式 2 的正数指令后紧跟指定长度的新字节。负数指令后紧跟旧文件中的起始偏移，复制长度为指令绝对值。禁止零长度、越界、引用输出缓冲区或超过每文件 100 万条指令。构建器以 16 字节间隔索引旧文件，在新文件中逐字节寻找匹配，候选块均以原始字节复核。无法节省空间的单文件可直接使用完整模式。

本版上限为 8192 个目标文件、单文件 64 MiB、目标总量和旧文件读取总量各 256 MiB。发布端按路径序数排序，固定 ZIP 时间、属性与压缩分块。解码器只读取所需旧文件，在安装目录外创建新 ZIP。删除与回滚由既有安装事务管理，补丁不提供删除指令。客户端在解码前验证签名索引和补丁摘要，解码后必须再按独立的完整包签名清单校验。任何版本、基线或 ZIP 字节不一致均不得安装该重建结果。
