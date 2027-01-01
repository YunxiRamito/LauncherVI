# MainWindow 分片职责清单

按 28H 工作树复核。每个文件名省略 MainWindow. 前缀和 .cs 后缀。首列为主要协作模块，跨模块操作仍由各自的写入方处理。表中列出复查入口，不能据此推断每个分支均已通过运行验证。

|模块|视图职责|复查入口|分片|
|---|---|---|---|
|Core|窗口布局、焦点、导航和快捷键|ShellPage、ProtocolRequests 与窗口生命周期|[Shell](../../src/MainWindow/MainWindow.Shell.cs)、[SettingsNavigation](../../src/MainWindow/MainWindow.SettingsNavigation.cs)、[Shortcuts](../../src/MainWindow/MainWindow.Shortcuts.cs)、[FocusDiagnostics](../../src/MainWindow/MainWindow.FocusDiagnostics.cs)、[CornerRadii](../../src/MainWindow/MainWindow.CornerRadii.cs)、[Sizing](../../src/MainWindow/MainWindow.Sizing.cs)、[CommandPalette](../../src/MainWindow/MainWindow.CommandPalette.cs)、[CommandPaletteIndex](../../src/MainWindow/MainWindow.CommandPaletteIndex.cs)、[CommandPaletteSources](../../src/MainWindow/MainWindow.CommandPaletteSources.cs)、[Protocol](../../src/MainWindow/MainWindow.Protocol.cs)|
|Core|窗口装配、托盘、首页与界面过渡|ModuleManager、TrayLifetime 和 DeferredExit|[xaml](../../src/MainWindow/MainWindow.xaml.cs)、[Tray](../../src/MainWindow/MainWindow.Tray.cs)、[Render](../../src/MainWindow/MainWindow.Render.cs)、[HomeMotion](../../src/MainWindow/MainWindow.HomeMotion.cs)、[Horizon](../../src/MainWindow/MainWindow.Horizon.cs)、[Wordmark](../../src/MainWindow/MainWindow.Wordmark.cs)、[WordmarkEntrance](../../src/MainWindow/MainWindow.WordmarkEntrance.cs)|
|Account|账号授权、头像、榜单和遥测展示|SignInFlow、WindowAccount、ScoutConsentSession|[Account](../../src/MainWindow/MainWindow.Account.cs)、[AccountSettings](../../src/MainWindow/MainWindow.AccountSettings.cs)、[AvatarMenu](../../src/MainWindow/MainWindow.AvatarMenu.cs)、[RankBadges](../../src/MainWindow/MainWindow.RankBadges.cs)、[Telemetry](../../src/MainWindow/MainWindow.Telemetry.cs)、[ScoutFeedback](../../src/MainWindow/MainWindow.ScoutFeedback.cs)|
|Connection|联网状态与在线人数|OnlineTransitions、OnlineRecheck、PresenceRefresh|[OnlineStatus](../../src/MainWindow/MainWindow.OnlineStatus.cs)、[GreetingProfile](../../src/MainWindow/MainWindow.GreetingProfile.cs)|
|GameLaunch|启动进度、会话、诊断、恢复与退出|LaunchRequest、LaunchAvailability、GameLaunchFlow、GameRunCoordinator、GameExitCoordinator|[GameDirectory](../../src/MainWindow/MainWindow.GameDirectory.cs)、[GameSettings](../../src/MainWindow/MainWindow.GameSettings.cs)、[Larp](../../src/MainWindow/MainWindow.Larp.cs)、[Launch](../../src/MainWindow/MainWindow.Launch.cs)、[LaunchDiagnostics](../../src/MainWindow/MainWindow.LaunchDiagnostics.cs)、[LaunchProgress](../../src/MainWindow/MainWindow.LaunchProgress.cs)、[LaunchRecovery](../../src/MainWindow/MainWindow.LaunchRecovery.cs)、[LaunchShelf](../../src/MainWindow/MainWindow.LaunchShelf.cs)、[Preflight](../../src/MainWindow/MainWindow.Preflight.cs)、[SeriesS](../../src/MainWindow/MainWindow.SeriesS.cs)、[CrashDumpCleanup](../../src/MainWindow/MainWindow.CrashDumpCleanup.cs)、[ShaderCleanup](../../src/MainWindow/MainWindow.ShaderCleanup.cs)、[OldShaders](../../src/MainWindow/MainWindow.OldShaders.cs)、[Notifications](../../src/MainWindow/MainWindow.Notifications.cs)|
|GameLaunch|联机页面、服务器菜单和白名单表单|MultiplayerSession、MultiplayerSetup、MultiplayerLaunch|[Multiplayer](../../src/MainWindow/MainWindow.Multiplayer.cs)、[MultiplayerActions](../../src/MainWindow/MainWindow.MultiplayerActions.cs)、[MultiplayerAccess](../../src/MainWindow/MainWindow.MultiplayerAccess.cs)|
|GameLaunch|联机目录、详情与选服状态展示|MultiplayerSession、MultiplayerDirectory|[MultiplayerDirectory](../../src/MainWindow/MainWindow.MultiplayerDirectory.cs)、[MultiplayerPresentation](../../src/MainWindow/MainWindow.MultiplayerPresentation.cs)|
|Theme|联机海报、官方服宣传片与探索预览|MultiplayerPoster、MultiplayerPlayback、MultiplayerPreview|[MultiplayerOfficialMedia](../../src/MainWindow/MainWindow.MultiplayerOfficialMedia.cs)、[MultiplayerPreview](../../src/MainWindow/MainWindow.MultiplayerPreview.cs)|
|Save|选档浮层、软盘角标和云备份确认|ContinueSave、CloudSaveSession、存档选择与备份服务|[CloudSaves](../../src/MainWindow/MainWindow.CloudSaves.cs)、[ContinueSave](../../src/MainWindow/MainWindow.ContinueSave.cs)、[SaveBadge](../../src/MainWindow/MainWindow.SaveBadge.cs)|
|Repository|仓库选择、图标、目录和端口更新|RepositoryIcons、CustomRepositoryLookup、RepositoryConfigurationRefresh、PortUpdateBatch|[Content](../../src/MainWindow/MainWindow.Content.cs)、[CustomRepository](../../src/MainWindow/MainWindow.CustomRepository.cs)、[Icons](../../src/MainWindow/MainWindow.Icons.cs)、[PortUpdates](../../src/MainWindow/MainWindow.PortUpdates.cs)|
|Plugin|插件会话、扩展和桥接确认|PluginLaunchCoordinator、ModStatusQuery 与宿主工作进程|[PluginSession](../../src/MainWindow/MainWindow.PluginSession.cs)、[PluginExtras](../../src/MainWindow/MainWindow.PluginExtras.cs)、[PluginBridge](../../src/MainWindow/MainWindow.PluginBridge.cs)|
|Widgets|首页布局、组件和覆盖层|PluginRescan 隔离热加载通知，Plugin、Widgets、Mod 和 Workshop 各自启动，DashboardRefresh 管理刷新|[HomeCanvas](../../src/MainWindow/MainWindow.HomeCanvas.cs)、[DashboardCards](../../src/MainWindow/MainWindow.DashboardCards.cs)、[DashboardCards.Offline](../../src/MainWindow/MainWindow.DashboardCards.Offline.cs)、[Overlay](../../src/MainWindow/MainWindow.Overlay.cs)、[FramePreview](../../src/MainWindow/MainWindow.FramePreview.cs)|
|Widgets|数据库、估算和建议视图|ScoutSummarySession、ScoutServerSession、EstimateSession 与 Account 生命周期|[Database](../../src/MainWindow/MainWindow.Database.cs)、[DatabaseFps](../../src/MainWindow/MainWindow.DatabaseFps.cs)、[DatabaseServers](../../src/MainWindow/MainWindow.DatabaseServers.cs)、[PersonalReports](../../src/MainWindow/MainWindow.PersonalReports.cs)、[Recommendations](../../src/MainWindow/MainWindow.Recommendations.cs)、[RecommendedGraphics](../../src/MainWindow/MainWindow.RecommendedGraphics.cs)|
|Theme|主题、皮肤和编辑器交互|SkinEditorSession、ThemeCatalogSession、LauncherSceneSync、外观会话|[Appearance](../../src/MainWindow/MainWindow.Appearance.cs)、[Themes](../../src/MainWindow/MainWindow.Themes.cs)、[SkinEditor](../../src/MainWindow/MainWindow.SkinEditor.cs)、[SkinEditor.Input](../../src/MainWindow/MainWindow.SkinEditor.Input.cs)、[SkinEditor.Tools](../../src/MainWindow/MainWindow.SkinEditor.Tools.cs)、[SkinHome](../../src/MainWindow/MainWindow.SkinHome.cs)、[SkinIcon](../../src/MainWindow/MainWindow.SkinIcon.cs)、[SkinLayout](../../src/MainWindow/MainWindow.SkinLayout.cs)、[SkinMotion](../../src/MainWindow/MainWindow.SkinMotion.cs)、[SkinPresentation](../../src/MainWindow/MainWindow.SkinPresentation.cs)、[SkinSurfaces](../../src/MainWindow/MainWindow.SkinSurfaces.cs)|
|Core|首次启动与主题选择|目录草稿、WelcomeThemeBatch 与偏好提交|[Welcome](../../src/MainWindow/MainWindow.Welcome.cs)、[WelcomeDirectory](../../src/MainWindow/MainWindow.WelcomeDirectory.cs)、[WelcomeThemePicker](../../src/MainWindow/MainWindow.WelcomeThemePicker.cs)|
|Update|公告、任务列表、版本与更新对话|NoticeSession、UpdateSelection、StartupUpdateCheck 与 UpdateInstall|[Notices](../../src/MainWindow/MainWindow.Notices.cs)、[RequiredUpdate](../../src/MainWindow/MainWindow.RequiredUpdate.cs)、[Tasks](../../src/MainWindow/MainWindow.Tasks.cs)、[TitleUpdates](../../src/MainWindow/MainWindow.TitleUpdates.cs)、[UpdateCoordinator](../../src/MainWindow/MainWindow.UpdateCoordinator.cs)、[UpdateDemo](../../src/MainWindow/MainWindow.UpdateDemo.cs)、[Updates](../../src/MainWindow/MainWindow.Updates.cs)|
|AI|助手入口和上下文展示|助手会话、工具操作与用户确认|[AiContext](../../src/MainWindow/MainWindow.AiContext.cs)、[AiEntry](../../src/MainWindow/MainWindow.AiEntry.cs)、[AiExtras](../../src/MainWindow/MainWindow.AiExtras.cs)、[AiIssueFollowUps](../../src/MainWindow/MainWindow.AiIssueFollowUps.cs)|

## 窗口职责与回归入口

以下目录相对 tests。专项检查验证对应模块，完整游戏路径另列在计划表 3C。

|窗口分组|检查重点|回归入口|
|---|---|---|
|布局、导航和快捷键|协议路由和过期请求|launch-actions、module-isolation|
|窗口装配和托盘|重复退出、托盘释放、清理出错|module-isolation、verify-startup.ps1 的 TrayExit|
|账号|续期、同 UID 重登、偏好与退出|account-session、scout-telemetry|
|联网状态|离线取消、迟到响应|module-isolation、connection-smoke|
|启动和退出|准入、前置条件、部署、退出与恢复|launch-preflight、launch-actions、game-exit、launch-recovery|
|存档|继续游戏资格、云备份、恢复|engine-operations、game-exit|
|仓库|图标迟到、批量更新和目录切换|module-isolation、repository-builds|
|插件|工作进程超时、崩溃和回收|plugin-manifest/host|
|首页和覆盖层|切换期间刷新、异常接收方和关闭|module-isolation、verify-startup.ps1 的 RemoteOverlay|
|统计和建议|估算重入、迟到响应和报告|module-isolation、personal-reports|
|主题和编辑器|预览取消、编辑冲突和动效|skin-editor、skin-motion、skin-layout|
|首次启动|目录与偏好提交|settings-commit、settings-upgrade|
|公告和更新|更新所有权、对话释放和公告状态|module-isolation、launcher-notices、update-notes|
|助手|会话上下文、旧缓存审批与撤权|ai-v2-context、launch-actions|

### 启动链复查

MainWindow.Launch.cs 将选择交给 LaunchRequest.AdmitAsync。GameLaunchFlow 管理尝试，LaunchPrerequisites.RunAsync 决定检查顺序，LaunchInstallation.EnsureAsync 负责安装与部署，窗口更新下载按钮和进度。GameRunCoordinator.LaunchAsync 接收恢复确认、存档确认、插件启动和退出观察回调。GameExitCoordinator.WatchAsync 驱动退出流程，云备份通过 Save 生命周期执行。

游戏结束后，GameExitCompletion 决定是否退出。窗口绑定设置、备份、恢复与退出回调，通过 GameBackupDialog 收集同步失败后的选择。Save 持有账号、存档范围、内容指纹和重试资格。通知客户端为每个提示返回关闭任务。某局的上传或提示结束不能关闭下一局，用户重新打开窗口会取消本次自动退出。实现入口见[模块职责表](module-architecture.md)。

复核间接调用时，需追踪传给上述服务的委托。28G 中 LaunchInstallation 在通知选择器前更新 LaunchSelectionGuard，通知后再次校验。28H 中 GameExitRetry.Prepare 保留原备份会话，重启后的退出观察器接收该会话。仅检查入口方法无法证明回调中没有业务写入。

## 自动复核范围

运行 `dotnet run --project tests/module-isolation` 会核对清单与 src 下的 MainWindow 文件和分部类。新增、移动或删除分片时同步维护上表。检查使用测试项目的 Roslyn 依赖，覆盖可解析的文件、目录、进程和 HTTP 客户端调用，另查直接调用设置会话 Save。测试内有跨行调用、类型别名及同名视图属性样例。

检查使用默认预处理符号和运行时程序集，未加载完整 WinUI 工程。条件编译分支、未解析符号和经业务接口间接触发的操作仍需人工审计。业务决策归属、生命周期与失败隔离应结合模块测试和实窗回放复核。

构建后运行以下命令，读取实际产物的元数据及指令，检查 MainWindow 和嵌套类型，包括闭包和异步状态机。独立命令不加载或执行启动器。测试自身包含异步文件调用反例。

```powershell
dotnet run --project tests/module-isolation -c Debug -- --window-assembly bin/Debug/net8.0-windows10.0.22621.0/win-x64/LauncherVI.dll
```

此项针对编译后的直接调用，覆盖文件、目录、网络客户端、部分进程操作、设置保存、组件安装和本地仓库校验。统计按类型名和方法名去重。它无法证明委托的最终目标、反射调用、泛型类型实例的成员和间接业务决策的归属。未编入该配置的路径需要其他配置单独复验。
