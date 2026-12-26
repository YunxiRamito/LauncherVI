using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;

namespace LauncherVI;

/// <summary>Full editor. Keep navigation and individual fields alive when the available width changes.</summary>
internal sealed class FullProfileTab
{
    internal PortProfilePage Page { get; }
    internal Button Button { get; }
    private readonly TextBlock _title;
    private readonly Border _marker;
    private readonly Brush _text, _muted;
    private readonly string _fullTitle, _shortTitle;

    internal FullProfileTab(PortProfilePage page, string locale, ResourceDictionary palette, bool animate, string? compactTitle)
    {
        Page = page;
        _text = (Brush)palette["PaneTextBrush"];
        _muted = (Brush)palette["PaneMutedBrush"];
        string title = page.Title(locale);
        // The filtered count is in the table header. Older profiles also put it in the tab title.
        string suffix = $"({page.Sections.Sum(section => section.Options.Count)})";
        if (page.Searchable && title.EndsWith(suffix, StringComparison.Ordinal))
            title = title[..^suffix.Length].TrimEnd();
        _fullTitle = title;
        _shortTitle = compactTitle ?? title;
        _title = new TextBlock
        {
            Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 5, 5, 9),
        };
        _marker = new Border
        {
            Background = (Brush)palette["PaneAccentBrush"], Height = 3, CornerRadius = new CornerRadius(1.5),
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        var content = new Grid { MinHeight = 36 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18, GridUnitType.Star) });
        Grid.SetColumnSpan(_title, 3);
        Grid.SetColumn(_marker, 1);
        content.Children.Add(_title);
        content.Children.Add(_marker);
        var clear = new SolidColorBrush(Colors.Transparent);
        Button = new Button
        {
            Style = (Style)palette["PaneSubPagePillStyle"],
            Content = content, Tag = page.Id, Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            Background = clear, BorderBrush = clear, BorderThickness = new Thickness(1),
        };
        if (animate) LauncherButtonMotion.AttachFade(_marker);
        AutomationProperties.SetAutomationId(Button, "PortProfileTab_" + page.Id);
        AutomationProperties.SetName(Button, title);
        string description = page.Description(locale);
        ToolTipService.SetToolTip(Button, description.Length > 0 ? $"{title}\n{description}" : title);
    }

    internal void Update(string activeId, int modified, string modifiedLabel)
    {
        bool active = string.Equals(Page.Id, activeId, StringComparison.OrdinalIgnoreCase);
        _marker.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        _title.Foreground = active ? _text : _muted;
        AutomationProperties.SetItemStatus(Button, modified > 0 ? $"{modifiedLabel} {modified}" : string.Empty);
    }

    internal static Grid CreateStrip(IReadOnlyList<FullProfileTab> tabs)
    {
        var strip = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        if (tabs.Count == 0) return strip;
        // Use measured localized labels. Long words can still wrap within each tab.
        double preferred = 86, compactWidth = 70;
        foreach (var tab in tabs)
        {
            tab._title.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            preferred = Math.Max(preferred, tab._title.DesiredSize.Width + 7);
            tab._title.Text = tab._shortTitle;
            tab._title.FontSize = 12;
            tab._title.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            compactWidth = Math.Max(compactWidth, tab._title.DesiredSize.Width + 6);
            strip.Children.Add(tab.Button);
        }
        int previous = 0;
        void ArrangeTabs(double width)
        {
            // Balance the last row (e.g. 3 + 2), keeping the same Button instances and focus.
            bool compact = width < preferred * tabs.Count;
            foreach (var tab in tabs)
            {
                tab._title.Text = compact ? tab._shortTitle : tab._fullTitle;
                tab._title.FontSize = compact ? 12 : 13;
            }
            int capacity = Math.Clamp((int)(width / (compact ? compactWidth : preferred)), width >= 270 ? 2 : 1, 6);
            int rows = (tabs.Count + capacity - 1) / capacity;
            if (previous == rows) return;
            previous = rows;
            int wide = (tabs.Count + rows - 1) / rows;
            int narrow = tabs.Count / rows;
            int columns = wide == narrow ? wide : wide * narrow;
            strip.RowDefinitions.Clear();
            strip.ColumnDefinitions.Clear();
            for (int c = 0; c < columns; c++)
                strip.ColumnDefinitions.Add(new ColumnDefinition());
            for (int r = 0, i = 0; r < rows; r++)
            {
                strip.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                int span = columns / (r < tabs.Count % rows ? wide : narrow);
                for (int c = 0; c < columns; c += span)
                {
                    var button = tabs[i++].Button;
                    Grid.SetRow(button, r);
                    Grid.SetColumn(button, c);
                    Grid.SetColumnSpan(button, span);
                }
            }
        }
        ArrangeTabs(400);
        strip.SizeChanged += (_, args) => ArrangeTabs(args.NewSize.Width);
        LauncherCornerStyle.Sweep(strip);
        return strip;
    }
}

public sealed partial class LaunchParamsPane
{
    // One layout for captions and values. Reserve the reset column even for clean rows.
    private static Grid FullField(FrameworkElement heading, FrameworkElement input, Button? reset = null,
        bool wideInput = false)
    {
        var row = new Grid { ColumnSpacing = 7 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(182) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        heading.VerticalAlignment = input.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(input, 1);
        row.Children.Add(heading);
        row.Children.Add(input);
        if (reset is not null)
        {
            Grid.SetColumn(reset, 2);
            row.Children.Add(reset);
        }
        row.SizeChanged += (sender, args) =>
        {
            var grid = (Grid)sender;
            bool narrow = args.NewSize.Width < 370;
            bool stack = wideInput || args.NewSize.Width < 336;
            if (grid.ColumnSpacing != (narrow ? 4 : 7))
            {
                grid.ColumnSpacing = narrow ? 4 : 7;
                grid.ColumnDefinitions[2].Width = new GridLength(narrow ? 24 : 30);
            }
            // Long wrapping captions can displace a star column constrained by MinWidth.
            // Compute the same value width for every row and the table header.
            double available = args.NewSize.Width - grid.ColumnSpacing * 2 - grid.ColumnDefinitions[2].Width.Value;
            // At 150% scale, leave room for the localized desktop resolution and
            // default suffix without taking more than half of a compact row.
            double minimum = narrow ? 154 : Math.Clamp(Math.Floor(available / 2), 182, 208);
            double valueWidth = stack ? 0 : Math.Max(minimum, Math.Round(available * 4 / 11));
            if (grid.ColumnDefinitions[1].Width.Value != valueWidth)
                grid.ColumnDefinitions[1].Width = new GridLength(valueWidth);
            if (stack == (Grid.GetRow(input) == 1)) return;
            Grid.SetColumnSpan(heading, stack ? 2 : 1);
            Grid.SetRow(input, stack ? 1 : 0);
            Grid.SetColumn(input, stack ? 0 : 1);
            Grid.SetColumnSpan(input, stack ? 3 : 1);
            grid.RowSpacing = stack ? 6 : 0;
        };
        return row;
    }

    private void AddProfileFilterBar(string placeholder, Action filter, Button? resetAll = null)
    {
        _activeFilter = filter;
        var bar = _filterBar = new Grid { ColumnSpacing = 6, Margin = new Thickness(0, 4, 0, 2) };
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var search = _filterSearch = new TextBox
        {
            Text = _advancedSearchQuery, PlaceholderText = placeholder, MinWidth = 0,
            FontSize = 13, XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Disabled,
        };
        AutomationProperties.SetAutomationId(search, "PortProfileSearchBox");
        AutomationProperties.SetName(search, placeholder);
        search.TextChanged += (_, _) =>
        {
            if (_profileLoading || search != _filterSearch || _advancedSearchQuery == search.Text) return;
            _advancedSearchQuery = search.Text;
            filter();
        };
        bar.Children.Add(search);
        _subPageFocusStops.Add(search);

        var only = _modifiedFilterButton = new Button
        {
            Style = (Style)Resources["PaneSecondaryButtonStyle"], MinHeight = 32, FontSize = 13,
            Padding = new Thickness(11, 5, 11, 5),
        };
        AutomationProperties.SetAutomationId(only, "PortProfileModifiedOnlyToggle");
        void ToggleModified()
        {
            if (only != _modifiedFilterButton) return;
            _advancedModifiedOnly = !_advancedModifiedOnly;
            SoundRequested?.Invoke(this, "toggle");
            filter();
        }
        only.Click += (_, _) => ToggleModified();
        only.KeyDown += (_, args) =>
        {
            if (args.Handled || args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            ToggleModified();
        };
        Grid.SetColumn(only, 1);
        bar.Children.Add(only);
        _subPageFocusStops.Add(only);
        if (resetAll is not null)
        {
            Grid.SetColumn(resetAll, 2);
            bar.Children.Add(resetAll);
            _subPageFocusStops.Add(resetAll);
        }
        SubPageContentHost.Children.Add(bar);
        UpdatePortProfileResponsiveLayout();
    }

    private void UpdateProfileFilterCount(int modified)
    {
        if (_modifiedFilterButton is not { } only) return;
        string label = string.Format(CultureInfo.CurrentCulture, TextOr("paramsFlyoutModifiedFormat", "仅已改 {0}"), modified);
        if (only.Content is not TextBlock value)
        {
            value = new TextBlock();
            AutomationProperties.SetAutomationId(value, "PortProfileModifiedCount");
            only.Content = value;
        }
        value.Text = label;
        AutomationProperties.SetName(only, label);
        AutomationProperties.SetItemStatus(only, _advancedModifiedOnly ? TextOr("portProfileModifiedOnly", "仅看已修改") : "");
        only.BorderBrush = (Brush)Resources[_advancedModifiedOnly ? "PaneAccentBrush" : "PaneLineBrush"];
        only.Background = (Brush)Resources[_advancedModifiedOnly ? "PaneAccentSoftBrush" : "PaneCommandBrush"];
        only.Foreground = (Brush)Resources[_advancedModifiedOnly ? "PaneOnAccentSoftBrush" : "PaneTextBrush"];
    }

    private Border CreateProfileEmptyState()
    {
        var clear = new Button
        {
            Style = (Style)Resources["PaneSecondaryButtonStyle"],
            Content = TextOr("portProfileShowAll", "显示全部"),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(clear, "PortProfileShowAll");
        clear.Click += (_, _) =>
        {
            if (_filterSearch is null) return;
            _advancedSearchQuery = string.Empty;
            _advancedModifiedOnly = false;
            _filterSearch.Text = string.Empty;
            _activeFilter?.Invoke();
            _filterSearch.Focus(FocusState.Programmatic);
            SoundRequested?.Invoke(this, "select");
        };
        _subPageFocusStops.Add(clear);
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock
        {
            Style = (Style)Resources["PaneHintStyle"], Text = TextOr("portProfileNoMatches", "没有匹配项"),
            TextAlignment = TextAlignment.Center,
        });
        stack.Children.Add(clear);
        return new Border
        {
            Style = (Style)Resources["PaneCardStyle"], BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed, Padding = new Thickness(8, 24, 8, 24), Child = stack,
        };
    }

    private void RenderSearchablePage(PortLaunchProfile profile, PortProfilePage page)
    {
        string locale = CurrentLocale;
        if (page.Searchable)
        {
            string resetLabel = TextOr("portProfileResetPage", "全部恢复默认");
            string resetShort = TextOr("portProfileResetPageShort", CurrentLocale switch
            {
                "zh-Hant" => "重設本頁",
                "en" => "Reset page",
                "ja" => "ページ初期化",
                _ => "重置本页",
            });
            var reset = _searchableResetAllButton = new Button
            {
                Style = (Style)Resources["PaneSecondaryButtonStyle"], MinHeight = 32, Padding = new Thickness(9, 5, 9, 5),
                Content = CreateIconTextContent("\uE777", resetShort),
            };
            AutomationProperties.SetAutomationId(reset, "PortProfileResetPageButton");
            AutomationProperties.SetName(reset, resetLabel);
            ToolTipService.SetToolTip(reset, resetLabel);
            reset.Click += (_, _) => ConfirmResetSearchablePageAsync(profile);
        }
        AddProfileFilterBar(TextOr("portProfileFilterPlaceholder", "搜索参数或值"), ApplyAdvancedFilter, _searchableResetAllButton);

        _optionCountLabel = new TextBlock { Style = (Style)Resources["PaneHintStyle"] };
        AutomationProperties.SetAutomationId(_optionCountLabel, "PortProfileVisibleCount");
        var caption = FullField(_optionCountLabel, new TextBlock
        {
            Text = TextOr("portProfileValueColumn", "当前值"), Style = (Style)Resources["PaneHintStyle"],
            TextAlignment = TextAlignment.Center,
        });
        caption.Margin = new Thickness(12, 0, 12, -3);
        SubPageContentHost.Children.Add(caption);

        _searchableEmptyCard = CreateProfileEmptyState();
        _pendingProfileRows = BuildSearchableRows(profile, page, locale).GetEnumerator();
        AppendProfileRows(_pendingProfileRows, initial: true);
    }

    private IEnumerable<OptionBinding> BuildSearchableRows(PortLaunchProfile profile, PortProfilePage page, string locale)
    {
        foreach (var section in page.Sections)
        {
            var options = section.Options.Where(o => !o.Kind.Equals("keybinds", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (options.Length == 0) continue;
            var body = new StackPanel();
            if (_profileMotion)
                body.ChildrenTransitions = new TransitionCollection { new RepositionThemeTransition() };
            var stack = new StackPanel();
            string sectionTitle = section.Title(locale);
            string sectionDescription = section.Description(locale);
            Button? expander = null;
            bool collapsible = section.Collapsible && sectionTitle.Length > 0;
            if (collapsible || (page.Sections.Count > 1 && sectionTitle.Length > 0))
            {
                var heading = new TextBlock
                {
                    Text = sectionTitle, FontWeight = FontWeights.SemiBold, Style = (Style)Resources["PaneHintStyle"],
                    Margin = new Thickness(0, 8, 0, 0),
                };
                AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
                if (HasDistinctDescription(sectionTitle, sectionDescription))
                    ToolTipService.SetToolTip(heading, sectionDescription);
                if (collapsible)
                {
                    var arrow = new FontIcon
                    {
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = 11, Foreground = (Brush)Resources["PaneMutedBrush"],
                    };
                    heading.Margin = new Thickness(0);
                    var grid = new Grid { ColumnSpacing = 8 };
                    grid.ColumnDefinitions.Add(new ColumnDefinition());
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    grid.Children.Add(heading);
                    Grid.SetColumn(arrow, 1);
                    grid.Children.Add(arrow);
                    expander = new Button
                    {
                        Style = (Style)Resources["PaneSubPagePillStyle"], Background = new SolidColorBrush(Colors.Transparent),
                        BorderThickness = new Thickness(0), Padding = new Thickness(0, 4, 0, 4), Content = grid,
                    };
                    AutomationProperties.SetAutomationId(expander, $"PortSectionToggle_{section.Id}");
                    AutomationProperties.SetName(expander, sectionTitle);
                    void UpdateArrow() => arrow.Glyph = body.Visibility == Visibility.Visible ? "\uE70E" : "\uE70D";
                    body.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdateArrow());
                    UpdateArrow();
                    expander.Click += (_, _) =>
                    {
                        bool expand = body.Visibility != Visibility.Visible;
                        _sectionExpandedState[section.Id] = expand;
                        body.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
                        SoundRequested?.Invoke(this, "select");
                    };
                    stack.Children.Add(expander);
                    _subPageFocusStops.Add(expander);
                }
                else stack.Children.Add(heading);
            }

            stack.Children.Add(body);
            var card = new Border
            {
                Style = (Style)Resources["PaneCardStyle"], Padding = new Thickness(12, 0, 12, 0),
                BorderThickness = new Thickness(0), Child = stack,
            };
            var group = new SearchableSectionEntry
            {
                Card = card, Body = body, Expander = expander, SectionId = section.Id,
                InitiallyExpanded = !collapsible || section.DefaultExpanded, Items = [],
            };
            if (collapsible && !_sectionExpandedState.GetValueOrDefault(section.Id, group.InitiallyExpanded))
                body.Visibility = Visibility.Collapsed;
            _searchableSections.Add(group);
            SubPageContentHost.Children.Add(card);
            foreach (var option in options)
            {
                OptionBinding binding = BuildOptionRow(profile, option, locale, page.Searchable);
                _activeOptionBindings.Add(binding);
                if (binding.ResetButton is { } resetItem) _subPageFocusStops.Add(resetItem);
                var divider = new Border { Height = 1, Background = (Brush)Resources["PaneLineBrush"], Opacity = 0.6 };
                if (group.Items.Count == 0) divider.Visibility = Visibility.Collapsed;
                var row = new StackPanel();
                if (_profileMotion) LauncherButtonMotion.AttachFade(row);
                row.Children.Add(divider);
                binding.RowRoot.Margin = new Thickness(0, 9, 0, 9);
                row.Children.Add(binding.RowRoot);
                body.Children.Add(row);
                string text = string.Join(' ', option.Key, option.TargetKey, option.Label(locale), option.Description(locale),
                    VodkaAspectEditor.Supports(profile, option) ? VodkaAspectEditor.Label(locale) : string.Empty, sectionTitle);
                group.Items.Add(new SearchableOptionEntry
                {
                    Option = option, Binding = binding, Container = row, Divider = divider, SearchText = text,
                });
                yield return binding;
            }
        }
    }

    private void ApplyAdvancedFilter()
    {
        if (_activeProfile is null || _optionCountLabel is null || _searchableEmptyCard is null) return;
        string[] tokens = _advancedSearchQuery.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var stored = LauncherRuntime.Settings.PortProfileValuesFor(_activeRepo);
        bool filtering = tokens.Length > 0 || _advancedModifiedOnly;
        int visible = 0, modifiedCount = 0;

        foreach (var group in _searchableSections)
        {
            int inGroup = 0;
            foreach (var item in group.Items)
            {
                bool modified = LauncherPortProfiles.IsModified(_activeProfile, item.Option, stored, _settingsIni, _controlsIni);
                if (modified) modifiedCount++;
                bool match = !_advancedModifiedOnly || modified;
                if (match && tokens.Length > 0)
                {
                    string value = LauncherPortProfiles.ResolveEffectiveValue(_activeProfile, item.Option, stored, _settingsIni, _controlsIni);
                    string displayed = item.Binding.InputControl switch
                    {
                        ComboBox { SelectedItem: ComboBoxItem choice } => choice.Content?.ToString() ?? "",
                        RadioButtons { SelectedItem: RadioButton choice } => choice.Content?.ToString() ?? "",
                        _ => value,
                    };
                    match = tokens.All(token => item.SearchText.Contains(token, StringComparison.OrdinalIgnoreCase)
                        || value.Contains(token, StringComparison.OrdinalIgnoreCase)
                        || displayed.Contains(token, StringComparison.OrdinalIgnoreCase)
                        || item.Binding.Aspect?.SelectedItem?.ToString()?.Contains(token, StringComparison.OrdinalIgnoreCase) == true);
                }
                item.Container.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                item.Divider.Visibility = inGroup > 0 ? Visibility.Visible : Visibility.Collapsed;
                if (match) inGroup++;
            }
            visible += inGroup;
            group.Card.Visibility = inGroup == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (group.Expander is { } expander)
            {
                expander.Visibility = filtering ? Visibility.Collapsed : Visibility.Visible;
                bool expanded = filtering || _sectionExpandedState.GetValueOrDefault(group.SectionId, group.InitiallyExpanded);
                group.Body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        _optionCountLabel.Text = string.Format(CultureInfo.CurrentCulture, TextOr("paramsFlyoutOptionCountFormat", "选项 · {0}"), visible);
        UpdateProfileFilterCount(modifiedCount);
        if (_searchableResetAllButton is not null)
            _searchableResetAllButton.IsEnabled = _pendingProfileRows is null && modifiedCount > 0 && !GameSettingsSession.IsRunning;
        _searchableEmptyCard.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
