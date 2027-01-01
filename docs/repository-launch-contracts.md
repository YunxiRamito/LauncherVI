# 端口版本与启动契约

目录分为两条读取路径。旧启动器继续请求基础目录。支持新版的启动器优先使用网站的 `/api/launcher/catalog/repos-v2`，请求带四段 `X-Launcher-Version` 和 `LauncherVI/<版本>`。网站返回基础目录与受限版本合并后的完整列表，所有支持新版的启动器看到相同数据。客户端决定哪些版本可选。新接口不可用时回退基础目录。不同地址不可复用 ETag。

## 添加版本

版本节点增加以下字段，原有的 `launchProfile` 仍用于设置页面，不决定启动协议。

| 字段 | 含义 |
|---|---|
| `minLauncherVersion` | 最早实测可用的启动器版本。写三段或四段数字，每段 0 到 65535，无前导零。三段版本的第四段按 0 比较。 |
| `launchContract` | 普通端口可指定 `standard-v1`，Nerr 7.x 使用 `nerr-native-v1`，EngineHook 3.3+ 使用 `enginehook-v1`。未声明两项的历史条目沿用旧行为。 |

普通契约的 `launch.executable` 为 `{installDir}/<entryPoint>`，必须与版本和各构建的入口文件名一致。启动与预编译的工作目录均为 `{installDir}`。显式契约构建失败时不再尝试旧版模板。

Nerr 7.x 使用 `Nerr.exe`。预编译仅传 `--prepare`，启动仅传 `--play`。游戏、数据和独立缓存的路径由客户端写入运行目录，已有指针与当前路径不同时保留原文件并报告冲突。只追踪当前启动链中实际位于预期目录的游戏进程。6.0.1 仍沿用原有启动方式。该协议最低为 `1.1.0.1`，该版本已支持本地协议，读取新版目录还需包含本次改动的客户端。

EngineHook 3.3+ 使用 `enginehook.exe`（协议 `enginehook-v1`，最低启动器版本 `2.1.0`）。启动命令为 `play {gameDir}/game_scarlett_master.exe`，预编译命令为 `prewarm {gameDir}/game_scarlett_master.exe`；数据、存档与 `enginehook-settings.ini` 统一隔离在 `ENGINEHOOK_HOME`（`{dataDir}/enginehook`），资产转换与着色器缓存由 `ENGINEHOOK_CACHE_DIR` 跨版本共享（首次需要约 200 GB 额外磁盘空间），严禁传入已废弃的 `ENGINEHOOK_DATA_DIR`。预编译遇到驱动缓存首次初始化（`prewarm-driver-cache-new`）会自动复跑一次。

未知协议、错误字段或版本过低时保留条目并禁用操作。显式选中被禁用项时不得替换成其他版本。自动选择和更新只考虑兼容版本。更新按钮打开启动器更新设置。清单中的最低版本不能代替协议实现。

## 维护前验证

在受管临时目录中准备完整候选目录，使用具备目标能力的检出。下列命令仅生成计划和检查文件，不启动游戏。测试工程默认模拟 1.1.0.1，检查后续契约时可用 MSBuild 的 `-p:AssemblyVersion=四段目标号` 指定模拟版本。模拟版本不能替代发布版实测。

```powershell
$t = 'tests/repository-builds/RepositoryBuildChecks.csproj'
dotnet run --project $t -c Release -p:AssemblyVersion=2.1.0.0 -- --launcher-requirements
dotnet run --project $t -c Release -- --catalog-routes
dotnet run --project $t -c Release -p:AssemblyVersion=2.1.0.0 -- --check-launch-contracts $catalog
dotnet run --project $t -c Release -- --nerr-native $catalog
dotnet run --project $t -c Release -p:AssemblyVersion=2.1.0.0 -- --enginehook $catalog
```

最后一条仅用于同时含 Nerr 6.0.1 和 7.1 的候选。新契约上线前仍要实测首次准备、启动、窗口交接、正常退出、取消与再次启动。需要新协议时先交付实现及测试，再分发受限条目。保留旧客户端可用的推荐版本。
