using System.Diagnostics;
using System.Text;

namespace LauncherVI.Engine;

// The crash hook may run off the UI thread. Keep only small, immutable snapshots,
// never XAML objects, arbitrary names, field values, keystrokes or navigation URLs.
internal static class LauncherCrashContext
{
    internal enum Action { Window, Activated, Deactivated, Closed, Settings, Ready, Focus, Tap, Open, Close }
    private sealed record Entry(long Tick, Action Kind, string Target);
    private static readonly Entry?[] History = new Entry?[12];
    private static readonly long Start = Environment.TickCount64;
    private static int _uiThread, _next;

    internal static void StartWindow()
    {
        Volatile.Write(ref _uiThread, Environment.CurrentManagedThreadId);
        Record(Action.Window);
    }

    internal static void Record(Action kind, string? target = null)
    {
        // Only allow built-in class names and compiled category identifiers.
        string safe = target switch
        {
            null => "",
            "LauncherComboBox" => "ComboBox",
            "Button" or "ToggleSwitch" or "ToggleButton" or "CheckBox" or "ComboBox" or "ComboBoxItem"
                or "RadioButton" or "TextBox" or "PasswordBox" or "TextBlock" or "NumberBox" or "Slider"
                or "ListViewItem" or "ScrollViewer" or "HyperlinkButton" or "AutoSuggestBox" or "Grid"
                or "Border" or "ContentPresenter" or "MenuFlyoutItem" or "RichEditBox"
                or "SettingsPane" or "LauncherConsolePane" or "LaunchParamsFlyoutPane"
                or "LauncherRepositoryPickerPanel" or "AiChatDrawer" or "Categories"
                or "GeneralButton" or "NotificationsButton" or "AccountButton" or "PersonalizationButton"
                or "WidgetsButton" or "ConnectionButton" or "GameDirectoryButton" or "LaunchParamsButton"
                or "SavesButton" or "RepositoryButton" or "PrecompileButton" or "ModsButton"
                or "UpdatesButton" or "WorkshopButton" or "PluginsButton" or "AiIntegrationButton"
                or "AboutButton" => target,
            _ => "Other"
        };
        var entry = new Entry(Environment.TickCount64, kind, safe);
        int index = Interlocked.Increment(ref _next) - 1;
        Volatile.Write(ref History[(uint)index % History.Length], entry);
    }

    internal static string Describe(Exception? error)
    {
        try
        {
            long now = Environment.TickCount64;
            var text = new StringBuilder(512);
            int next = Volatile.Read(ref _next);
            text.Append("[crash-context] recent(ms ago)");
            for (int i = History.Length; i > 0; --i)
            {
                var entry = Volatile.Read(ref History[(uint)(next - i) % History.Length]);
                if (entry is null || entry.Tick > now) continue;
                text.Append(' ').Append(now - entry.Tick).Append('/').Append(entry.Kind);
                if (entry.Target.Length != 0) text.Append('/').Append(entry.Target);
            }
            var cause = error?.GetBaseException();
            text.Append("\n[crash-context] hr=0x").Append((cause?.HResult ?? 0).ToString("X8"))
                .Append(" stack=").Append(cause?.StackTrace is { Length: > 0 } ? "present" : "absent")
                .Append(" uiThread=").Append(Environment.CurrentManagedThreadId == Volatile.Read(ref _uiThread))
                .Append(" windowMs=").Append(Math.Max(0, now - Start))
                .Append(" managedMiB=").Append(GC.GetTotalMemory(false) >> 20)
                .Append(" workers=").Append(ThreadPool.ThreadCount);
            try
            {
                using var process = Process.GetCurrentProcess();
                text.Append(" privateMiB=").Append(process.PrivateMemorySize64 >> 20)
                    .Append(" handles=").Append(process.HandleCount);
            }
            catch { /* Process counters may be unavailable during shutdown. */ }
            return text.ToString();
        }
        catch { return string.Empty; }
    }
}
