using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;

namespace LauncherVI;

public sealed partial class ModsPane
{
    private static string[]? _menuFontFamilies;

    private static string[] MenuFontFamilies()
    {
        if (_menuFontFamilies is not null) return _menuFontFamilies;
        try
        {
            // A FontFamily source can name a file or URI. Only use plain family names
            // returned by Win2D, never the menu declaration or a typed search string.
            var families = CanvasTextFormat.GetSystemFontFamilies()
                .Where(name => name is { Length: > 0 and <= 100 } && name == name.Trim() &&
                    name is not ("." or "..") && !name.Any(char.IsControl) &&
                    name.AsSpan().IndexOfAny("\\/:*?\"<>|#") < 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            if (families.Length > 0) _menuFontFamilies = families;
            return families;
        }
        catch (Exception)
        {
            // Preserve the stored preference and allow a later menu to retry enumeration.
            return [];
        }
    }

    private Control CreateMenuFont(ModMenu.Field field, string label, string current,
        out Func<string> read, out Action reset)
    {
        var families = MenuFontFamilies();
        string id = "ModSetting_" + field.Key;
        string value = current;
        string hint = T("modsMenuFontSearch", "搜索本机字体");
        string follow = T("modsMenuFontDefault", "跟随 Mod");
        string remove = T("modsMenuClearValue", "清空");
        var caption = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = _textBrush };
        var search = new AutoSuggestBox
        {
            MinWidth = 0, PlaceholderText = hint, IsEnabled = families.Length != 0,
            MaxSuggestionListHeight = 220, UpdateTextOnSelect = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var clear = new Button
        {
            Style = Resources["ModsSecondaryButtonStyle"] as Style,
            Content = new TextBlock { Text = remove, TextWrapping = TextWrapping.Wrap },
            MinWidth = 0, Padding = new Thickness(8, 4, 8, 4),
        };
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(clear, 1);
        row.Children.Add(search);
        row.Children.Add(clear);

        var preview = new TextBlock
        {
            Text = T("modsMenuFontSwatchText", "车速 120 km/h · Aa 123"),
            Foreground = _textBrush, TextWrapping = TextWrapping.Wrap, FontSize = 17,
        };
        var notice = new TextBlock { Foreground = _mutedBrush, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var body = new StackPanel { Spacing = 5, Children = { caption, row, preview, notice } };
        if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            body.ChildrenTransitions = new TransitionCollection
            {
                new EntranceThemeTransition { FromVerticalOffset = 5 },
                new RepositionThemeTransition(), new AddDeleteThemeTransition(),
            };
        var host = new ContentControl
        {
            IsTabStop = false, MinWidth = 0, Content = body,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        ApplyMenuPalette(search.Resources);
        LauncherCornerStyle.Apply(search, Control.CornerRadiusProperty, new CornerRadius(6), _rounded);
        LauncherCornerStyle.Apply(clear, Control.CornerRadiusProperty, new CornerRadius(6), _rounded);
        AutomationProperties.SetAutomationId(search, id + "_Search");
        AutomationProperties.SetAutomationId(clear, id + "_Clear");
        AutomationProperties.SetAutomationId(preview, id + "_Preview");
        AutomationProperties.SetAutomationId(notice, id + "_Notice");
        AutomationProperties.SetName(search, $"{label} · {hint}");
        AutomationProperties.SetName(clear, $"{label} · {remove} · {follow}");
        AutomationProperties.SetLiveSetting(caption, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);

        string? Installed(string name) =>
            families.FirstOrDefault(family => family.Equals(name, StringComparison.OrdinalIgnoreCase));

        void SetValue(string next)
        {
            value = next;
            search.IsSuggestionListOpen = false;
            search.Text = "";
            clear.IsEnabled = value.Length != 0;
            string display = value.Length == 0 ? follow : value;
            caption.Text = $"{label} · {display}";
            AutomationProperties.SetName(preview, $"{T("modsMenuFontPreview", "字体预览")} · {display}");
            preview.ClearValue(TextBlock.FontFamilyProperty);
            string? installed = Installed(value);
            if (installed is not null)
            {
                try { preview.FontFamily = new FontFamily(installed); }
                catch (Exception) { installed = null; }
            }
            notice.Text = families.Length == 0
                ? T("modsMenuFontUnavailable", "无法读取本机字体，已保留原设置。")
                : value.Length != 0 && installed is null
                    ? T("modsMenuFontMissing", "本机未安装此字体，已保留原设置。") : "";
            notice.Visibility = notice.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            preview.Visibility = notice.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        }

        // Filtering and arrow navigation never overwrite the saved choice. A click or
        // Enter commits an exact installed family, and only the clear button opts out.
        search.GotFocus += (_, _) =>
        {
            if (search.Text.Length == 0) search.ItemsSource = families;
        };
        search.TextChanged += (box, args) =>
        {
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            string query = box.Text.Trim();
            box.ItemsSource = query.Length == 0 ? families :
                families.Where(name => name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        };
        search.QuerySubmitted += (_, args) =>
        {
            if (Installed(args.ChosenSuggestion as string ?? args.QueryText.Trim()) is not { } selected) return;
            SetValue(selected);
            SoundRequested?.Invoke(this, "selected");
        };
        clear.Click += (_, _) =>
        {
            SetValue("");
            SoundRequested?.Invoke(this, "selected");
        };
        read = () => value;
        reset = () => SetValue(field.Default.GetString() ?? "");
        SetValue(current);
        return host;
    }

    private FrameworkElement CreateMenuPalette(ModMenu.Field field, string label, Action<string> choose)
    {
        string[] colors = field.Palette ??
        [
            "#FFFFFF", "#BFC7D5", "#64748B", "#111827", "#EF4444", "#F97316", "#FBBF24", "#FDE047",
            "#84CC16", "#22C55E", "#14B8A6", "#06B6D4", "#2478D4", "#6366F1", "#A855F7", "#EC4899",
        ];
        string id = "ModSetting_" + field.Key + "_Palette";
        string title = T("modsMenuPalette", "常用颜色");
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4, MaxWidth = 280 };
        var section = new StackPanel { Spacing = 6, Children =
        {
            new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, Foreground = _textBrush },
            grid,
        } };
        ApplyMenuPalette(section.Resources);
        AutomationProperties.SetAutomationId(section, id);
        AutomationProperties.SetName(section, $"{label} · {title}");
        if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            grid.ChildrenTransitions = new TransitionCollection
            {
                new EntranceThemeTransition { FromVerticalOffset = 4 },
                new RepositionThemeTransition(), new AddDeleteThemeTransition(),
            };

        int columns = 0;
        foreach (string color in colors)
        {
            int index = grid.Children.Count;
            var sample = new Border
            {
                Background = new SolidColorBrush(MenuColor(color)),
                BorderBrush = _lineBrush, BorderThickness = new Thickness(1),
            };
            var button = new Button
            {
                Style = Resources["ModsSecondaryButtonStyle"] as Style, Content = sample,
                MinWidth = 0, MinHeight = 0, Height = 30, Padding = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
            LauncherCornerStyle.Apply(sample, Border.CornerRadiusProperty, new CornerRadius(3), _rounded);
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(6), _rounded);
            AutomationProperties.SetAutomationId(button, $"{id}_{index + 1}");
            AutomationProperties.SetName(button, $"{label} · {title} {index + 1} · {color}");
            ToolTipService.SetToolTip(button, color);
            button.Click += (_, _) =>
            {
                choose(color);
                SoundRequested?.Invoke(this, "selected");
            };
            button.KeyDown += (_, e) =>
            {
                int target = e.Key switch
                {
                    VirtualKey.Left => index - 1,
                    VirtualKey.Right => index + 1,
                    VirtualKey.Up => index - columns,
                    VirtualKey.Down => index + columns,
                    _ => -1,
                };
                if (target >= 0 && target < grid.Children.Count)
                    e.Handled = ((Button)grid.Children[target]).Focus(FocusState.Keyboard);
            };
            grid.Children.Add(button);
        }

        void Arrange(double width)
        {
            int count = width >= 252 ? 8 : width >= 124 ? 4 : width >= 60 ? 2 : 1;
            if (columns == count) return;
            columns = count;
            int rows = (colors.Length + columns - 1) / columns;
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (int i = 0; i < columns; ++i)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < rows; ++i)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < grid.Children.Count; ++i)
            {
                var child = (FrameworkElement)grid.Children[i];
                Grid.SetColumn(child, i % columns);
                Grid.SetRow(child, i / columns);
            }
        }
        Arrange(280);
        grid.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        return section;
    }
}
