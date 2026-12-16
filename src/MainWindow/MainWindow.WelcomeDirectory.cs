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
        var browse = WelcomeButton("WelcomeDirectoryBrowse", "gameDirBrowse", true);
        var clear = WelcomeButton("WelcomeDirectoryClear", "welcomeDirectoryClear", false);
        clear.Visibility = Visibility.Collapsed;
        var hint = LauncherDialog.Text(_text.Get("welcomeDirectoryHint"), theme with { Text = theme.Muted });
        var path = LauncherDialog.Text(_text.Get("gameDirStatusUnset"), theme, fontSize: 14);
        AutomationProperties.SetAutomationId(path, "WelcomeDirectoryPath");
        var status = LauncherDialog.Text("", theme);
        status.Foreground = new SolidColorBrush(theme.Muted);
        status.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(status, "WelcomeDirectoryStatus");
        AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);

        var info = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { path, status } };
        var actions = new StackPanel
        {
            Spacing = 8, Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Children = { clear, browse },
        };
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.Children.Add(info);
        row.Children.Add(actions);
        void Fit(double width)
        {
            bool stacked = width < 480;
            Grid.SetColumn(actions, stacked ? 0 : 1);
            Grid.SetRow(actions, stacked ? 1 : 0);
            actions.Margin = stacked ? new Thickness(0, 12, 0, 0) : new Thickness(16, 0, 0, 0);
            actions.Orientation = width < 300 ? Orientation.Vertical : Orientation.Horizontal;
        }
        Fit(WelcomeHost.ActualWidth - 90);
        row.SizeChanged += (_, args) => Fit(args.NewSize.Width);
        var body = new StackPanel { Spacing = 14, Children = { hint, WelcomeSettingCard(row, theme) } };
        LauncherCornerStyle.Sweep(body);
        clear.Click += (_, _) =>
        {
            PlayThemeSound("back");
            _welcomeDirectory = null;
            path.Text = _text.Get("gameDirStatusUnset");
            status.Text = "";
            status.Visibility = Visibility.Collapsed;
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
                path.Text = picked;
                status.Text = _text.Get("gameDirChecking");
                status.Visibility = Visibility.Visible;
                var probe = await Task.Run(() => LauncherGameDirProbe.Inspect(picked));
                if (_closed || !body.IsLoaded) return;
                string exe = LauncherGameAssets.ScarlettExecutable;
                if (probe.HasExecutable)
                {
                    _welcomeDirectory = probe.State == GameDirectoryState.Nested ? probe.NestedDirectory : picked;
                    path.Text = _welcomeDirectory;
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
                status.Visibility = Visibility.Visible;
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
