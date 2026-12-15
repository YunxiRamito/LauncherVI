using System.Text.RegularExpressions;
using LauncherVI.Shared;

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException("Assertion failed: " + message);
}

// 1. 0.4.0 截图原痛点用例：拆分长副文案、独立计时与真进度百分比
var dl = LaunchProgressPresentation.Build("极速下载中 (13.6 MB / 27.1 MB) · 0:12", 50.2, "启动游戏中");
Assert(dl.StageTitle == "启动游戏中", $"unexpected StageTitle: {dl.StageTitle}");
Assert(dl.DetailText == "极速下载中 (13.6 MB / 27.1 MB)", $"unexpected DetailText: {dl.DetailText}");
Assert(dl.ElapsedText == "0:12", $"unexpected ElapsedText: {dl.ElapsedText}");
Assert(dl.PercentText == "50%", $"unexpected PercentText: {dl.PercentText}");
Assert(!dl.IsIndeterminate && dl.Percentage is >= 50.1 and <= 50.3, "expected determinate 50.2%");
Assert(dl.StageGlyph == LaunchProgressPresentation.DownloadGlyph, "expected DownloadGlyph");
Assert(dl.AccessibleSummary.Contains("极速下载中 (13.6 MB / 27.1 MB)") && dl.AccessibleSummary.Contains("50%") && dl.AccessibleSummary.Contains("0:12"),
    $"unexpected summary: {dl.AccessibleSummary}");

// 2. 独立 fallbackElapsed 计时（RenderStage 路径）与四语图标识别
var shader = LaunchProgressPresentation.Build("正在编译着色器 1,400 / 74,416（约剩 85 分钟）", 68.7, "Launching game...", TimeSpan.FromSeconds(75));
Assert(shader.ElapsedText == "1:15", $"expected 1:15, got {shader.ElapsedText}");
Assert(shader.PercentText == "69%", $"expected 69%, got {shader.PercentText}");
Assert(shader.StageGlyph == LaunchProgressPresentation.ShaderGlyph, "expected ShaderGlyph");

var verifyJa = LaunchProgressPresentation.Build("ファイルを検証中...", null, "ゲームを起動中");
Assert(verifyJa.IsIndeterminate && verifyJa.PercentText == string.Empty, "null percent must be indeterminate");
Assert(verifyJa.StageGlyph == LaunchProgressPresentation.VerifyGlyph, "expected VerifyGlyph for ja");

var dlTw = LaunchProgressPresentation.Build("極速下載中 (20 MB / 40 MB)", 120, "正在啟動遊戲");
Assert(dlTw.Percentage == 100 && dlTw.PercentText == "100%", "percent > 100 must clamp to 100");
Assert(dlTw.StageGlyph == LaunchProgressPresentation.DownloadGlyph, "expected DownloadGlyph for zh-Hant");

// 3. 异常浮点与空文案安全兜底
var nan = LaunchProgressPresentation.Build(null, double.NaN, "启动游戏中");
Assert(nan.IsIndeterminate && nan.Percentage is null && nan.DetailText == string.Empty, "NaN must fall back to indeterminate");

var neg = LaunchProgressPresentation.Build("Starting the game", -5, "Starting game");
Assert(neg.Percentage == 0 && neg.PercentText == "0%" && neg.StageGlyph == LaunchProgressPresentation.LaunchGlyph, "negative percent must clamp to 0");

// 4. XAML & C# 关键设计契约回归断言
string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
if (!File.Exists(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.xaml")))
    repoRoot = Directory.GetCurrentDirectory();

string xaml = File.ReadAllText(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.xaml"));
string progressCs = File.ReadAllText(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.LaunchProgress.cs"));
string themesCs = File.ReadAllText(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.Themes.cs"));
string launchCs = File.ReadAllText(Path.Combine(repoRoot, "src", "MainWindow", "MainWindow.Launch.cs"));

Assert(xaml.Contains("x:Name=\"LaunchProgressCard\""), "LaunchProgressCard missing in XAML");
Assert(xaml.Contains("x:Name=\"LaunchProgressDetailText\"") && xaml.Contains("TextWrapping=\"Wrap\""), "wrappable detail text missing");
Assert(xaml.Contains("x:Name=\"LaunchCardProgressBar\""), "LaunchCardProgressBar missing");
Assert(Regex.IsMatch(xaml, @"x:Name=""Disabled""[\s\S]{0,200}To=""0\.82"""), "LaunchButton Disabled opacity should be >= 0.82");
Assert(progressCs.Contains("preservePercentWhenNull") && progressCs.Contains("_reduceMotion"), "LaunchProgress.cs must preserve percent and respect _reduceMotion");
Assert(themesCs.Contains("if (_launchLoadingScreenOpen)") && themesCs.Contains("BeginInlineLaunchProgress()") && themesCs.Contains("EndInlineLaunchProgress()"),
    "Themes.cs must keep theme loading screen separate and wire inline lifecycle");
Assert(launchCs.Contains("preservePercentWhenNull: true") && launchCs.Contains("ResetInlineLaunchStageProgress()"),
    "Launch.cs RenderStage must preserve determinate percent across timer ticks");

Console.WriteLine("LaunchProgressChecks: ALL PASSED");
