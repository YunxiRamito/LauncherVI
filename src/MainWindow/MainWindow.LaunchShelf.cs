using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _shelfDirty = true;
    private string _buildSelectionKey = "";
    private int _buildSlots;
    private int _travelDirection = 1;
    private bool _slimShelf;

    private sealed record BuildTarget(string Repo, string Name);
    private static bool SameId(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void OpenCatalogFromPicker()
    {
        HideFramePreview();
        if (OnLaunchPage && _homeRepository.Length > 0 && _homeRepository != CustomRepositoryId)
            RepositoryPickerPanel.ShowVersion(_homeRepository, RepositoryPickerPanel.SelectedVersion);
        else RepositoryPickerPanel.Show(SelectedRepository);
    }

    private void ShelfBrowse_Click(object sender, RoutedEventArgs args)
    {
        if (MainInteractionBlocked) return;
        HideFramePreview();
        RepositoryPickerPanel.Show(SelectedRepository);
    }

    private void InvalidateShelf()
    {
        _shelfDirty = true;
        RefreshShelf();
    }

    private Button? CurrentShelfButton() => ShelfItems.Children.OfType<Button>()
        .FirstOrDefault(item => item.Tag is string id && SameId(id, _homeRepository))
        ?? ShelfItems.Children.OfType<Button>().FirstOrDefault();

    private Button? FirstBuildButton() => !OnLaunchPage || LaunchBuilds.Visibility != Visibility.Visible ? null
        : BuildChoices.Children.OfType<Button>()
        .FirstOrDefault(item => item.Tag is BuildTarget id && SameId(id.Name, RepositoryPickerPanel.SelectedVersion))
        ?? BuildChoices.Children.OfType<Button>().FirstOrDefault();

    private void RefreshShelf()
    {
        if (!OnLaunchPage || _closed) return;
        bool refreshed = _shelfDirty;
        if (refreshed)
        {
            _shelfDirty = false;
            var projectList = RepositoryPickerPanel.VisibleProjects().ToList();
            string? focus = (Root.XamlRoot is { } root && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is Button b
                && b.Parent == ShelfItems) ? b.Tag as string : null;
            ShelfItems.Children.Clear();
            foreach (var project in projectList)
                ShelfItems.Children.Add(ProjectButton(project));
            ShelfStatus.Text = projectList.Count == 0 ? RepositoryPickerPanel.CatalogStatus : string.Empty;
            ShelfStatus.Visibility = projectList.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (focus is not null)
                ShelfItems.Children.OfType<Button>().FirstOrDefault(b => b.Tag is string id && SameId(id, focus))?.Focus(FocusState.Keyboard);
        }
        foreach (var item in ShelfItems.Children.OfType<Button>())
        {
            bool now = SameId((string)item.Tag, _homeRepository);
            item.Background = (Brush)Root.Resources[now ? "CommandFillBrush" : "TransparentShellBrush"];
            item.BorderBrush = (Brush)Root.Resources[now ? "CommandEdgeBrush" : "TransparentShellBrush"];
            if (item.Content is Grid row && row.Children[^1] is FontIcon check)
                check.Visibility = now ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetItemStatus(item, now ? _text.Get("shellActive") : string.Empty);
        }
        if ((refreshed || !_buildSelectionKey.StartsWith(_homeRepository + "|", StringComparison.OrdinalIgnoreCase)) && CurrentShelfButton() is { } active)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!active.IsLoaded || !OnLaunchPage || active.Parent != ShelfItems) return;
                var top = active.TransformToVisual(ShelfScroll).TransformPoint(new(0, 0)).Y;
                if (top < 0 || top + active.ActualHeight > ShelfScroll.ViewportHeight)
                    ShelfScroll.ChangeView(null, ShelfScroll.VerticalOffset + top - (ShelfScroll.ViewportHeight - active.ActualHeight) / 2, null, true);
            });
        RenderBuildChoices(refreshed);
    }

    private Button ProjectButton(RepositoryRecord project)
    {
        string id = project.Repo;
        string name = RepositoryColors.Label(id);
        var tone = _highContrast ? (Brush)Root.Resources["TextBrush"]
            : new SolidColorBrush(RepositoryColors.Highlight(id, _palette.IsDark));
        var row = new Grid { ColumnSpacing = _slimShelf ? 7 : 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var swatch = new Border
        {
            Height = _slimShelf ? 10 : 14, Width = _slimShelf ? 10 : 14, CornerRadius = new CornerRadius(7),
            VerticalAlignment = VerticalAlignment.Center, Background = tone
        };
        row.Children.Add(swatch);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        bool recommended = RepositoryPickerPanel.IsRecommended(id);
        var title = new TextBlock
        {
            Text = name, FontSize = _slimShelf ? 14 : 17, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Root.Resources["TextBrush"], TextTrimming = TextTrimming.CharacterEllipsis
        };
        texts.Children.Add(recommended ? RepositoryPickerPanel.WithRecommendation(title) : title);
        if (!_slimShelf)
        {
            texts.Children.Add(new TextBlock
            {
                Text = id.Split('/')[0], FontSize = 12, Foreground = (Brush)Root.Resources["MutedBrush"],
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);
        var selected = new FontIcon { Glyph = "\uE73E", FontSize = 14, Foreground = tone };
        row.Children.Add(selected);
        Grid.SetColumn(selected, 2);
        var button = new Button
        {
            Style = (Style)Root.Resources["HomeCommand"],
            IsTabStop = Stage.IsHitTestVisible, Tag = id, Content = row, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = _slimShelf ? 42 : 59, Padding = new Thickness(_slimShelf ? 7 : 13, 0, _slimShelf ? 7 : 13, 0)
        };
        AutomationProperties.SetName(button, recommended
            ? $"{name} · {_text.Get("repositoryRecommended")} · {id}" : $"{name} · {id}");
        AutomationProperties.SetAutomationId(button, "ShelfProject_" + id);
        ToolTipService.SetToolTip(button, id);
        button.Click += Project_Click;
        return button;
    }

    private void Project_Click(object sender, RoutedEventArgs args)
    {
        if (MainInteractionBlocked || sender is not Button { Tag: string id } item) return;
        HideFramePreview();
        if (SameId(id, _homeRepository)) return;
        var buttons = ShelfItems.Children.OfType<Button>().ToList();
        _travelDirection = buttons.IndexOf(item) < buttons.FindIndex(b => b.Tag is string name && SameId(name, _homeRepository)) ? -1 : 1;
        if (!RepositoryPickerPanel.SelectFromShelf(id, null))
            RepositoryPickerPanel.ShowVersion(id, "");
    }

    private void RenderBuildChoices(bool force)
    {
        string selected = RepositoryPickerPanel.SelectedVersion;
        RefreshSelectedFps();
        string key = $"{_homeRepository}|{selected}|{_buildSlots}";
        if (!force && key == _buildSelectionKey) return;
        _buildSelectionKey = key;
        bool restore = Root.XamlRoot is { } root && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is Button focused
            && focused.Parent == BuildChoices && focused.FocusState == FocusState.Keyboard;
        HideFramePreview();
        BuildChoices.Children.Clear();
        var builds = RepositoryPickerPanel.VisibleBuilds(_homeRepository).ToList();
        var displayed = builds.Take(_buildSlots).ToList();
        if (displayed.Count > 0 && !displayed.Any(v => SameId(v.Name, selected))
            && builds.FirstOrDefault(v => SameId(v.Name, selected)) is { } current)
            displayed[^1] = current;
        foreach (var build in displayed)
        {
            var target = new BuildTarget(_homeRepository, build.Name);
            bool chosen = SameId(selected, build.Name);
            var view = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (!build.IsLauncherCompatible)
                view.Children.Add(new FontIcon { Glyph = "\uE896", FontSize = 13 });
            else if (chosen)
                view.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 13 });
            view.Children.Add(new TextBlock
            {
                Text = build.DisplayName, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = _slimShelf ? 100 : 120
            });
            var button = new Button
            {
                IsTabStop = Stage.IsHitTestVisible, Style = (Style)Root.Resources["HomeCommand"], Tag = target, Content = view, Height = 39,
                Padding = new Thickness(10, 0, 10, 0),
                Foreground = (Brush)Root.Resources[chosen ? "GreetingAccentBrush" : "TextBrush"],
                BorderBrush = (Brush)Root.Resources[chosen ? "GreetingAccentBrush" : "CommandEdgeBrush"]
            };
            AutomationProperties.SetName(button, $"{target.Repo} · {build.DisplayName}");
            AutomationProperties.SetAutomationId(button, "ShelfVersion_" + target.Name);
            if (!build.IsLauncherCompatible)
            {
                string reason = build.LauncherRequirementLabel(_text.Language);
                AutomationProperties.SetItemStatus(button, reason);
                ToolTipService.SetToolTip(button, reason);
            }
            else if (chosen) AutomationProperties.SetItemStatus(button, _text.Get("shellActive"));
            button.Click += BuildChoice_Click;
            BindFramePreview(button);
            BuildChoices.Children.Add(button);
        }
        BuildChoices.Visibility = displayed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BuildStatus.Visibility = displayed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BuildStatus.Text = _homeRepository.Length == 0 ? _text.Get("shellProjects")
            : _homeRepository == CustomRepositoryId ? _text.Get("customRepository") : _text.Get("repositoryNoCompatibleVersions");
        PositionSelectedFps();
        if (restore) FirstBuildButton()?.Focus(FocusState.Keyboard);
    }

    private void BuildChoice_Click(object sender, RoutedEventArgs args)
    {
        if (MainInteractionBlocked || sender is not Button { Tag: BuildTarget target }) return;
        HideFramePreview();
        if (!SameId(target.Repo, _homeRepository)) return;
        if (!RepositoryPickerPanel.SelectFromShelf(target.Repo, target.Name))
            RepositoryPickerPanel.ShowVersion(target.Repo, target.Name);
    }
}
