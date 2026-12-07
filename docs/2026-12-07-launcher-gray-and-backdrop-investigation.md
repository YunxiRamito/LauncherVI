# Launcher 主界面灰化、仓库键盘操作与 backdrop 闪烁排查

日期：2026-12-07  
项目：`GTAVI_LAUNCHER`  
状态：未解决，当前工作树改动未提交

## 最新复测结论

用户对最新修复版的实际反馈：

1. 主界面变灰的老问题再次出现。
2. 游戏仓库仍无法通过预期的键盘操作打开。
3. 设置页面使用云母或亚克力时，带遮罩返回主界面仍会闪一下背景。

这三项都没有修好。特别是，最近一次把 `SystemBackdropConfiguration.IsInputActive` 固定为 `true` 的尝试没有解决问题，不能把它作为已验证的修复。

背景闪烁的材质关联已由用户明确区分：**云母和亚克力会闪，纯色不会**。先前有一轮反馈曾描述为多种材质都会闪，最新反馈应优先采用。

## 用户提供的行为边界

- 灰化是间歇出现的，界面仍可点击，之后会自行恢复，但复现时机不确定。
- 从设置、仓库、运行日志、画面参数等界面返回主菜单时可能遇到灰化或背景闪动。
- 仓库按钮的先前自动化结论不可靠。用户已指出“Enter 聚焦仓库没打开列表”这一结论是错误的。
- Tab 可以工作，但方向键路径没有达到用户预期，Enter 也仍无法按预期打开仓库。
- 纯色下不闪，云母/亚克力下背景闪。系统 backdrop 合成是排查方向，但尚未证明是唯一根因。

## 本轮已做的改动与结果

本轮承接了已有未提交改动，并额外改了以下内容：

- 设置、启动参数和运行日志覆盖层的淡入淡出，从整个 OverlayRoot 改为只动画实色 Backdrop 遮罩；尽量避免对包含 Acrylic 的父级做 opacity 动画。
- 仓库面板遮罩改为实色 tint，移除仓库列表逐行 opacity 入场动画。
- 主界面焦点列表登记仓库内部的 `FocusTargetButton`，把方向键预览处理挂到 `Root.PreviewKeyDown`，并显式添加“启动按钮按上键回仓库按钮”的映射。
- 主界面的 GreetingPanel 和 ControlPanel 入场透明度固定为 1，只保留位移动画，以避免整组内容变淡。
- 在 `MainWindow.Appearance.cs` 中移除了随窗口激活状态更新 backdrop 的逻辑，并固定 `IsInputActive = true`。这是未经有效手工验证的实验性改动，最新用户反馈表明整体问题仍存在，下一会话应优先重新评估或回滚它。

构建命令使用本机已安装 SDK，并把临时目录放在项目内：

```powershell
$buildTemp = Join-Path $PWD '.preview\launcher-build-temp'
New-Item -ItemType Directory -Force $buildTemp | Out-Null
$env:TEMP = $buildTemp
$env:TMP = $buildTemp
$env:DOTNET_CLI_HOME = Join-Path $PWD '.build-state\dotnet-home'
$env:NUGET_PACKAGES = Join-Path $PWD '.build-state\nuget-packages'
& 'G:\DeepSeek DSH\.tools\dotnet\dotnet.exe' build LauncherVI.csproj -c Debug --no-restore
```

结果为构建成功、0 错误、6 条 `NU1900` 警告。警告来自 NuGet 漏洞缓存目录访问受限，不是本次 C# 编译错误。`git diff --check` 通过。

构建通过不代表问题修好。UI Automation 的后台进程焦点激活被拒绝，键盘输入没有送达目标窗口，故本轮没有完成修复版的有效前台键盘验收。用户之后实际操作最新版本，明确报告灰化复现、仓库无法打开、云母/亚克力返回仍闪。

## 当前未提交工作树

截至文档编写时，Git 显示以下改动：

- 灰化/面板/焦点排查涉及：
  - `src/Console/LauncherConsolePane.xaml.cs`
  - `src/MainWindow/MainWindow.Appearance.cs`
  - `src/MainWindow/MainWindow.Launch.cs`
  - `src/MainWindow/MainWindow.Themes.cs`
  - `src/MainWindow/MainWindow.xaml.cs`
  - `src/Repository/LauncherRepositoryPickerPanel.xaml.cs`
  - `src/Settings/LaunchParamsFlyoutPane.xaml.cs`
  - `src/Settings/SettingsPane.xaml.cs`
- 同一工作树中还存在本问题之外的改动：
  - `launcher-strings.json`
  - `Resources/compiled/launcher-strings.json.gz`
  - `src/MainWindow/MainWindow.Notifications.cs`
  - 未跟踪的 `src/MainWindow/LauncherCrashDecoy.cs`

不要用 `git checkout`、`git restore` 或重置工作树来“回滚本轮”，这会连带覆盖上面其他改动。先逐文件看 diff，再只调整确认属于本问题的代码。

最新观察到的 Debug 进程 PID 为 `43068`。正式安装版本路径为 `%LOCALAPPDATA%\LauncherVI\app\LauncherVI.exe`，之前观察到的 PID 为 `47956`。Debug 版使用的隔离配置目录为：

```text
GTAVI_LAUNCHER/.preview/gray-state-diagnostic/
```

其中 `appearance.json` 设置为 Light、Windows 11、Mica、Full motion effects。诊断数据位于 `data/`。不要清理该目录，除非确认 Debug 进程已退出且不再需要这些证据。

## 已保存的诊断截图

文件均在 `.preview/gray-state-diagnostic/`：

- `before.png`
- `settings-open.png`
- `repository-open-current.png`
- `patched-settings.png`
- `patched-return.png`
- `mica-active-stable-home.png`
- `mica-active-stable-return.png`
- `foreground-repository-keyboard.png`
- `solid-final.png`
- `final-after-overlays.png`

`mica-return.mp4` 是早期 5 秒录制，但它没有与返回动作可靠同步，不能单独作为闪烁修复或复现成功的证据。

## 下一会话建议的排查顺序

1. 先逐项审阅现有 diff，重点重新评估固定 `IsInputActive` 的实验改动，以及多个 overlay 的父子 opacity、Visibility 和动画完成回调。当前复测已证明目前组合仍有问题。
2. 用用户前台实际复现，并以短帧序列同步录制一次“打开设置 → 关闭/返回主界面”。分别记录 Mica、Acrylic、Solid 的结果。不要把后台截屏或 UIA Invoke 当成用户前台输入测试。
3. 在复现时间点记录窗口激活事件、`SystemBackdropConfiguration` 状态、overlay `Opacity`/`Visibility`、焦点目标。日志必须能按时间判断是窗口激活变化还是面板退场引发闪烁。
4. 灰化、仓库按键、背景闪烁分开验收。确认恢复行为后再判定是否共用根因。
5. 仓库按钮应从真实 Tab/方向键焦点顺序开始测试，记录每次按键前后的 UIA 焦点和 `IsOpen`，再追 `FocusTargetButton`、`Click`、`Enter` 路径。以前声称 Enter 已打开列表的测试结果已被用户纠正，不能沿用。
6. 每次改动只做本问题对应的定向构建和最小 UI 复测。当前最小构建命令见上文。

## 暂时不能下的结论

- 不能认定是显卡驱动故障。此前显示适配器状态正常、系统日志没有发现显示驱动重置，但这些只是不支持该猜测，不能排除渲染栈问题。
- 不能认定 `active=False/True` 是闪烁根因。既有日志中出现过这些状态变化，但没有与同一时刻的设置关闭动作做可靠时间关联。
- 不能认定 opacity 改到实色遮罩之后已修复。用户已复测到云母/亚克力带遮罩返回仍会闪。
- 不能认定仓库 Enter 或方向键已修复。用户最新反馈为仍无法打开。
