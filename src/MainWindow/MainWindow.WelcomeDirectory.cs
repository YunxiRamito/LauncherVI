using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private string? _welcomeDirectory;
    private bool _welcomeDirectoryBusy;

    private FrameworkElement CreateWelcomeDirectoryPage(LauncherDialogTheme theme)
    {
        _welcomeDirectory = null;
        var browse = new Button { Content = _text.Get("launchChooseGameDir") };
        var clear = new Button { Content = _text.Get("welcomeDirectoryClear"), Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(browse, "WelcomeDirectoryBrowse");
        AutomationProperties.SetAutomationId(clear, "WelcomeDirectoryClear");
        var hint = LauncherDialog.Text(_text.Get("welcomeDirectoryHint"), theme, fontSize: 13);
        var status = LauncherDialog.Text("", theme);
        status.Foreground = new SolidColorBrush(theme.Muted);
        AutomationProperties.SetAutomationId(status, "WelcomeDirectoryStatus");
        AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);

        var body = new StackPanel { Spacing = 10, Children = { hint, browse, status, clear } };
        LauncherCornerStyle.Sweep(body);
        clear.Click += (_, _) =>
        {
            PlayThemeSound("back");
            _welcomeDirectory = null;
            status.Text = "";
            clear.Visibility = Visibility.Collapsed;
            browse.Focus(FocusState.Programmatic);
        };
        browse.Click += async (_, _) =>
        {
            if (_welcomeDirectoryBusy) return;
            PlayThemeSound("selected");
            _welcomeDirectoryBusy = true;
            browse.IsEnabled = clear.IsEnabled = false;
            try
            {
                string? picked = await PickGameDirectoryAsync();
                if (picked is null || _closed || !body.IsLoaded) return;
                _welcomeDirectory = null;
                clear.Visibility = Visibility.Collapsed;
                status.Text = _text.Get("gameDirChecking");
                var probe = await Task.Run(() => LauncherGameDirProbe.Inspect(picked));
                if (_closed || !body.IsLoaded) return;
                string exe = LauncherGameAssets.ScarlettExecutable;
                if (probe.HasExecutable)
                {
                    _welcomeDirectory = probe.State == GameDirectoryState.Nested ? probe.NestedDirectory : picked;
                    status.Text = string.Format(_text.Get("gameDirCheckReady"), probe.Executable);
                    if (probe.HasStructureWarning) status.Text += "\n" + DescribeStructure(probe);
                    clear.Visibility = Visibility.Visible;
                }
                else
                {
                    status.Text = probe.State switch
                    {
                        GameDirectoryState.Ambiguous => string.Format(_text.Get("gameDirCheckAmbiguous"), exe, picked),
                        GameDirectoryState.ExeMissing => string.Format(_text.Get("gameDirCheckExeMissingPath"), exe, picked),
                        _ => _text.Get("gameDirStatusMissing"),
                    };
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                status.Text = _text.Get("gameDirStatusMissing");
            }
            finally
            {
                _welcomeDirectoryBusy = false;
                if (!_closed) browse.IsEnabled = clear.IsEnabled = true;
            }
        };
        return body;
    }

    private void ApplyWelcomeDirectory()
    {
        if (_welcomeDirectory is not { } path) return;
        LauncherRuntime.SelectGameDirectory(path);
        _welcomeDirectory = null;
        UpdateLaunchHint();
        UpdateLaunchAvailability();
    }
}
