# Launcher VI 更新客户端

## 2.0 正式版

正式版沿用 1.2.1 的正式更新通道，构建时显式指定 `-Channel alpha -TrustFile Updates\trust.alpha.json`。1.2.1 从 `manifest-v2.json` 获取 2.0 的签名清单。旧入口 `manifest.json` 和对应的镜像清单继续提供 1.2.1 及其原版更新包，供更早的客户端分两步升级。正式发布前用原版 1.2.1 核对签名、下载、应用和重启。

## 差分下载和旧版兼容

| 本机客户端 | 更新路径 |
|---|---|
| 1.2.0 | 由原清单和完整包先更新至 1.2.1。重启后再检查下一版 |
| 1.2.1、2.0.0 至 2.0.2 | 继续读取原有 schema 1 的 `manifest-v2.json`，下载含完整字体的应用 ZIP |
| 带差分下载器的正式版 | 先验同一份完整包清单，再按本机四段版本和目标版本找独立签名索引 |
| 运行时不匹配或缺失 | 使用完整安装器。首次获得差分能力也要先完成一次完整应用更新 |

旧入口只投放 1.2.1，保持清单签名在 90 天有效期内。禁止将差分附件上传到旧清单、完整应用包或固定安装器的路径。旧版无法识别差分索引，也无需执行新的安装协议。

### 生成、选择与回退

1. 发布构建给 `tools/build-installer.ps1` 传入 `-DeltaBaselineManifest`，指向上一版签名完整清单。基线 ZIP 与清单位于同一目录。构建器在生成新完整包摘要前按固定的 .NET 8 写法规范化 ZIP。请勿重新压缩历史包。[差分构建器](../tools/DeltaBuilder/README.md)逐个还原并对比目标 ZIP。只保留比完整包小的差分。
2. 附件输出至 `delta-<目标版本>/`。以 `LauncherVI-<目标版本>-from-<本机版本>` 为前缀，先上传 `.binary.delta` 和/或 `.files.delta`，再上传 `.delta.json`。R2 使用 `launcher/packages/`，GitHub Release 使用扁平附件。使用原有受信任域名和固定的文件名，不接受索引里的外部下载地址。保留原有各节点的完整包。
3. [客户端](Delta/UpdateFeedClient.Delta.cs)按原有来源顺序探测支持附件的静态站点。总探测预算 4 秒。索引由相同发布公钥验签，必须匹配通道、起止版本、运行时、当前有效的完整包长度及 SHA-256。按体积从小到大下载，复用原来的断点续传、切源、取消和下载校验。若两类补丁共同依赖的文件缺失或有变，直接取完整包。
4. 在安装目录外组装 ZIP。只有长度和 SHA-256 与已签名的完整包完全相同时才能暂存并交给助手。失败时继续原始完整包路径。用户取消或切网时停止，不再发起回退下载。助手仍需独立验签、校验本机运行时、执行安装和启动健康检查。
5. [废弃文件表](ObsoleteFiles.json)随客户端编译，只在健康观察通过、回滚窗口关闭后清理历史版本的已知文件。路径、长度、摘要均要匹配，遇到文件被修改、占用或目录重解析点时保留。此规则也覆盖旧助手向新版的首次升级。回退版本指针时保留版本化附件，索引与目标完整包不符时不会被使用。

在独立临时目录执行 `dotnet run --project Updates/test -c Release -- <目录> --bridge-only`、`dotnet run --project tests/delta-archive -c Release -- <目录>` 及 `pwsh -NoProfile -File tests/delta-archive/Test-Publication.ps1 -Scratch <目录>`。测试仅使用临时密钥与模拟响应。

## 历史预览版

当前预览版仅允许手动下载安装器。构建时使用 `-Channel preview -TrustFile Updates\trust.preview.json`，发布标签为 `v2.0.0-alpha.2`，内部数字版本为 `1.9.1.0`。预览配置不包含公钥或更新源，无法接收历史 `alpha` 正式通道的包。请从 [GitHub Releases](https://github.com/YunxiRamito/LauncherVI/releases) 选择预览版安装器。退出预览时卸载独立的 Preview，保留正式版与其数据。不要向正式版更新源推送预览包。

使用锁定 SDK 和专用空目录运行 `dotnet run --project Updates/test/UpdateChecks.csproj -c Release -p:ManualPreviewChecks=true -- <目录> --preview-only`，核对自动、手动、公告触发的检查以及两个通道的缓存隔离。

## 使用历史预览版手动覆盖 0.x 或 1.x

使用带有 `Upgrade` 的安装器可以直接把已安装的旧版替换为 2.0 预览版。此操作需要用户确认，与自动更新分开。先退出启动器并备份存档、Mod 和配置。使用原账户和安装权限，安装器会复核原有的卸载登记、程序目录和本机版本，仅支持盘符路径下的完整 Inno 安装。未登记的绿色版、独立 Preview 及正式 2.x 不适用。

覆盖后使用原有数据和协议，更新仍由用户手动安装。需要还原时，重新运行原版本完整安装器并按需恢复备份。要保留两个版本，请选择独立的 `Setup` 安装器。

在干净的导出目录运行 `pwsh -NoProfile -File tools/build-installer.ps1 -LegacyUpgrade` 单独构建此变体。产物在 `publish/legacy-upgrade/setup`，不生成在线更新包或签名清单。

### 单文件安装器

三种安装模式由同一打包脚本构建。出包机需要 x64 MinGW-w64 的 g++ 和 windres，可以通过 `LAUNCHER_MINGW_BIN` 指定目录。只分发 `setup` 下的最终 EXE。`inno` 下的安装器是中间产物，直接启动它仍使用系统默认临时目录。

安装器入口的应用程序清单使用 requireAdministrator。打包时检查成品的 RT_MANIFEST 资源。双击后由 Windows 处理 UAC，取消则不进入向导。日常启动器的执行权限保持原样。安装完成后从开始菜单或快捷方式启动，避免客户端继承安装权限。

安装进程在 Windows 临时目录中建立仅管理员和 SYSTEM 可用的独立目录，必要时在 Program Files 下重试。入口校验内置安装器的 SHA-256，传递参数和退出码。退出后仅删除本次释放的文件和空目录。Inno 继续按原安装范围查找卸载登记。使用同一账户提权可保留原有的当前用户安装。若输入另一账户的管理员凭据，当前用户登记会切换到该账户，请核对提示的版本和路径。

## 从 1.x 升级到 2.0 正式版

1. 在所有旧入口保留 1.2.1.0 的签名清单及其 ZIP。已发布的早期客户端只比较通道和版本，误将 2.0 放进旧清单会让它们跳过 1.2.1。旧清单与新清单都需要在签发后 90 天内续签并验证。旧版发布脚本仅供 1.2.1.0 及以下使用，不自动删除历史安装包或 ZIP。
2. 1.2.1 先对排序最前的两个源请求同目录的 `manifest-v2.json`，每源限时 1.25 秒。首次跨版本清单使用既有 alpha 通道、schema 1、至少 2.0.0.0 的四段正式版本、相同运行时指纹和包含全部字体的完整应用 ZIP。新入口不存在或验证失败时回到旧清单。单独提供完整安装器，供运行时不匹配或自动更新失败时使用。
3. GitHub 的 `releases/latest/download/manifest.json` 也是旧入口。切换 Latest 时须同时提供 1.2.1.0 的清单与原 ZIP，2.0 使用独立清单和对应版本的 ZIP。先在所有可能排在前两位的源上核对下载和签名，再开放正式升级。回退时先撤下新清单，保留旧入口及在途下载所需的文件。

## 字体清单与离线演练

安装器与默认应用更新包均保留六个 TTF、六份 OFL 和三份 FONTLOG。构建脚本从发布目录计算各文件的相对路径、长度和 SHA-256，再独立读回应用 ZIP 核对。请将 `publish/font-inventory.json` 与对应版本、通道的正式构建归档在一起。该文件位于 `feed` 之外，不是受签名保护的更新指令。仅使用已验收的发行记录作为基线。

在受管临时任务中，给正常出包命令附加 `-FontBaseline <上一版本归档中的 font-inventory.json>` 可选做离线演练。同通道、版本严格递增、完整字体清单和所有文件摘要均一致时，才会在 `GTAVI_TMP` 单独生成 `offline-font-test-<版本>.zip`，仅省略六个 TTF，保留所有许可和变更记录。该测试包不签名，不写入更新源。基线缺失、格式异常或任何资源变化时保留完整应用包。当前构建缺少必需字体或许可时直接报错。

首个预览版仅手动安装。1.2.1 升级至正式版的入口始终保留包含字体的完整应用包。2.0.0 之后的正式版可在 PowerShell 7.5 工作区任务内显式传入 `-BuildFontPatch -FontBaseline <已验收的同渠道 2.x 字体清单>`。仅当全部条目未变，才另行生成 `font-patch-<四段版本>` 下的精简包与签名清单，保留全部许可文本。该目录不得直接覆盖 1.x 或首次升级的下载路径。

精简包采用 schema 2。签名覆盖六个字体的路径、长度和 SHA-256。客户端及助手在交接和应用前检查本机资源，失败时要求使用完整安装器。运行时指纹单独验证。旧客户端拒绝 schema 2。当前版本没有启用精简包在线分发。

离线测试入口为 `tests/font-payload/Run-Checks.ps1`，用 PowerShell 7.5 或更高版本和专用 `GTAVI_TMP` 运行。它复制仓库字体到隔离目录，不启动应用，不签名，不联网。

## 正式版

独立项目：`LauncherVI.Updates.csproj`，命名空间 `LauncherVI.Updates`。宿主如选用 `ProjectReference`，须在主工程排除 `Updates/**/*.cs` 的默认编译项，避免重复编译或引用。客户端不带会话 Cookie，请求头固定 `Accept-Encoding: identity`。只有 GitHub 直连及 ghproxy.net、gh-proxy.com 两条 Release 代理路线允许最多 4 跳 HTTPS 重定向，目标须使用默认端口且无用户信息。允许的目标主机为 `github.com`、`objects.githubusercontent.com`、`release-assets.githubusercontent.com`。代理路线也可跳转至原代理域名下的同仓库 Release 路径，不允许经重定向切换代理。节点地址与 RSA 公钥均编译进发行版信任配置（`Updates/trust.alpha.json`），不可来自网络或未受信任输入。

1. 生产默认嵌入 **8 个受信任 HTTPS 更新源**（`Updates/trust.alpha.json`）：
   - Cloudflare R2：`https://dl.ramirinko.top/launcher/manifest.json`（包位于 `packages/<file>`）
   - 官网主站：`https://vi.ramirinko.top/api/launcher/update/manifest.json`（包位于 `packages/<file>`）
   - 官网镜像：`https://vix.ramirinko.top/api/launcher/update/manifest.json`（包位于 `packages/<file>`）
   - 备用站 VI-CC：`https://vi.ramirinko.cc/api/launcher/update/manifest.json`（包位于 `packages/<file>`）
   - IP 直连：`https://156.233.227.16/api/launcher/update/manifest.json`（包位于 `packages/<file>`；只对此 IP 支持内置证书公钥指纹校验）
   - ghproxy.net：`https://ghproxy.net/https://github.com/YunxiRamito/LauncherVI/releases/latest/download/manifest.json`（包与清单同目录，和其他 GitHub 路线独立测速、独立回退）
   - gh-proxy：`https://gh-proxy.com/https://github.com/YunxiRamito/LauncherVI/releases/latest/download/manifest.json`（包与清单同目录，和其他 GitHub 路线独立测速、独立回退）
   - GitHub Releases：`https://github.com/YunxiRamito/LauncherVI/releases/latest/download/manifest.json`（包扁平位于同目录 `<file>`，由 `ResolvePackageUri` 自动适配）
2. 清单、程序集 `FileVersion` 和版本比较统一使用严格四段数值版本 `major.minor.build.revision`；正式标签 `X.Y.Z` 映射到 `X.Y.Z.0`，历史预发布标签 `X.Y.Z-alpha.N` / `X.Y.Z-rc.N` 映射到 `X.Y.Z.N`。
   - **1.2.1 过渡更新**　生产通道沿用历史名称 `alpha`。所有旧入口 `manifest.json` 始终保留 1.x 正式版（低于 `1.9.0.0`）和对应包，包括 GitHub latest。及时续签旧清单，避免超过 90 天有效期。不得向这些入口推送预览版或 2.x，旧客户端无法自行识别分流。
   - 从 `1.2.1.0` 起，先按测速或首选顺序读取同目录 `manifest-v2.json`，最多两个源，每源上限 1.25 秒。独立验签，仅接受同通道且版本为四段数字、至少 `2.0.0.0` 的正式包。未上线或校验失败时仍检查旧清单。下载和助手沿用原受信任源，预览版单独分发。
   - **自动测速模式（默认，`autoProbe: true`）**：`CheckAsync` 先对所有受信任源并发 `HEAD` 测速（总上限 3.5 秒，首个响应后保留 600ms 宽限窗口比较延迟），按延迟升序记录 `LastProbeResults` 并依次拉取验签，下载时优先使用实际提供有效更新清单的源，失败后再按测速顺序回退。
   - **固定源模式（`autoProbe: false`）**：用户在设置页关闭「自动测速」后，跳过全部 `HEAD` 探测直接请求选定的首选源（失败时仍按序自动回退其余受信任源），并在首个有效签名响应确认已是最新时立即结束。
3. `DownloadVerifiedAsync(release, stagingDirectory, ct)` 下载到受当前用户保护、与安装目录分离的工作目录。自动模式在测速可达的来源中参考同一网络会话近 10 分钟的实际吞吐量和上次传输成败，未采样时先使用提供有效清单的来源。固定模式保留用户选择的优先级。
   - 单源最多 15 分钟。连续 45 秒未收到响应或下一批数据时尝试其他受信任节点。同一次下载在切源时保留已写入的连续前缀。只有 206 的字节范围与已签名长度精确吻合时才追加。200 完整响应从头写入。范围不可用或拼接后摘要校验失败时，可在该源从头重试一次。
   - 最终文件必须通过签名清单的长度与 SHA-256 校验。取消、网络会话结束或所有来源失败会清理临时文件。仅在本次操作中续传，不跨重启复用未验证的文件。下载诊断记录来源标签、结果、请求偏移、暂存长度和耗时，不写入请求地址与凭据。
4. 宿主把 ExportSignedManifest() 的字节、release.FeedUri、已下载 ZIP 路径传给**从安装目录外运行**的受信任更新辅助进程；辅助进程使用相同内置公钥、源与通道，调用 VerifyConfiguredEnvelope(bytes, feedUri)。主进程及 InfoHost 等占用安装目录的进程应先退出。辅助进程调用 ApplyZipAsync(release, zipPath, installDirectory, installedVersion, confirmNewVersionStartedAsync, ct)。参数 installedVersion 必须由可信宿主从原安装确定，不能由远端提供。
5. 回调须启动新 exe，等待宿主自定义的有界健康握手（不要仅用 Process.Start 成功判断）。失败、异常或取消时，回调须先停止新进程并等待其释放 Windows 文件句柄，再返回 false 或抛出。事务返回备份目录（覆盖前被改写的原文件、以及被剪掉的旧布局目录都在里面）；不要在首次握手后立刻删除。若回滚被文件占用阻止，错误中保留备份路径；关闭占用进程后由运维恢复。仅对专用应用目录使用；账号、设置和用户数据不得存放在被替换的目录。

更新助手已接入设置页更新流程。发行包内只交付其 apphost、托管入口、依赖描述和 `LauncherVI.UpdateHelper.files`；.NET 文件与主程序位于同一目录。更新前按构建生成的清单把助手运行环境复制到安装目录以外的独立位置，不从远端另下助手。临时空间不足时停止，不先退出或删除当前安装。启动器健康确认和回滚逻辑保持独立于新包。仍不承诺停电时无缝恢复：覆盖过程中被改写的文件逐个原地替换，中途掉电会留下「部分文件是新版」的状态；备份目录保留以便恢复。

在 Windows 仓库根目录运行 `pwsh -NoProfile -File tools/Test-InstalledRuntime.ps1 -Configuration Release`，复现 CI 的[热更新包与回滚检查](../docs/development/verification.md#热更新包与回滚)。已有 x64 发布目录时，可用 `dotnet run --project tests/shared-updater/SharedUpdaterChecks.csproj -c Release -- <包目录>` 运行小型模拟包用例。两种方式均不打开启动器主界面。

更新清单、签名、八源测速、固定源回退、代理与直连来源归属、重定向白名单测试使用锁定的 .NET 8 SDK（`8.0.425`），运行 `dotnet run --project Updates/test/UpdateChecks.csproj -c Release -- <项目内专用临时目录>`。

通过 127.0.0.1:7890 查阅 [Velopack](https://github.com/velopack/velopack) 的安装、更新和重启边界，并参考本机 Dafeiyu-Go 的 UpdateMetadataReader、UpdateSupport、InstallerUpdateService。未引入 Velopack 包，也未复用 Dafeiyu-Go 的未签名回退路径。

## 包的分工（app-only zip）

`LauncherVI-Setup-<ver>.exe` 是**完整自包含** payload（.NET 运行时 + Windows App SDK + 启动器），首次安装靠它。
`LauncherVI-<ver>.zip` 是**自更新包，不带运行时**：只有启动器自己的文件（exe/dll、插件、资源、InfoHost 自身、更新助手、脚本）。分类表在 `tools/LauncherPayload.ps1`；两边都不沾的文件会让构建失败，避免更新包悄悄漏文件或带着几百 MB 运行时。

因此：

- **覆盖式应用**：`ApplyZipAsync` 只写 zip 里有的文件，内容相同的直接跳过（运行时文件的 mtime 不会被刷新），zip 里没有的东西（运行时、SDK、用户自己拖进来的插件）原地留着。内容不同的文件覆盖前先备份，回滚时按备份还原并删掉这次新建的文件/目录。
- **运行时指纹**：清单里有 `runtime` 字段（`net=<coreclr 版本>;winui=<WinUI 版本>;sdk=<Windows SDK 投影版本>`，见 `UpdateRuntimeIdentity`）。客户端与助手都拿它比对本机运行时；不一致就拒绝 zip 覆盖（`UpdateRuntimeChangedException` / 助手退出码 66），提示用户走安装包。运行时版本一变就必须换安装包，这是硬约束。
  - **WinUI 的语言差异**　2.0.0 至 2.0.0.2 包含同一套 WinUI。Windows 读取美式英语资源时返回 `3.1.8.2607`，读取简中、繁中或日语资源时返回 `3.1.8.2503`。客户端和助手核对主 DLL 及中英文资源的长度与 SHA-256，打包端核对全部 87 个文件。仅在对应检查通过后，才按已签名的 `3.1.8.2503` 生成指纹。清单比较仍要求完全一致。
  - **已有安装**　旧客户端在下载和交接前会运行它自己的版本检查。若它已因上述差异拒绝更新，需先用含修复的完整安装包覆盖安装一次。请勿手动替换 DLL、删除语言文件或修改签名清单。
- **旧布局清理**：`LegacyRemovedDirectories`（当前是 `info-host`）在覆盖时整体移到备份目录；安装器另有 `[InstallDelete]` 负责覆盖安装时清掉它。

旧客户端（0.2.1.3 及以前）没有指纹校验：它们拿到 app-only zip 会整目录替换，但新 exe 起不来，健康握手失败会触发回滚，安装目录保持原样。也就是说这类包不会把旧客户端变砖，只是它们更新不上，需要走安装包。
