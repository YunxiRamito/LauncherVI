using System.Globalization;
using System.Net.Http;
using LauncherVI.Engine;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private WelcomeThemeSelection _welcomeThemes = new();
    private CancellationTokenSource? _welcomeThemePickerCancellation;
    private bool _welcomeUseThemeSounds;
    private int _welcomeThemePickerGeneration;

    private void StopWelcomeThemePicker()
    {
        _welcomeThemePickerGeneration++;
        _ = _modules.Theme.CancelOwnedAsync("welcome.preview.stop", ref _welcomeThemePickerCancellation);
    }

    private FrameworkElement CreateWelcomeThemePicker(LauncherDialogTheme theme)
    {
        StopWelcomeThemePicker();
        var selection = _welcomeThemes = new WelcomeThemeSelection();
        _welcomeUseThemeSounds = _appearance.SoundMode == "theme" && LauncherThemeDefaults.HasBuiltInSounds();
        _welcomeThemePickerCancellation = CancellationTokenSource.CreateLinkedTokenSource(_modules.Theme.Token);
        var previews = _welcomeSource.Previews();
        var cancellation = _welcomeThemePickerCancellation.Token;
        int generation = _welcomeThemePickerGeneration;
        bool Current() => !_closed && !cancellation.IsCancellationRequested && generation == _welcomeThemePickerGeneration;
        var controls = new Dictionary<string, (CheckBox Download, CheckBox Apply, Border Card)>();
        bool updating = false;

        var list = new Grid { RowSpacing = 12, ColumnSpacing = 12 };
        void LayoutCards(double width)
        {
            int columns = width >= 590 ? 2 : 1;
            if (columns != list.ColumnDefinitions.Count)
            {
                list.ColumnDefinitions.Clear();
                for (int i = 0; i < columns; i++)
                    list.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }
            int rows = (list.Children.Count + columns - 1) / columns;
            while (list.RowDefinitions.Count < rows) list.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            while (list.RowDefinitions.Count > rows) list.RowDefinitions.RemoveAt(list.RowDefinitions.Count - 1);
            for (int i = 0; i < list.Children.Count; i++)
            {
                var card = (Border)list.Children[i];
                Grid.SetColumn(card, i % columns);
                Grid.SetRow(card, i / columns);
            }
        }
        list.SizeChanged += (_, args) =>
        {
            if (args.PreviousSize.Width != args.NewSize.Width) LayoutCards(args.NewSize.Width);
        };
        AutomationProperties.SetAutomationId(list, "WelcomeThemeCards");
        var status = LauncherDialog.Text(_text.Get("welcomeThemeLoading"), theme with { Text = theme.Muted }, fontSize: 13);
        AutomationProperties.SetAutomationId(status, "WelcomeThemeCatalogStatus");
        AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var total = LauncherDialog.Text("", theme, fontSize: 13);
        AutomationProperties.SetAutomationId(total, "WelcomeThemeSelectionTotal");
        AutomationProperties.SetLiveSetting(total, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var current = LauncherDialog.Text(_text.Get("welcomeThemeNoCurrent"), theme with { Text = theme.Muted }, fontSize: 13);
        var all = WelcomeButton("WelcomeThemesSelectAll", "welcomeThemeSelectAll", false);
        var clear = WelcomeButton("WelcomeThemesClear", "welcomeThemeClear", false);
        var retry = WelcomeButton("WelcomeThemesRetry", "welcomeThemeRetry", false);
        retry.Visibility = Visibility.Collapsed;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { all, clear, retry } };
        actions.SizeChanged += (_, _) => actions.Orientation = list.ActualWidth is > 0 and < 320 ? Orientation.Vertical : Orientation.Horizontal;
        var sounds = new CheckBox
        {
            Content = new TextBlock { Text = _text.Get("welcomeThemeUseSounds"), TextWrapping = TextWrapping.Wrap },
            IsChecked = _welcomeUseThemeSounds, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(sounds, "WelcomeThemesUseSounds");
        sounds.Checked += (_, _) => _welcomeUseThemeSounds = true;
        sounds.Unchecked += (_, _) => _welcomeUseThemeSounds = false;
        sounds.Click += (_, _) => PlayThemeSound("toggle");
        var hint = LauncherDialog.Text(_text.Get("welcomeThemePickerHint"), theme with { Text = theme.Muted }, fontSize: 14);
        var body = new StackPanel { Spacing = 12, Children =
        {
            hint, status, actions, total, current, sounds, list,
        } };
        AutomationProperties.SetAutomationId(body, "WelcomeThemePicker");

        void UpdateSelection()
        {
            updating = true;
            try
            {
                var (downloads, applyId) = selection.Confirm(_installedThemePacks, LauncherThemeCatalog.ResolveUrl(), _incompatibleThemes);
                foreach (var (id, row) in controls)
                {
                    row.Download.IsChecked = selection.Selected(id);
                    row.Apply.IsChecked = applyId == id;
                    row.Card.BorderBrush = new SolidColorBrush(applyId == id ? theme.Accent : theme.Line);
                    row.Card.Background = new SolidColorBrush(!_highContrast && (selection.Selected(id) || applyId == id) ? _shellPalette.AccentSoft : theme.Surface);
                }
                total.Text = string.Format(CultureInfo.CurrentCulture, _text.Get("welcomeThemeSelectionFormat"), downloads.Count,
                    WelcomeThemeSize(downloads.Sum(entry => entry.SizeBytes)));
                current.Text = applyId != null && selection.Apply is { } entry
                    ? string.Format(CultureInfo.CurrentCulture, _text.Get("welcomeThemeCurrentFormat"), entry.DisplayName)
                    : _text.Get("welcomeThemeNoCurrent");
                // The offline and loading states have no selection to manage yet.
                // Installed themes remain usable even if refreshing the catalog fails.
                bool downloadable = _themePackStore is not null && selection.Choices.Any(selection.Downloadable);
                bool selectedAny = downloads.Count != 0 || applyId is not null;
                hint.Visibility = total.Visibility = all.Visibility = downloadable ? Visibility.Visible : Visibility.Collapsed;
                all.IsEnabled = downloadable;
                clear.IsEnabled = selectedAny;
                clear.Visibility = downloadable || selectedAny ? Visibility.Visible : Visibility.Collapsed;
                actions.Visibility = retry.Visibility == Visibility.Visible || clear.Visibility == Visibility.Visible
                    ? Visibility.Visible : Visibility.Collapsed;
                current.Visibility = sounds.Visibility = downloadable || applyId is not null
                    ? Visibility.Visible : Visibility.Collapsed;
                list.Visibility = controls.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                sounds.IsEnabled = applyId is not null;
            }
            finally { updating = false; }
        }

        void AddCard(LauncherThemeCatalogEntry entry)
        {
            bool installed = selection.Installed(entry.Id);
            bool compatible = selection.Compatible(entry);
            var title = LauncherDialog.Text(entry.DisplayName, theme, fontSize: 16);
            title.FontWeight = FontWeights.SemiBold;
            title.MaxLines = 2;
            var size = LauncherDialog.Text(installed ? _text.Get("welcomeThemeInstalled") : WelcomeThemeSize(entry.SizeBytes), theme with { Text = theme.Muted }, fontSize: 12);
            var download = new CheckBox { Content = _text.Get("welcomeThemeDownload"), IsEnabled = compatible && !installed && _themePackStore is not null };
            var apply = new CheckBox { Content = _text.Get("welcomeThemeApply"), IsEnabled = compatible && (installed || _themePackStore is not null) };
            AutomationProperties.SetAutomationId(download, "WelcomeThemeDownload-" + entry.Id);
            AutomationProperties.SetAutomationId(apply, "WelcomeThemeApply-" + entry.Id);
            AutomationProperties.SetName(download, entry.DisplayName + " · " + _text.Get("welcomeThemeDownload"));
            AutomationProperties.SetName(apply, entry.DisplayName + " · " + _text.Get("welcomeThemeApply"));
            if (installed) download.Visibility = Visibility.Collapsed;
            var options = new StackPanel { Spacing = 2, Orientation = Orientation.Horizontal, Children = { download, apply } };
            options.SizeChanged += (_, args) => options.Orientation = args.NewSize.Width < 275 || _text.Language is "en" or "ja"
                ? Orientation.Vertical : Orientation.Horizontal;
            var heading = new StackPanel { Spacing = 2, Children = { title, size } };
            var details = new StackPanel { Spacing = 5, Children = { heading, options } };
            if (!compatible)
            {
                var blocked = selection.Blocked(entry.Id);
                var reason = blocked?.UnsupportedFormat == true ? _text.Get("themePackInstallUnsupported")
                    : LauncherVersionRequirement.Label(blocked?.MinLauncherVersion ?? entry.MinLauncherVersion, _text.Language);
                details.Children.Add(LauncherDialog.Text(reason, theme with { Text = theme.Muted }, fontSize: 12));
            }

            var placeholder = LauncherDialog.Text(_text.Get("welcomeThemePreviewMissing"), theme with { Text = theme.Muted }, fontSize: 12);
            placeholder.HorizontalAlignment = HorizontalAlignment.Center;
            placeholder.VerticalAlignment = VerticalAlignment.Center;
            var image = new Image { Stretch = Stretch.UniformToFill, Opacity = 0 };
            var preview = new Grid { Height = 108, Children = { placeholder, image } };
            preview.SizeChanged += (_, args) => preview.Clip = new RectangleGeometry { Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height) };
            // An installed pack without a cover needs only its name and Apply action.
            if (installed && entry.PreviewImage is null && entry.Version == "installed")
                preview.Visibility = Visibility.Collapsed;
            var content = new StackPanel { Spacing = 8, Children = { preview, details } };
            preview.SizeChanged += (_, args) =>
            {
                preview.Height = Math.Clamp(args.NewSize.Width * 9 / 16, 96, 186);
                // ScaleTransition uses the composition transform stack.
                image.CenterPoint = new System.Numerics.Vector3((float)args.NewSize.Width / 2, (float)preview.Height / 2, 0);
            };
            var card = WelcomeSettingCard(content, theme);
            if (entry.Label(_text.Language) is { Length: > 0 } text) ToolTipService.SetToolTip(preview, text);
            if (!_reduceMotion)
            {
                image.ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(200) };
                card.PointerEntered += (_, _) => image.Scale = new System.Numerics.Vector3(1.04f, 1.04f, 1);
                card.PointerExited += (_, _) => image.Scale = System.Numerics.Vector3.One;
            }
            AutomationProperties.SetAutomationId(card, "WelcomeThemeCard-" + entry.Id);
            controls[entry.Id] = (download, apply, card);
            list.Children.Add(card);
            card.Loaded += (_, _) => WelcomeThemeFade(card);
            void SelectDownload()
            {
                if (updating || !Current()) return;
                selection.SetDownload(entry, download.IsChecked == true);
                PlayThemeSound("toggle"); UpdateSelection(); WelcomeThemeFade(card);
            }
            download.Click += (_, _) => SelectDownload();
            card.Tapped += (_, args) =>
            {
                for (var source = args.OriginalSource as DependencyObject; source != null && source != card;
                     source = VisualTreeHelper.GetParent(source))
                    if (source is CheckBox) return;
                if (!download.IsEnabled) return;
                download.IsChecked = download.IsChecked != true;
                SelectDownload();
            };
            apply.Click += (_, _) =>
            {
                if (updating || !Current()) return;
                selection.SetApply(entry, apply.IsChecked == true);
                PlayThemeSound("toggle"); UpdateSelection(); WelcomeThemeFade(card);
            };
            if (preview.Visibility == Visibility.Visible)
                _ = _modules.Theme.RunAsync("WelcomeThemePreview", () => WelcomeThemePreviewAsync(previews, entry, image, placeholder, cancellation, Current));
        }

        all.Click += (_, _) =>
        {
            if (!Current() || _themePackStore is null) return;
            foreach (var entry in selection.Choices) selection.SetDownload(entry, true);
            PlayThemeSound("toggle"); UpdateSelection();
        };
        clear.Click += (_, _) => { selection.Clear(); PlayThemeSound("back"); UpdateSelection(); };
        void ShowCatalog(LauncherThemeCatalog? catalog)
        {
            selection.Refresh(catalog, _installedThemePacks, _incompatibleThemes);
            list.Children.Clear(); controls.Clear();
            foreach (var entry in selection.Choices) AddCard(entry);
            LayoutCards(list.ActualWidth > 0 ? list.ActualWidth : WelcomeHost.ActualWidth);
        }
        bool loading = false;
        bool loaded = false;
        async Task Load()
        {
            if (!Current() || loading) return;
            loading = true; retry.IsEnabled = false;
            status.Visibility = Visibility.Visible;
            status.Text = _text.Get("welcomeThemeLoading");
            try
            {
                var client = _welcomeSource.Catalog();
                var catalog = await client.FetchCombinedAsync(cancellation);
                if (!Current()) return;
                loaded = true;
                ShowCatalog(catalog);
                status.Text = catalog.Partial ? _text.Get("workshopThemesPartial")
                    : list.Children.Count == 0 ? _text.Get("welcomeThemeNoThemes") : "";
                status.Visibility = catalog.Partial || list.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                retry.Visibility = catalog.Partial ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) when (error is LauncherThemeCatalogException or HttpRequestException or IOException or InvalidDataException or ArgumentException or InvalidOperationException)
            {
                if (!Current()) return;
                ShowCatalog(null);
                status.Text = _text.Get(controls.Count == 0 ? "welcomeThemeOffline" : "welcomeThemeLocalOnly");
                retry.Visibility = Visibility.Visible;
            }
            finally { loading = false; if (Current()) { retry.IsEnabled = true; UpdateSelection(); LauncherCornerStyle.Sweep(body); } }
        }
        retry.Click += (_, _) => { PlayThemeSound("selected"); _ = _modules.Theme.RunAsync("welcome.catalog", Load); };
        ShowCatalog(null); UpdateSelection();
        body.Loaded += (_, _) => { if (Current() && !loaded && !loading && retry.Visibility != Visibility.Visible) _ = _modules.Theme.RunAsync("welcome.catalog", Load); };
        LauncherCornerStyle.Sweep(body);
        return body;
    }

    private static string WelcomeThemeSize(long bytes) => bytes >= 1_000_000
        ? (bytes / 1e6).ToString("N1", CultureInfo.CurrentCulture) + " MB"
        : (bytes / 1000d).ToString("N0", CultureInfo.CurrentCulture) + " KB";

    private void WelcomeThemeFade(FrameworkElement element)
    {
        if (_reduceMotion) { element.Opacity = 1; return; }
        var animation = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = .75 });
        animation.KeyFrames.Add(new SplineDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180)), Value = 1,
            KeySpline = new KeySpline { ControlPoint1 = new Point(.2, .75), ControlPoint2 = new Point(.25, 1) } });
        Storyboard.SetTarget(animation, element); Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard(); storyboard.Children.Add(animation); storyboard.Begin();
    }

    private async Task WelcomeThemePreviewAsync(WelcomeThemePreviews previews, LauncherThemeCatalogEntry entry, Image image, TextBlock placeholder,
        CancellationToken cancellation, Func<bool> current)
    {
        try
        {
            await previews.ShowAsync(entry.Id, entry.Version, entry.PreviewImage, ShowCoverAsync, cancellation);
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException or ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        { /* Artwork is cosmetic; catalogue selection remains usable. */ }

        async Task ShowCoverAsync(Stream stream)
        {
            var bitmap = new BitmapImage { DecodePixelWidth = 480, DecodePixelHeight = 270 };
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            if (!current()) return;
            image.Source = bitmap; image.Opacity = 1; placeholder.Visibility = Visibility.Collapsed; WelcomeThemeFade(image);
        }
    }
}
