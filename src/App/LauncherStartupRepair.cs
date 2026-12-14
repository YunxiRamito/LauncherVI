namespace LauncherVI;

// This path must work even when XAML and the launcher's resource dictionaries cannot load.
internal static class LauncherStartupRepair
{
    internal const string DownloadPage = "https://vi.ramirinko.top/launcher/";

    private static readonly string[] StartupResources =
    [
        "themeresources.xaml", "XamlControlsResources", "Microsoft.WindowsAppRuntime.pri",
        "Microsoft.UI.Xaml.pri", "Microsoft.UI.Xaml.Controls.pri", "LauncherVI.pri"
    ];

    internal static bool IsMissingResource(Exception error)
    {
        bool xaml = false;
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            xaml |= current.GetType().FullName == "Microsoft.UI.Xaml.Markup.XamlParseException";
            if (xaml && StartupResources.Any(name => current.Message.Contains(name, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    internal static string Prompt(string language)
    {
        string message = language.ToLowerInvariant() switch
        {
            "zh-tw" or "zh-hk" or "zh-mo" or "zh-hant" or "zh-hant-tw" or "zh-hant-hk" or "zh-hant-mo" =>
                "啟動器無法載入介面資源。請從官網下載完整安裝程式，重新安裝到原本的資料夾。\n\n要開啟官方下載頁面嗎？",
            "ja" or "ja-jp" =>
                "画面のリソースを読み込めませんでした。公式サイトから完全版インストーラーをダウンロードし、元のフォルダーに再インストールしてください。\n\n公式ダウンロードページを開きますか？",
            var code when code == "en" || code.StartsWith("en-", StringComparison.Ordinal) =>
                "Launcher VI could not load its interface resources. Download the full installer from the official site and reinstall it in the same folder.\n\nOpen the official download page?",
            _ => "启动器无法加载界面资源。请从官网下载完整安装包，重新安装到原来的文件夹。\n\n要打开官方下载页吗？"
        };
        return message + "\n" + DownloadPage;
    }
}
