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
    private readonly Dictionary<string, LauncherThemeCatalogEntry> _welcomeThemeChoices = new(StringComparer.Ordinal);
    private readonly HashSet<string> _welcomeThemeSelected = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _welcomeThemePreviewCache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _welcomeThemePreviewSlots = new(3);
    private CancellationTokenSource? _welcomeThemePickerCancellation;
    private string? _welcomeApplyThemeId;
    private bool _welcomeUseThemeSounds;
    private int _welcomeThemePickerGeneration;

    private IReadOnlyList<LauncherThemeCatalogEntry> WelcomeThemeDownloads =>
        _welcomeThemeSelected.Where(id => !_installedThemePacks.Any(pack => pack.Id == id))
            .Where(_welcomeThemeChoices.ContainsKey).Select(id => _welcomeThemeChoices[id]).ToArray();
    private string? WelcomeApplyThemeId => _welcomeApplyThemeId;
    private bool WelcomeUseThemeSounds => _welcomeUseThemeSounds;

    private void StopWelcomeThemePicker()
    {
        _welcomeThemePickerGeneration++;
        _welcomeThemePickerCancellation?.Cancel();
        _welcomeThemePickerCancellation?.Dispose();
        _welcomeThemePickerCancellation = null;
        _welcomeThemePreviewCache.Clear();
    }

    private FrameworkElement CreateWelcomeThemePicker(LauncherDialogTheme theme)
    {
        StopWelcomeThemePicker();
        _welcomeThemeChoices.Clear();
        _welcomeThemeSelected.Clear();
        _welcomeApplyThemeId = null;
        _welcomeUseThemeSounds = _appearance.SoundMode == "theme" && LauncherThemeDefaults.HasBuiltInSounds();
        _welcomeThemePickerCancellation = CancellationTokenSource.CreateLinkedTokenSource(_modules.Token);
        var cancellation = _welcomeThemePickerCancellation.Token;
        int generation = _welcomeThemePickerGeneration;
        bool Current() => !_closed && !cancellation.IsCancellationRequested && generation == _welcomeThemePickerGeneration;
        bool Installed(string id) => _installedThemePacks.Any(pack => pack.Id == id);
        bool Compatible(LauncherThemeCatalogEntry entry) => LauncherVersionRequirement.Allows(entry.MinLauncherVersion);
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
                foreach (var (id, row) in controls)
                {
                    row.Download.IsChecked = _welcomeThemeSelected.Contains(id);
                    row.Apply.IsChecked = _welcomeApplyThemeId == id;
                    row.Card.BorderBrush = new SolidColorBrush(_welcomeApplyThemeId == id ? theme.Accent : theme.Line);
                    row.Card.Background = new SolidColorBrush(!_highContrast && (_welcomeThemeSelected.Contains(id) || _welcomeApplyThemeId == id) ? _shellPalette.AccentSoft : theme.Surface);
                }
                var downloads = WelcomeThemeDownloads;
                total.Text = string.Format(CultureInfo.CurrentCulture, _text.Get("welcomeThemeSelectionFormat"), downloads.Count,
                    WelcomeThemeSize(downloads.Sum(entry => entry.SizeBytes)));
                current.Text = _welcomeApplyThemeId is { } selected && _welcomeThemeChoices.TryGetValue(selected, out var entry)
                    ? string.Format(CultureInfo.CurrentCulture, _text.Get("welcomeThemeCurrentFormat"), entry.DisplayName)
                    : _text.Get("welcomeThemeNoCurrent");
                // The offline and loading states have no selection to manage yet.
                // Installed themes remain usable even if refreshing the catalog fails.
                bool downloadable = _themePackStore is not null &&
                    _welcomeThemeChoices.Values.Any(entry => !Installed(entry.Id) && Compatible(entry));
                bool selectedAny = _welcomeThemeSelected.Count != 0 || _welcomeApplyThemeId is not null;
                hint.Visibility = total.Visibility = all.Visibility = downloadable ? Visibility.Visible : Visibility.Collapsed;
                all.IsEnabled = downloadable;
                clear.IsEnabled = selectedAny;
                clear.Visibility = downloadable || selectedAny ? Visibility.Visible : Visibility.Collapsed;
                actions.Visibility = retry.Visibility == Visibility.Visible || clear.Visibility == Visibility.Visible
                    ? Visibility.Visible : Visibility.Collapsed;
                current.Visibility = sounds.Visibility = downloadable || _welcomeApplyThemeId is not null
                    ? Visibility.Visible : Visibility.Collapsed;
                list.Visibility = controls.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                sounds.IsEnabled = _welcomeApplyThemeId is not null;
            }
            finally { updating = false; }
        }

        void AddCard(LauncherThemeCatalogEntry entry)
        {
            if (_welcomeThemeChoices.ContainsKey(entry.Id)) return;
            _welcomeThemeChoices[entry.Id] = entry;
            bool installed = Installed(entry.Id);
            bool compatible = Compatible(entry);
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
                details.Children.Add(LauncherDialog.Text(LauncherVersionRequirement.Label(entry.MinLauncherVersion, _text.Language), theme with { Text = theme.Muted }, fontSize: 12));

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
                if (updating) return;
                if (download.IsChecked == true) _welcomeThemeSelected.Add(entry.Id);
                else { _welcomeThemeSelected.Remove(entry.Id); if (_welcomeApplyThemeId == entry.Id) _welcomeApplyThemeId = null; }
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
                if (updating) return;
                _welcomeApplyThemeId = apply.IsChecked == true ? entry.Id : null;
                if (_welcomeApplyThemeId is not null && !installed) _welcomeThemeSelected.Add(entry.Id);
                PlayThemeSound("toggle"); UpdateSelection(); WelcomeThemeFade(card);
            };
            if (preview.Visibility == Visibility.Visible)
                _ = WelcomeThemePreviewAsync(entry, image, placeholder, cancellation, Current);
        }

        all.Click += (_, _) =>
        {
            foreach (var entry in _welcomeThemeChoices.Values.Where(entry => Compatible(entry) && !Installed(entry.Id)))
                if (_themePackStore is not null) _welcomeThemeSelected.Add(entry.Id);
            PlayThemeSound("toggle"); UpdateSelection();
        };
        clear.Click += (_, _) => { _welcomeThemeSelected.Clear(); _welcomeApplyThemeId = null; PlayThemeSound("back"); UpdateSelection(); };
        void AddInstalled()
        {
            foreach (var pack in _installedThemePacks)
                AddCard(new LauncherThemeCatalogEntry(pack.Id, pack.DisplayName, pack.GameVariant, "installed", 0, new string('0', 64),
                    new Uri("https://example.invalid/installed"), null, new Dictionary<string, string>()));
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
                var client = new LauncherThemeCatalogClient(LauncherHttpAccess.Client);
                var catalog = await client.FetchAsync(cancellation);
                if (!Current()) return;
                loaded = true;
                // Replace local placeholder rows with the catalogue's real metadata.
                list.Children.Clear(); controls.Clear(); _welcomeThemeChoices.Clear();
                foreach (var entry in catalog.Packs) AddCard(entry);
                AddInstalled();
                LayoutCards(list.ActualWidth);
                status.Text = list.Children.Count == 0 ? _text.Get("welcomeThemeNoThemes") : "";
                status.Visibility = list.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                retry.Visibility = Visibility.Collapsed;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) when (error is LauncherThemeCatalogException or HttpRequestException or IOException or ArgumentException or InvalidOperationException)
            {
                if (!Current()) return;
                status.Text = _text.Get(controls.Count == 0 ? "welcomeThemeOffline" : "welcomeThemeLocalOnly");
                retry.Visibility = Visibility.Visible;
            }
            finally { loading = false; if (Current()) { retry.IsEnabled = true; UpdateSelection(); LauncherCornerStyle.Sweep(body); } }
        }
        retry.Click += (_, _) => { PlayThemeSound("selected"); _ = Load(); };
        AddInstalled(); LayoutCards(WelcomeHost.ActualWidth); UpdateSelection();
        body.Loaded += (_, _) => { if (Current() && !loaded && !loading && retry.Visibility != Visibility.Visible) _ = Load(); };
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

    private async Task WelcomeThemePreviewAsync(LauncherThemeCatalogEntry entry, Image image, TextBlock placeholder,
        CancellationToken cancellation, Func<bool> current)
    {
        bool entered = false;
        try
        {
            await _welcomeThemePreviewSlots.WaitAsync(cancellation); entered = true;
            if (!current()) return;
            using var cover = LauncherThemePreview.Open(entry.Id, entry.Version);
            if (cover is not null)
            {
                await ShowCoverAsync(cover);
                return;
            }
            if (entry.PreviewImage is not { } address) return;
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0) return;
            if (!_welcomeThemePreviewCache.TryGetValue(address, out var bytes))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                using var response = await LauncherHttpAccess.Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                var final = response.RequestMessage?.RequestUri;
                if (final is null || final.Scheme != uri.Scheme || final.Authority != uri.Authority || response.Content.Headers.ContentLength > 2 * 1024 * 1024) return;
                using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var buffer = new MemoryStream();
                var chunk = new byte[16384];
                int read;
                while ((read = await input.ReadAsync(chunk.AsMemory(), timeout.Token)) != 0)
                { if (buffer.Length + read > 2 * 1024 * 1024) return; buffer.Write(chunk, 0, read); }
                bytes = buffer.ToArray();
                if (_welcomeThemePreviewCache.Values.Sum(value => (long)value.Length) + bytes.Length <= 8 * 1024 * 1024)
                    _welcomeThemePreviewCache[address] = bytes;
            }
            if (!current()) return;
            using var stream = new MemoryStream(bytes, writable: false);
            await ShowCoverAsync(stream);
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException or ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        { /* Artwork is cosmetic; catalogue selection remains usable. */ }
        finally { if (entered) _welcomeThemePreviewSlots.Release(); }

        async Task ShowCoverAsync(Stream stream)
        {
            var bitmap = new BitmapImage { DecodePixelWidth = 480, DecodePixelHeight = 270 };
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            if (!current()) return;
            image.Source = bitmap; image.Opacity = 1; placeholder.Visibility = Visibility.Collapsed; WelcomeThemeFade(image);
        }
    }
}
