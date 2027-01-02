# Core 与十二个业务模块

[开发总规范](README.md) · [架构与代码](architecture.md) · [验证方法](verification.md) · [迁移进度](module-isolation-plan.md)

Launcher VI 的新功能、修复和重构都按这张图确定归属。Core 提供共同能力。十二个业务模块处于同一层级，分别拥有自己的规则、状态与写入入口。图中名称表示职责。部分业务规则已独立编译，窗口、设置页和部分引擎代码仍共享主程序集。

```text
LauncherVI
└── Core 主干
    ├── 模块管理器
    ├── 生命周期管理
    ├── 事件分发
    ├── 异常隔离
    ├── 服务契约
    ├── 日志与健康监控
    │
    ├── Account       账号模块
    ├── GameLaunch    游戏启动模块
    ├── Save          存档模块
    ├── Workshop      工坊模块
    ├── Mod           Mod 模块
    ├── Repository    仓库模块
    ├── Theme         主题模块
    ├── Plugin        插件模块
    ├── Update        更新模块
    ├── AI            AI 模块
    ├── Connection    连接模块
    └── Widgets       小组件模块
```

## Core 提供什么

| 能力 | 接入点 | 约束 |
| --- | --- | --- |
| 模块管理器 | [ModuleManager、ModuleId](../../src/Core/ModuleManager.cs) | 每个窗口创建一个管理器。十二个身份各有独立作用域。`Core` 仅供窗口外壳和公共基础设施使用。 |
| 生命周期管理 | [ModuleLifetime](../../src/Core/ModuleLifetime.cs) | 在 UI 线程登记启动项和关闭动作。同一模块内启动名唯一。请求停止即拒绝新工作，关闭按登记顺序逐项释放，重复关闭安全。 |
| 事件分发 | [ModuleEvent&lt;T&gt;](../../src/Core/ModuleEvent.cs) | 在窗口线程发布类型明确的通知。同一事件在回调中再次发布时，先完成当前一轮，再按发布顺序分发。接收方以发布时的订阅为准，关闭后自动解绑并跳过排队中的回调。跨线程发布者先切回所属窗口。 |
| 异常隔离 | `Start`、`TryRun`、`RunAsync`、`Cleanup` | 逐个隔离可选步骤和订阅者。必需依赖失败时停止当前操作，保留失败原因与回退路径。业务层负责区分用户取消、超时和失败。 |
| 服务契约 | [IModuleCompletion](../../src/Core/ModuleContracts.cs)、[PublishedSnapshot](../../src/Core/PublishedSnapshot.cs) | 只传所需能力。已启动的进程在关闭时仍要观察退出和释放资源。专属请求、结果和接口与所属业务一起维护。 |
| 日志与健康监控 | [ModuleFault、ModuleHealth](../../src/Core/ModuleContracts.cs) | 记录模块、固定操作名和异常类型。快照包含成功启动项数、失败次数及最近一次故障。窗口关闭时汇总有故障的模块。禁止把参数、账号、路径或异常正文拼入操作名。 |

Core 不引用 WinUI、窗口、引擎或具体业务实现。应用装配层创建服务，窗口保存控件、处理焦点和导航、收集确认并显示结果。业务模块只获得自己需要的能力。避免传入整个窗口或使用全局服务查找。

## 业务归属和现有目录

| 模块 | 负责的决策与写入 | 从这里开始 |
| --- | --- | --- |
| Account | 登录、续期、退出和账号偏好。联机授权跟随同次登录续期。请求绑定登录会话与线路，迟到响应不能覆盖新选择。 | [Account](../../src/Account/)、[账号客户端](../../src/Shared/LauncherAccountClient.cs) |
| GameLaunch | 启动预检、部署与编译顺序、可选组件、内存清理、进程交接、采样、停止、退出和重试。预编译只提示内存余量，实际启动按设置决定是否申请清理。准备中断后仍跟踪已启动的游戏，按进程的实际结果记录退出。管理联机选择、SixM 文件对与启动前复查。正常结束时依照设置和用户操作决定是否等待本局上报、备份与提示关闭后退出。 | [启动流程](../../src/Launch/GameLaunchFlow.cs)、[组件批次](../../src/Launch/OptionalExtraBatch.cs)、[指定构建配置](../../src/Launch/RepositoryConfiguration.cs)、[内存策略](../../src/Engine/LauncherMemoryCleanup.cs)、[单次启动](../../src/Launch/LaunchMemory.cs)、[联机](../../src/Launch/MultiplayerSession.cs)、[运行采样](../../src/Launch/GameRunSampling.cs)、[退出流程](../../src/Launch/GameExitFlow.cs)、[退出决策](../../src/Launch/GameExitCompletion.cs) |
| Save | 存档组、首页选档、本地与云端备份、恢复和按账号授权。首页仅读取运行目录，选择只登记待激活项。在线启动前校对最新进度，确认替换后复用启动租约执行单槽事务并重建基线。正常退出后只处理本次变化的最新槽。重试需复核账号、版本、目录及原进度。 | [Save](../../src/Save/)、[启动校对](../../src/Save/CloudSaveLaunch.cs)、[备份会话](../../src/Save/CloudSaveSession.cs)、[LauncherSaves](../../src/Engine/LauncherSaves.cs)、[云存档客户端](../../src/Shared/LauncherCloudSaveClient.cs) |
| Workshop | 工坊分发、安装登记、依赖、传输、升级和卸载。按发布清单核对组件权限，更新前由 Mod 识别应保留的玩家配置。负责 Ursa v1 升级和 v2 切换时的文件归属、冲突与隔离。Ursa 授权检查随工坊会话结束，Mod 页只读取状态。接收方刷新失败不得改变已完成的检查或安装结果。 | [模组包部署](../../src/Workshop/LauncherWorkshopStore.Packs.cs)、[Ursa 授权](../../src/Workshop/UrsaLicenseSession.cs)、[检查与进度](../../src/Workshop/WorkshopUpdateNotifications.cs)、[安装通知](../../src/Workshop/WorkshopInstallNotifications.cs)、[设置页订阅](../../src/Settings/SettingsPane.WorkshopBindings.cs) |
| Mod | Mod 的启停、配置、目标归属、合并与冲突处理。多个设置入口共用同一配置会话和文件校验。 | [Mod](../../src/Mod/)、[菜单绑定](../../src/Workshop/ModMenu.Bindings.cs)、[文件合并](../../src/Engine/LauncherModMerge.cs) |
| Repository | 端口目录、版本、契约、安装登记与部署。向启动流程返回已核对的构建。 | [Repository](../../src/Repository/)、[部署](../../src/Engine/RepositoryDeployment.cs) |
| Theme | 外观、主题包、播放与预览。主题目录、选中包的身份和安装事务由 Theme 校验。工坊提供当前可用性和确认过的升级目标。联机海报和播放器只管理展示，切页后释放。窗口按本次操作提交变更，MCP 提交前核对读取版本。先替换主文件，成功后才轮换备份。 | [主题目录](../../src/Theme/LauncherThemeCatalog.cs)、[首次引导选择](../../src/Theme/WelcomeThemeSelection.cs)、[主题安装](../../src/Theme/ThemePackageInstall.cs)、[外观会话](../../src/Theme/LauncherAppearanceSession.cs)、[共享写入](../../src/Settings/LauncherAppearance.Commit.cs)、[外观绑定](../../src/MainWindow/MainWindow.Themes.cs)、[联机预览](../../src/Theme/MultiplayerPreview.cs) |
| Plugin | 插件发现、授权、加载、事件、独立进程通信和卸载。维护公开扩展契约。 | [Plugins](../../src/Plugins/)、[PluginApi](../../LauncherVI.PluginApi/) |
| Update | 启动器更新发现、下载、验签、安装交接与回滚。手动与后台下载在交接前复核网络会话。端口和工坊仍各自决定版本及安装规则。 | [包传输](../../src/Updates/UpdatePackageTransfer.cs)、[更新库与助手](../../Updates/) |
| AI | 对话、工具参数、权限与输出裁剪。工具操作复用目标模块的同一写入入口和确认规则。 | [Ai](../../src/Ai/)、[MCP](../../src/Mcp/) |
| Connection | 公共服务器目录可读镜像，受限连接与白名单申请仅走主站。媒体只从受信站点匿名限量读取。网络状态、来源选择、离线切换和网络会话取消。工具写入核验通过后才切换本进程的代理。窗口重载只读配置，不推进备份。 | [联机请求](../../src/Connection/MultiplayerClient.cs)、[媒体下载](../../src/Connection/MultiplayerMediaClient.cs)、[连接设置](../../src/Connection/LauncherConnectionSettings.cs)、[网络会话](../../src/Connection/OnlineOperation.cs) |
| Widgets | 小组件的实例、布局、显示状态和交互，包括内置弹幕。插件提供的小组件仍由 Plugin 核对加载权限。 | [Widgets](../../src/Widgets/)、[内置弹幕](../../plugins/com.launcher.danmaku/src/)、[主页绑定](../../src/MainWindow/MainWindow.HomeCanvas.cs) |

目录名可沿用现有拼写。新增逻辑优先放进负责的模块。旧实现按实际改动迁移，保留设置格式、路径保护、授权提示和失败补偿。仅拆分 `partial` 文件无法建立独立的状态所有权。

## 独立编译的业务规则

[程序集工程](../../src/Assemblies/)直接编译所属业务目录中的源码。宿主排除同一批源文件，只通过项目引用使用它们。窗口、账号会话和操作取消仍由原模块管理。

| 程序集 | 独立编译的内容 | 保留在宿主的边界 |
| --- | --- | --- |
| LauncherVI.Workshop | 工坊兼容清单验签、刷新和防回退 | 缓存位置和日志注入 |
| LauncherVI.Multiplayer | 服务器目录、连接契约、公告与媒体解析、联机环境校验 | 网络请求、登录、部署及启动会话 |
| LauncherVI.CloudSave | 云存档格式、槽位、元数据和文件摘要校验 | 账号代际、凭据续期、HTTP 传输及本地存档事务 |
| LauncherVI.Repository | 端口识别、版本名与发布标签解析 | 目录、最低启动器版本、安装与部署判定 |

这些库只依赖 .NET，使用各自程序集的版本，构建路径和宿主提交号不会写进 DLL 的版本标识。将已有源码移入这些库时，同步修改库项目、[宿主排除项](../../LauncherVI.csproj)和应用包清单。保留旧源文件路径可让既有的独立用例继续编译同一实现。执行 [编译后检查](../../tests/module-isolation/CompiledWindowChecks.cs) 时，请传入应用输出目录中的 LauncherVI.dll，并保留同目录的四个库文件。

## 每次改动如何接入

1. **先找写入方。** 在 PR 说明由哪个模块决定结果，哪些页面、插件或工具会触发操作。各入口独立核对权限，最终调用同一实现。若要改变模块划分，同步更新本表、`ModuleId` 和边界测试。
2. **区分请求和通知。** 需要返回成功、失败或取消时，直接调用可取消的服务。已经发生的变化可以发布通知。使用只读结果或快照，避免把控件和可变的业务对象交给订阅者持有。
3. **明确任务何时失效。** 在异步操作开始时记住会话、目标和取消信号。切换账号、来源、游戏进程或安装版本后，在重试、写入和刷新界面前再次核对。已经提交的工作由原持有方收尾。
4. **验证故障只影响所属操作。** 单独回放正常、失败、取消、关闭、重入和迟到结果。跨模块通知交换出错方与接收顺序。运行 [模块隔离检查](../../tests/module-isolation/) 及改动所需的专项，明确区分模拟回放、桌面实测和真实游戏验证。

例如，工坊完成检查后，[设置页](../../src/Settings/SettingsPane.WorkshopBindings.cs) 让更新中心、Mod 和插件页分别接收快照，[标题栏](../../src/MainWindow/MainWindow.TitleUpdates.cs) 只读取数量。任一接收方出错，其他页面仍可刷新。配置保存则直接进入 [ModConfigSession](../../src/Mod/ModConfigSession.cs)，由它核对安装和文件身份后返回明确结果。

## 隔离的限制

默认由宿主渲染声明式组件。已启用的代码插件各用独立工作进程。工作进程失联时回收该实例，禁止自动切换至进程内执行。进程隔离用于控制故障影响范围，无法提供完整安全沙箱。

内置弹幕是系统小组件。[主项目](../../LauncherVI.csproj)直接编译弹幕源码并嵌入设置定义。[插件宿主](../../src/Plugins/LauncherPluginHost.cs)在主进程创建组件，复用设置存储和服务接口。弹幕没有独立进程隔离，初始化和卸载应避免阻塞 UI 线程。保留标识 `com.launcher.danmaku`，拒绝从磁盘加载同名插件或旧版 DLL。

设置 `LAUNCHER_VI_DECLARATIVE_ONLY=1` 或插件设置读取失败时，[启动策略](../../src/Plugins/PluginStartupPolicy.cs) 只允许声明式入口。初载、重载和热替换均须执行同一检查。

[插件宿主](../../src/Plugins/LauncherPluginHost.cs) 在用户确认风险、重启并通过身份授权核对后，允许指定插件在自己的工作进程中提前启动 WinUI。此时插件构造、初始化和组件枚举均在子进程 UI 线程执行。授权缺失、损坏或撤销时使用默认隔离路径。兼容模式会增加资源开销，无法支持直接修改启动器对象或依赖宿主内存地址的插件。插件仍可访问当前用户有权访问的文件。
