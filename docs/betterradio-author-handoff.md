# Better Radio 与 Launcher VI 联调说明

## 一、发给作者的话

新版小助手已经接上了。我们用工坊安装的电台试过，之前扫码登录的账号可以继续用，首页能看到真实头像、昵称和当前按键。点 F3 能打开改键窗口，取消后还是 F3。这次保留了玩家原来的按键。实际保存后进游戏能不能用新按键打开面板，还需要一起试。

这版先按下面的方式配合。

1. 小助手跟着测试小组件安装，玩家仍可只装电台。第一次登录可以从卡片扫码。已有账号不会被覆盖，登录过期时请在游戏里重新登录。
2. 玩家在游戏外点卡片上的按键就能改键，下次启动游戏生效。如果期间游戏已经启动，或玩家切换了安装位置，就先停下。如果别处已改过按键，先显示最新结果，让玩家重新确认。
3. 游戏启动前，启动器最多等三秒，让助手把账号资料保存好并退出。等不到确认，游戏照常启动，卡片会提示联动还没准备好。我们不会强行结束音乐进程。

只装电台的玩家会在管理页看到小组件提示，仍然可以单独用电台。只装了小组件的玩家可以从卡片直接打开电台的安装窗口，选好位置再确认。

工坊这边已经补了更新前的文件占用检查和失败恢复。卸载旧记录时会核对文件现在归谁。玩家移走了唯一的电台文件，只要安装记录还在、能找到同版安装包，就可以在卡片里确认修复。文件恢复后还需要进游戏检查 F3 和播放。

我们发现启动器受系统权限限制时，小助手能连上，但读不到账号资料。改用普通用户权限就恢复了。后面希望能指定单独的测试资料目录，方便双方在不碰日常账号和按键的情况下验证手机授权、首次进游戏免重复扫码、改键和旧版升级。切号、会员、歌单和点播等你那边开放后再一起试。

## 二、开发与验收

### 版本与交付

- 按 JSON IPC v1 草案 0.2 开发。工坊 Mod ID 为 `better-radio`，配套插件 ID 为 `com.betterradio.quick`。插件要求 Launcher VI PluginApi v10，独立分发，未捆绑进启动器。仅在工坊审核并上架插件后，才给 Mod 设置 `"companionPlugins": ["com.betterradio.quick"]`。
- 小组件 2.1.0 仅信任已核对来源的 Windows x64 内测助手 0.1.0-test.2，未签名。只从宿主登记的插件根目录启动 `bridge/BetterRadio.Launcher.exe`，核对固定长度、SHA-256 和握手版本。拒绝重解析点，限制子进程继承的句柄。缺少或校验失败时保留安装、管理和修复操作。升级或回退时需成套替换小组件及助手。测试助手和二进制包不入库。
- 助手使用 Windows 用户的实际资料目录。这个版本沿用 2.0.3 单账号存储，不提供新增的 DPAPI 加密。插件不读取或替换 `session.json`，不访问游戏内部管道、不操作 Cookie，不直接写热键或默认歌单文件。低完整性下可能得到 profileState=unknown 和 STORAGE_ERROR。
- `IBetterRadioClient` 隔离 transport，`BetterRadioIpcClient` 接收已建立的可信输入输出流。UTF-8 JSON 按 LF 分帧，含行尾最多 262144 字节，逐条请求，UUID 对应响应。先 `hello` 校验版本、能力和登录意图。超时、格式异常或 ID 不符时关闭连接，写操作不自动重放。

### 状态与安全边界

- `IModBridgeService` 只在本机提供安装路径、安装标识、仓库、版本、构建、启用状态、占用和修复能力。新安装写入 UUID，旧记录使用已有信息派生稳定标识。目标冲突时停用修复。游戏进程必须与受跟踪的实际可执行文件匹配。传给助手的 `target` 仅含 installId、repo、version、buildId、gamePid。
- `ILaunchHandoffObserver` 在创建游戏进程前异步释放资源，所有观察者共享 3 秒。关闭 stdin，排空 stdout 与 stderr，确认进程退出码为 0。超时后继续等待退出，禁止强杀或并行拉起第二个助手。单独的进程退出检查不能代替游戏侧资料锁和免扫码验收。
- 首次通过 observe 查询状态。宿主确认未运行游戏且没有检测到相关外部进程时，才允许 offline 读取账号并按能力首次扫码。attached 须有可信 PID，本次只读。前台每 5 秒刷新。普通失焦保留扫码弹窗，最小化或关闭则释放。卡片不向第三方画布暴露账号操作。
- 登录直接绘制 qrRows 点阵，按 pollAfterMs 查询。scanned 和 verifying 都不能当成已登录。取消和确认竞争时以引擎终态为准，再读取当前账号。切换、退出和移除需明确确认。VIP 数据不可用时不推断会员类型。
- test.2 的 observe、attached 只提供 hello 和 get_status。offline 另外提供 get_account、login_qr、poll_login、cancel_login、get_hotkey、set_hotkey。未找到当前启用的有效安装时，仅保留工坊安装或管理入口。账号头像来自 account.avatarUrl，限指定网易云 HTTPS 图片地址。宿主不带 Cookie，逐跳检查重定向，加载失败显示昵称首字。仅时间戳变化时保留离线卡片。
- get_hotkey 读取当前 vk 和 label。扫码和改键互斥。提交前重新检查安装和游戏进程，set_hotkey 传 expectedVk 和 vk。成功需 applies=next_launch，且回读的 vk 与请求和应答一致。SETTINGS_CHANGED 时尝试重新读取，不重发写入。延迟、超时或回读不一致时不宣称已保存。
- 默认歌单计划由引擎独占读写 `%LOCALAPPDATA%\Better Radio Manager\preferences\BetterRadio-Launcher-v1.json`。通过 get_default_playlist 和 set_default_playlist 传递偏好与修订号。play_playlist 只用于当前游戏，queued 只代表排队。
- 诊断只需方法、请求 ID、耗时、错误码和版本。不得记录请求正文、点阵、个人路径、账号、头像地址或凭据。

### 复测与发布条件

按项目固定的 .NET 8 SDK 构建 `plugins/com.betterradio.quick/tests/BetterRadioQuickChecks.csproj`。将 0.2 协议 ZIP 的路径作为唯一参数，可在内存中回放 examples.json 的 5 组、56 对消息，覆盖 17 个方法。测试不会执行包内脚本。无参数只跑内置用例。确认游戏和其他助手已退出后，传入 `--bridge <测试插件根目录>` 可启动已核验的助手，检查三种模式、账号状态、头像地址是否可用和快捷键读取，不请求扫码或改键。内部测试包包含 plugin.json、BetterRadio.Quick.dll、BetterRadio.Quick.deps.json 及 bridge 下的助手和 THIRD-PARTY-NOTICES.txt。

此助手仅供内部联调。test.1 已验证生成二维码、轮询、取消和登录后显示昵称。test.2 已验证读取已有账号、显示头像和 F3、打开改键窗口后取消。改键写入、冲突、超时和回读仅通过模拟测试。还需用测试账号和测试安装复核实际保存、手机授权、启动游戏后免二次扫码、锁竞争、异常断开、热替换、旧组件共存、同构建双目录、PID 复用、恢复文件后面板和声音验证。多账号、会员、播放回执和默认歌单待后续助手提供能力。
