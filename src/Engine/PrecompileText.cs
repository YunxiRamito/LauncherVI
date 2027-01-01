using System.Globalization;

namespace LauncherVI.Engine;

// Capture the language with the run. A process output callback never reads a window or live settings.
internal readonly record struct PrecompileText(string? Language)
{
    internal static PrecompileText FromSettings(string? language)
    {
        if (!string.IsNullOrWhiteSpace(language)) return new(language);
        var culture = CultureInfo.CurrentUICulture;
        return new(culture.Name.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase) ||
            culture.Name is "zh-TW" or "zh-HK" or "zh-MO" ? "zh-Hant" : culture.TwoLetterISOLanguageName);
    }

    internal string Pick(string zh, string hant, string en, string ja) => Language switch
    {
        "zh-Hant" or "zh-TW" => hant,
        "en" or "en-US" => en,
        "ja" or "ja-JP" => ja,
        _ => zh
    };

    internal string Stage(int number, string zh, string hant, string en, string ja) =>
        $"{Pick("阶段", "階段", "Stage", "ステージ")} {number}/4 · {Pick(zh, hant, en, ja)}";

    internal string Preparing => Pick("准备 EngineHook 资产与着色器", "準備 EngineHook 資源與著色器",
        "Preparing EngineHook assets and shaders", "EngineHook のアセットとシェーダーを準備中");
    internal string EngineHookHome => Pick("EngineHook 不再使用 ENGINEHOOK_DATA_DIR，请改用 ENGINEHOOK_HOME。",
        "EngineHook 不再使用 ENGINEHOOK_DATA_DIR，請改用 ENGINEHOOK_HOME。",
        "Replace ENGINEHOOK_DATA_DIR with ENGINEHOOK_HOME for EngineHook.",
        "EngineHook では ENGINEHOOK_DATA_DIR の代わりに ENGINEHOOK_HOME を使用してください。");
    internal string EngineHookOverlap => Pick("EngineHook 不允许将数据或缓存目录放在游戏目录内，请分开存放。",
        "EngineHook 不允許將資料或快取目錄放在遊戲目錄內，請分開存放。",
        "Keep EngineHook data and cache folders separate from the game folder.",
        "EngineHook のデータとキャッシュはゲームフォルダーとは別の場所に保存してください。");
    internal string EngineHookSpace => Pick("磁盘空间不足。EngineHook 首次转换需要约 200 GB，请在设置中选择空间充足的缓存盘。",
        "磁碟空間不足。EngineHook 首次轉換需要約 200 GB，請在設定中選擇空間充足的快取磁碟。",
        "EngineHook needs about 200 GB for the first conversion. Choose a cache drive with enough free space in Settings.",
        "初回の変換には約 200 GB が必要です。設定で空き容量の十分なキャッシュドライブを選択してください。");
    internal string Cancelled => Pick("EngineHook 预编译已取消，下次启动时可继续", "EngineHook 預編譯已取消，下次啟動時可繼續",
        "EngineHook precompilation canceled. You can resume on the next launch.",
        "EngineHook の事前コンパイルをキャンセルしました。次回の起動時に再開できます。");
    internal string MissingContract => Pick("无法准备必需的预编译契约，请刷新仓库目录后重试。",
        "無法準備必要的預編譯契約，請重新整理儲存庫目錄後再試。",
        "Required precompilation instructions are unavailable. Refresh the repository catalog and try again.",
        "事前コンパイルに必要な情報がありません。リポジトリ一覧を更新して、もう一度お試しください。");
    internal string MissingGame => Pick("请在游戏目录中指定含 game_scarlett_master.exe 的文件夹。",
        "請將遊戲目錄設為包含 game_scarlett_master.exe 的資料夾。",
        "Select the game folder containing game_scarlett_master.exe.",
        "game_scarlett_master.exe があるフォルダーをゲームディレクトリに指定してください。");
    internal string GameDirectoryRequired => Pick("请先在设置中指定游戏目录，再重新启动。", "請先在設定中指定遊戲目錄，再重新啟動。",
        "Select the game folder in Settings and try again.", "設定でゲームのフォルダーを選択し、もう一度起動してください。");
    internal string MissingFile(string port, string file) => string.Format(Pick(
        "{0} 缺少有效运行文件 {1}，请在仓库中修复安装。", "{0} 缺少有效執行檔案 {1}，請在儲存庫中修復安裝。",
        "{0} requires a valid {1} file. Repair the installation in the repository.",
        "{0} に必要なファイル {1} が見つからないか、破損しています。リポジトリでインストールを修復してください。"), port, file);
    internal string AbsoluteDirectory => Pick("目录必须为绝对路径。", "目錄必須為絕對路徑。",
        "Choose an absolute folder path.", "フォルダーを絶対パスで指定してください。");
    internal string LinkedDirectory => Pick("目录包含链接，请选用实际目录。", "目錄包含連結，請選用實際目錄。",
        "The path contains a link. Choose the actual folder.", "パスにリンクが含まれています。実際のフォルダーを選択してください。");
}
