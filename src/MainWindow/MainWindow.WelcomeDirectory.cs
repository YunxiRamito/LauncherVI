using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly GameDirectorySelection.Preview _welcomeDirectory = new();
    private bool _welcomeDirectoryBusy;

    private FrameworkElement CreateWelcomeDirectoryPage(LauncherDialogTheme theme)
    {
        _welcomeDirectory.Clear();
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
            _welcomeDirectory.Clear();
            path.Text = _text.Get("gameDirStatusUnset");
            status.Text = "";
            status.Visibility = Visibility.Collapsed;
            clear.Visibility = Visibility.Collapsed;
            browse.Focus(FocusState.Programmatic);
        };
        browse.Click += (_, _) => _ = _modules.GameLaunch.RunAsync("welcome.directory", async () =>
        {
            if (_welcomeDirectoryBusy) return;
            PlayThemeSound("selected");
            _welcomeDirectoryBusy = true;
            browse.IsEnabled = clear.IsEnabled = false;
            var settings = _settingsSession.Current;
            var original = settings.GameDir;
            bool Visible() => !_closed && !_exitRequested && body.IsLoaded;
            bool Current() => ReferenceEquals(settings, _settingsSession.Current) && settings.GameDir == original;
            try
            {
                var result = await _welcomeDirectory.ChooseAsync(_directorySelection, PickGameDirectoryAsync,
                    Visible, Current, selected =>
                    {
                        clear.Visibility = Visibility.Collapsed;
                        path.Text = selected;
                        status.Text = _text.Get("gameDirChecking");
                        status.Visibility = Visibility.Visible;
                    }, _modules.GameLaunch.Token);
                if (!Visible()) return;
                if (!Current())
                {
                    _welcomeDirectory.Clear();
                    path.Text = _text.Get("gameDirStatusUnset");
                    clear.Visibility = status.Visibility = Visibility.Collapsed;
                    return;
                }
                if (result is not { } selection) return;
                var (picked, probe) = selection;
                string exe = LauncherGameAssets.ScarlettExecutable;
                if (probe.HasExecutable)
                {
                    path.Text = _welcomeDirectory.Path;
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
                if (!Visible()) return;
                status.Text = _text.Get("gameDirStatusMissing");
                status.Visibility = Visibility.Visible;
            }
            finally
            {
                _welcomeDirectoryBusy = false;
                if (!_closed) browse.IsEnabled = clear.IsEnabled = true;
            }
        });
        return body;
    }

    private void ApplyWelcomeDirectory()
    {
        if (_closed || _exitRequested || !_welcomeDirectory.Apply(TrySaveGameDirectory)) return;
        UpdateLaunchHint();
        UpdateLaunchAvailability();
    }
}
