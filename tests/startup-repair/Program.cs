using LauncherVI;
using Microsoft.UI.Xaml.Markup;

static void Check(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}

var theme = new XamlParseException("Cannot locate resource from 'ms-appx:///Microsoft.UI.Xaml/Themeresources.xaml'.");
Check(LauncherStartupRepair.IsMissingResource(new InvalidOperationException("startup", theme)),
    "a wrapped WinUI theme failure must offer the full installer");
foreach (string name in new[] { "Microsoft.UI.Xaml.Controls.pri", "LauncherVI.pri", "Microsoft.WindowsAppRuntime.pri" })
    Check(LauncherStartupRepair.IsMissingResource(new XamlParseException("load failed", new IOException(name))),
        "an inner error can identify a missing resource index");
Check(!LauncherStartupRepair.IsMissingResource(new IOException("LauncherVI.pri")),
    "unrelated I/O failures must retain their existing handling");
Check(!LauncherStartupRepair.IsMissingResource(new XamlParseException("Cannot create instance of type LauncherVI.LauncherRepositoryPickerPanel")),
    "other XAML construction failures must not be attributed to missing resources");

string[] locales = ["zh-CN", "zh-Hant", "en", "ja"];
string[] prompts = locales.Select(LauncherStartupRepair.Prompt).ToArray();
Check(prompts.Distinct().Count() == 4 && prompts.All(p => p.EndsWith("https://vi.ramirinko.top/launcher/", StringComparison.Ordinal)),
    "each language must link only to the official installer page");
Check(LauncherStartupRepair.Prompt("zh-TW") == prompts[1] && LauncherStartupRepair.Prompt("zh-HK") == prompts[1]
    && LauncherStartupRepair.Prompt("en-US") == prompts[2] && LauncherStartupRepair.Prompt("ja-JP") == prompts[3],
    "system UI cultures must work without loading any launcher resources");
Console.WriteLine("PASS: startup resource classification and four-language installer guidance");

// Model the projected exception type without loading WinUI on the test host.
namespace Microsoft.UI.Xaml.Markup
{
    sealed class XamlParseException(string message, Exception? inner = null) : Exception(message, inner);
}
