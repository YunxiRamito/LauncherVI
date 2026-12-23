# Better Radio 双主题联调

基于 #205 的 1f2f3b4。宿主提供可选的单卡视图、刷新和清理、主题标识、字体及受限图片读取。Quick 管理实际外观、青音动效和指令。首次接入要同时编译宿主和插件，以后只改这两个主题的 CSS、脚本和材质参数时，重新构建插件即可。

## 构建

在独立检出目录的仓库根目录使用 Windows x64、.NET 8 SDK、PowerShell 7、Windows SDK 及 WebView2 运行时。若系统默认回退至 Windows PowerShell，可先执行 `$env:LauncherPowerShell=(Get-Command pwsh.exe).Source`。先编译正常入口，再单独编译带皮肤的插件。

```powershell
dotnet build LauncherVI.csproj -c Debug -p:Platform=x64 -m:1
dotnet build plugins/com.betterradio.quick/src/BetterRadio.Quick.csproj -c Release -p:BetterRadioSkins=true -m:1
```

插件输出在 `plugins/com.betterradio.quick/BetterRadio.Quick.dll`。联调用与本分支匹配的 LauncherVI.PluginApi。保持插件目录中的原清单和 #205 已校验的助手配对，不要把 PluginApi、WinUI、WebView2 运行库复制进插件。默认构建不带新视图，原 v10 插件仍使用声明式路径。发布带皮肤版本前需要与宿主约定最低兼容版本并更新分发元数据，本 PR 不切换工坊包。请勿只复制单个宿主 DLL 到已安装的启动器。

## 对照资源

| 项目 | 来源与行为 |
| --- | --- |
| 液态玻璃 | HTML、CSS、JS 和修改过的 [青音 3.0](https://github.com/Qyin24/qyin-liquid-glass/releases/tag/v3.0.0) 随 Quick 内嵌，含 MIT 许可。均衡档，连续圆角，立体外缘。WebGL 不可用时走轻量样式。 |
| Minecraft | 跟随主题 ID `minecraft-loading`。用户也能在右上角“更多 → 主题”单独选择跟随启动器、液态玻璃或 Minecraft，偏好保存在插件设置中。 |
| 字体 | 从已安装包的 `optionalFiles` 读取 `media/fonts/minecraft-ae.woff2`。缺失时回退到系统字体。无需新增主题包文件，无需复制字体、音效或视频。像素化只作用于显示。 |
| 图片 | 沿用宿主的远程图片域名限制和缓存。网页只获取显示数据、图片标识和单次渲染的操作标识。无封面时生成蓝色波纹。 |
| 功能 | 复用现有 UiNode 和命令。安装、修复、登录、提示和游戏内播放等走原生界面。离线已登录并有默认歌单选择器时启用双主题。后续提供 BetterRadio.daily 节点即可渲染推荐列表，当前 #205 的 Quick 2.1.1 和 test.3 不会凭空产生每日推荐。账号凭据、助手校验和游戏交接流程没有改动。 |

## 隔离复测

用单独的测试检出目录执行下面的命令。测试入口替代该次 Debug x64 构建的正常启动入口，仅用于本地联调。不要发布该目录。测试无需助手、账号、游戏或扫码。若已安装 Minecraft 主题，字体也会纳入验证。

```powershell
$targets = (Resolve-Path tests/radio-skins/Smoke.targets).Path
dotnet build LauncherVI.csproj -c Debug -r win-x64 -p:Platform=x64 -p:WindowsAppSDKSelfContained=true "-p:CustomAfterMicrosoftCommonTargets=$targets" -m:1
if ($LASTEXITCODE -ne 0) { throw 'Launcher build failed' }
dotnet build plugins/com.betterradio.quick/src/BetterRadio.Quick.csproj -c Release -p:BetterRadioSkins=true -m:1
if ($LASTEXITCODE -ne 0) { throw 'Quick build failed' }
$dest = 'bin/x64/Debug/net8.0-windows10.0.22621.0/win-x64'
Copy-Item plugins/com.betterradio.quick/BetterRadio.Quick.dll $dest
$entry = [System.Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path "$dest/LauncherVI.dll"))).EntryPoint
if ($entry.DeclaringType.FullName -ne 'LauncherVI.RadioSmoke') { throw 'Unexpected entry point' }
$process = Start-Process "$dest/LauncherVI.exe" -WindowStyle Hidden -PassThru -Wait
Get-Content "$dest/evidence/run.txt"
if ($process.ExitCode -ne 0) { throw 'Smoke failed' }
```

测试使用实际 PluginLoadContext、Quick DLL 和 LauncherWidgetsSurface，在独立窗口注入模拟 UiNode 和内存设置。点击由 WebView2 自动执行。检查刷新复用、默认歌单命令、菜单越界、主题切换、原生回退和移除。输出是 WebView2 组件截图。未覆盖正式账号返回、手动拖拽、游戏内播放或完整工坊安装过程。菜单在本组件上采样，超出组件的部分使用本地底色，不读取其他窗口像素。

## 本机复测样例

同一份示例数据在两套主题下的结果如下。波纹是无封面时的占位图，会员、歌名和操作均使用模拟数据。

| 玻璃 | Minecraft |
| --- | --- |
| ![玻璃](images/glass.png) | ![像素](images/pixel.png) |
| ![歌单](images/list.png) | ![账号](images/account.png) |

[更多菜单](images/more.png) · [主题选择](images/themes.png)
