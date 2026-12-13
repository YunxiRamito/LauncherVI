using System.Globalization;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

internal enum PortProfileFirstLaunchAction
{
    SaveAndLaunch,
    OpenFullSettings,
    SkipAndLaunch,
}

internal sealed record PortProfileFirstLaunchResult(
    PortProfileFirstLaunchAction Action,
    int SavedCount,
    string? SaveWarning = null);

/// <summary>
/// 带专属 JSON 配置档的移植仓库首次启动前引导弹窗：
/// 展示核心常用项（由 <see cref="PortLaunchProfile.FirstLaunchOptions"/> 数据驱动）并允许一键
/// 「保存并启动」「前往完整专项设置」或「暂不设置，直接启动」。
/// 弹窗浮在游戏载入动画之上，不中断也不重建载入态。
/// </summary>
internal static class PortProfileFirstLaunchDialog
{
    internal static async Task<PortProfileFirstLaunchResult> ShowAsync(
        XamlRoot root,
        string repo,
        PortLaunchProfile profile,
        LauncherSettings settings,
        LauncherText text,
        LauncherDialogTheme theme,
        DispatcherQueue dispatcher,
        CancellationToken token,
        Action<ContentDialog>? attachBackSound = null,
        string? installDir = null)
    {
        token.ThrowIfCancellationRequested();

        string locale = text.Language;
        IReadOnlyList<PortProfileOption> options = ResolveQuickOptions(profile);
        PortIniDocument? settingsIni = profile.Storage.SettingsIni is not null
            ? LauncherPortIniStore.LoadSettings(profile, installDir: installDir)
            : null;
        ControlsIniDocument? controlsIni = profile.Storage.ControlsIni is not null
            ? LauncherControlsIni.Load(profile, installDir: installDir)
            : null;
        IReadOnlyDictionary<string, string> storedValues = settings.PortProfileValuesFor(repo);

        var draftValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (PortProfileOption opt in profile.AllOptions())
        {
            if (string.Equals(opt.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))
                continue;
            draftValues[opt.Key] = LauncherPortProfiles.ResolveEffectiveValue(
                profile, opt, storedValues, settingsIni, controlsIni);
        }
        var editedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var titleBrush = new SolidColorBrush(theme.Title);
        var mutedBrush = new SolidColorBrush(theme.Muted);
        var accentBrush = new SolidColorBrush(theme.Accent);
        var onAccentBrush = new SolidColorBrush(theme.OnAccent);
        var cardBackground = new SolidColorBrush(theme.IsDark
            ? Color.FromArgb(18, 255, 255, 255)
            : Color.FromArgb(10, 0, 0, 0));
        var cardBorder = new SolidColorBrush(theme.Line);
        var badgeBackground = new SolidColorBrush(Color.FromArgb(
            theme.IsDark ? (byte)46 : (byte)28,
            theme.Accent.R, theme.Accent.G, theme.Accent.B));
        var badgeBorder = new SolidColorBrush(Color.FromArgb(
            theme.IsDark ? (byte)110 : (byte)80,
            theme.Accent.R, theme.Accent.G, theme.Accent.B));
        var corner = new CornerRadius(theme.Rounded ? 6 : 0);
        var pillCorner = new CornerRadius(theme.Rounded ? 4 : 0);

        var rootPanel = new StackPanel { Spacing = 10 };
        ApplyAccentControlResources(rootPanel.Resources, accentBrush, onAccentBrush);

        // 顶部标签行：仓库标识 + 配置档徽章
        var badgeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
        };
        badgeRow.Children.Add(CreatePill(repo, badgeBackground, badgeBorder, titleBrush, pillCorner));
        string profileBadge = profile.Badge(locale);
        if (profileBadge.Length > 0 && !string.Equals(profileBadge, repo, StringComparison.OrdinalIgnoreCase))
            badgeRow.Children.Add(CreatePill(profileBadge, cardBackground, cardBorder, mutedBrush, pillCorner));
        rootPanel.Children.Add(badgeRow);

        string introText = TextOrFallback(text, "portProfileFirstLaunchIntro",
            "当前移植版本带有专属启动器配置。你可以在首次启动前先调整常用项，或直接进入游戏；后续随时可在「设置 → 启动参数」修改全部高级选项与键位。");
        string profileDesc = profile.Description(locale);
        string combinedIntro = profileDesc.Length > 0
            ? $"{profileDesc}\n{introText}"
            : introText;

        rootPanel.Children.Add(new TextBlock
        {
            Text = combinedIntro,
            FontSize = 12.5,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
        });

        var conditionTargets = new List<(PortProfileOption Option, Border Card, Control Control)>(options.Count);

        string LookupValue(string key) =>
            draftValues.TryGetValue(key, out string? current) ? current : string.Empty;

        void RefreshConditions()
        {
            foreach (var (opt, card, control) in conditionTargets)
            {
                bool enabled = LauncherPortProfiles.EvaluateCondition(opt.DependsOn, LookupValue);
                control.IsEnabled = enabled;
                card.Opacity = enabled ? 1.0 : 0.55;
            }
        }

        if (options.Count > 0)
        {
            var listPanel = new StackPanel { Spacing = 7 };
            AutomationProperties.SetAutomationId(listPanel, "FirstLaunchOptionsList");
            string autoPlaceholder = TextOrFallback(text, "portProfileFirstLaunchAutoPlaceholder", "自动 / 默认");

            foreach (PortProfileOption option in options)
            {
                string currentValue = LookupValue(option.Key);
                var (card, control) = BuildOptionCard(
                    option,
                    currentValue,
                    locale,
                    autoPlaceholder,
                    titleBrush,
                    mutedBrush,
                    cardBackground,
                    cardBorder,
                    corner,
                    newValue =>
                    {
                        string previous = LookupValue(option.Key);
                        if (string.Equals(previous, newValue, StringComparison.Ordinal))
                            return;
                        draftValues[option.Key] = newValue;
                        editedKeys.Add(option.Key);
                        RefreshConditions();
                    });
                listPanel.Children.Add(card);
                if (control is not null)
                    conditionTargets.Add((option, card, control));
            }

            RefreshConditions();

            double rootHeight = root.Size.Height > 0 ? root.Size.Height : 720d;
            double scrollMaxHeight = Math.Clamp(rootHeight - 270d, 160d, 340d);
            var scroll = LauncherDialog.Scroll(listPanel, maxHeight: scrollMaxHeight);
            scroll.Padding = new Thickness(0, 0, 12, 0);
            rootPanel.Children.Add(scroll);
        }

        rootPanel.Children.Add(new TextBlock
        {
            Text = TextOrFallback(text, "portProfileFirstLaunchFooter",
                "提示：完整专项设置页还提供全部高级引擎参数与键鼠键位绑定。此提示仅在首次启动前弹出一次，更新移植版本不会重复打扰。"),
            FontSize = 11.5,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 16,
        });

        LauncherCornerStyle.Sweep(rootPanel, theme.Rounded);

        string titleFormat = TextOrFallback(text, "portProfileFirstLaunchTitleFormat", "{0} · 首次启动配置");
        string title = string.Format(CultureInfo.CurrentCulture, titleFormat, profile.Title(locale));

        var dialog = LauncherDialog.Create(
            root,
            theme,
            title,
            rootPanel,
            primaryButtonText: TextOrFallback(text, "portProfileFirstLaunchSaveAndLaunch", "保存并启动"),
            secondaryButtonText: TextOrFallback(text, "portProfileFirstLaunchOpenFullSettings", "前往完整专项设置"),
            closeButtonText: TextOrFallback(text, "portProfileFirstLaunchSkipAndLaunch", "暂不设置，直接启动"),
            defaultButton: ContentDialogButton.Primary);

        double rootWidth = root.Size.Width > 0 ? root.Size.Width : 1280d;
        dialog.Resources["ContentDialogMinWidth"] = Math.Min(520d, Math.Max(360d, rootWidth - 48d));
        dialog.Resources["ContentDialogMaxWidth"] = Math.Min(600d, Math.Max(420d, rootWidth - 32d));
        AutomationProperties.SetAutomationId(dialog, "PortProfileFirstLaunchDialog");
        attachBackSound?.Invoke(dialog);

        token.ThrowIfCancellationRequested();

        bool dialogOpen = true;
        void HideIfOpen()
        {
            if (!dialogOpen)
                return;
            try
            {
                dialog.Hide();
            }
            catch (Exception error) when (error is COMException or InvalidOperationException)
            {
                // Window or dialog may already be tearing down.
            }
        }

        using var dismiss = token.Register(() =>
        {
            if (dispatcher.HasThreadAccess)
                HideIfOpen();
            else
                dispatcher.TryEnqueue(HideIfOpen);
        });

        ContentDialogResult choice;
        try
        {
            choice = await LauncherDialog.ShowSerializedAsync(dialog, "launch");
        }
        finally
        {
            dialogOpen = false;
        }
        token.ThrowIfCancellationRequested();

        if (choice == ContentDialogResult.Primary)
        {
            var (savedCount, warning) = PersistEdits(
                repo, profile, options, draftValues, editedKeys, settings, settingsIni, controlsIni, installDir);
            settings.MarkPortProfilePrompted(repo);
            LauncherRuntime.Save();
            return new(PortProfileFirstLaunchAction.SaveAndLaunch, savedCount, warning);
        }

        if (choice == ContentDialogResult.Secondary)
        {
            var (savedCount, warning) = PersistEdits(
                repo, profile, options, draftValues, editedKeys, settings, settingsIni, controlsIni, installDir);
            settings.MarkPortProfilePrompted(repo);
            LauncherRuntime.Save();
            return new(PortProfileFirstLaunchAction.OpenFullSettings, savedCount, warning);
        }

        settings.MarkPortProfilePrompted(repo);
        LauncherRuntime.Save();
        return new(PortProfileFirstLaunchAction.SkipAndLaunch, 0);
    }

    private static IReadOnlyList<PortProfileOption> ResolveQuickOptions(PortLaunchProfile profile)
    {
        IReadOnlyList<PortProfileOption> primary = profile.FirstLaunchOptions();
        if (primary.Count > 0)
            return primary;

        var fallback = new List<PortProfileOption>();
        IEnumerable<PortProfilePage> pages = profile.Pages.Where(p => !p.Searchable);
        if (!pages.Any())
            pages = profile.Pages;

        foreach (PortProfilePage page in pages)
        {
            foreach (PortProfileSection section in page.Sections)
            {
                foreach (PortProfileOption option in section.Options)
                {
                    if (option.Advanced || string.Equals(option.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))
                        continue;
                    fallback.Add(option);
                    if (fallback.Count >= 6)
                        return fallback;
                }
            }
        }
        return fallback;
    }

    private static (Border Card, Control? Control) BuildOptionCard(
        PortProfileOption option,
        string currentValue,
        string locale,
        string autoPlaceholder,
        SolidColorBrush titleBrush,
        SolidColorBrush mutedBrush,
        SolidColorBrush cardBackground,
        SolidColorBrush cardBorder,
        CornerRadius corner,
        Action<string> onChanged)
    {
        string labelText = option.Label(locale);
        string descriptionText = option.Description(locale);

        var labelStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
        };
        labelStack.Children.Add(new TextBlock
        {
            Text = labelText,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = titleBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        string effectiveDescription = !string.IsNullOrWhiteSpace(descriptionText)
            && !string.Equals(descriptionText.Trim(), labelText.Trim(), StringComparison.OrdinalIgnoreCase)
            ? descriptionText.Trim()
            : string.Empty;
        string subLine = ComposeOptionSubtitle(option, effectiveDescription);
        if (subLine.Length > 0)
        {
            labelStack.Children.Add(new TextBlock
            {
                Text = subLine,
                FontSize = 11.5,
                Foreground = mutedBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 16,
            });
        }

        string kind = option.Kind.ToLowerInvariant();
        Control control;
        UIElement cardChild;

        if (kind == "toggle")
        {
            var toggle = new ToggleSwitch
            {
                IsOn = LauncherPortProfiles.IsTruthy(currentValue),
                OnContent = null,
                OffContent = null,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            toggle.Toggled += (_, _) => onChanged(SerializeToggleValue(option, toggle.IsOn));
            control = toggle;
            cardChild = CreateTwoColumnRow(labelStack, toggle);
        }
        else if (kind == "number")
        {
            var numberBox = new NumberBox
            {
                MinWidth = 136,
                MaxWidth = 176,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                PlaceholderText = option.Placeholder(locale) is { Length: > 0 } ph
                    ? ph
                    : (option.Nullable ? autoPlaceholder : string.Empty),
            };
            if (option.Min is double minVal)
                numberBox.Minimum = minVal;
            if (option.Max is double maxVal)
                numberBox.Maximum = maxVal;
            if (option.Step is double stepVal && stepVal > 0)
                numberBox.SmallChange = stepVal;

            if (double.TryParse(currentValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                numberBox.Value = parsed;
            else
                numberBox.Value = double.NaN;

            bool integerLike = IsIntegerStep(option);
            numberBox.ValueChanged += (_, args) =>
            {
                if (double.IsNaN(args.NewValue))
                {
                    if (option.Nullable)
                        onChanged(string.Empty);
                    return;
                }
                double clamped = args.NewValue;
                if (option.Min is double min)
                    clamped = Math.Max(min, clamped);
                if (option.Max is double max)
                    clamped = Math.Min(max, clamped);
                string formatted = integerLike
                    ? Math.Round(clamped).ToString(CultureInfo.InvariantCulture)
                    : clamped.ToString("G", CultureInfo.InvariantCulture);
                onChanged(formatted);
            };
            control = numberBox;
            cardChild = CreateTwoColumnRow(labelStack, numberBox);
        }
        else if (kind is "text" or "path")
        {
            var textBox = new TextBox
            {
                Text = currentValue,
                PlaceholderText = option.Placeholder(locale) is { Length: > 0 } ph
                    ? ph
                    : (option.Nullable ? autoPlaceholder : string.Empty),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            textBox.TextChanged += (_, _) => onChanged((textBox.Text ?? string.Empty).Trim());
            control = textBox;

            var stacked = new StackPanel { Spacing = 6 };
            stacked.Children.Add(labelStack);
            stacked.Children.Add(textBox);
            cardChild = stacked;
        }
        else
        {
            var combo = new ComboBox
            {
                MinWidth = 172,
                MaxWidth = 228,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            int selectedIndex = -1;
            for (int i = 0; i < option.Choices.Count; i++)
            {
                PortProfileChoice choice = option.Choices[i];
                combo.Items.Add(new ComboBoxItem
                {
                    Content = choice.Label(locale),
                    Tag = choice.Value,
                });
                if (selectedIndex < 0 && string.Equals(choice.Value, currentValue, StringComparison.OrdinalIgnoreCase))
                    selectedIndex = i;
            }
            if (selectedIndex < 0 && currentValue.Length > 0)
            {
                combo.Items.Add(new ComboBoxItem
                {
                    Content = currentValue,
                    Tag = currentValue,
                });
                selectedIndex = combo.Items.Count - 1;
            }
            if (selectedIndex < 0 && combo.Items.Count > 0)
                selectedIndex = 0;
            combo.SelectedIndex = selectedIndex;

            combo.DropDownOpened += (_, _) =>
            {
                if (combo.XamlRoot is { } xr)
                {
                    foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xr))
                    {
                        if (popup.Child is { } child)
                            LauncherCornerStyle.Sweep(child, corner.TopLeft > 0);
                    }
                }
            };
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is ComboBoxItem { Tag: string tag })
                    onChanged(tag);
            };
            control = combo;
            cardChild = CreateTwoColumnRow(labelStack, combo);
        }

        AutomationProperties.SetAutomationId(control, "FirstLaunchOption_" + option.Key);
        AutomationProperties.SetName(control, labelText);

        var card = new Border
        {
            Background = cardBackground,
            BorderBrush = cardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = corner,
            Padding = new Thickness(12, 9, 12, 9),
            Child = cardChild,
        };
        return (card, control);
    }

    private static Grid CreateTwoColumnRow(FrameworkElement left, FrameworkElement right)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    private static Border CreatePill(string text, SolidColorBrush background, SolidColorBrush border,
        SolidColorBrush foreground, CornerRadius corner) => new()
    {
        Background = background,
        BorderBrush = border,
        BorderThickness = new Thickness(1),
        CornerRadius = corner,
        Padding = new Thickness(7, 2, 7, 2),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = foreground,
        },
    };

    private static string ComposeOptionSubtitle(PortProfileOption option, string description)
    {
        if (option.Unit.Length == 0 || !string.Equals(option.Kind, "number", StringComparison.OrdinalIgnoreCase))
            return description;

        string unitHint = option.Min is double min && option.Max is double max
            ? $"{min:G}–{max:G} {option.Unit}"
            : option.Unit;
        return description.Length > 0 ? $"{description} ({unitHint})" : unitHint;
    }

    private static bool IsIntegerStep(PortProfileOption option)
    {
        if (option.Step is double step)
            return Math.Abs(step - Math.Round(step)) < 1e-9;
        if (option.Min is double min && Math.Abs(min - Math.Round(min)) > 1e-9)
            return false;
        if (option.Max is double max && Math.Abs(max - Math.Round(max)) > 1e-9)
            return false;
        return true;
    }

    private static string SerializeToggleValue(PortProfileOption option, bool isOn)
    {
        if (option.Choices.Count >= 2)
        {
            foreach (PortProfileChoice choice in option.Choices)
            {
                if (LauncherPortProfiles.IsTruthy(choice.Value) == isOn)
                    return choice.Value;
            }
        }
        string def = option.DefaultValue.Trim();
        if (string.Equals(def, "on", StringComparison.OrdinalIgnoreCase)
            || string.Equals(def, "off", StringComparison.OrdinalIgnoreCase))
        {
            return isOn ? "on" : "off";
        }
        if (def is "1" or "0")
            return isOn ? "1" : "0";
        return isOn ? "true" : "false";
    }

    private static bool MatchesDefault(PortProfileOption option, string value)
    {
        string trimmed = (value ?? string.Empty).Trim();
        string def = option.DefaultValue.Trim();
        if (string.Equals(trimmed, def, StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(option.Kind, "toggle", StringComparison.OrdinalIgnoreCase))
            return LauncherPortProfiles.IsTruthy(trimmed) == LauncherPortProfiles.IsTruthy(def);
        if (string.Equals(option.Kind, "number", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double actualNum)
            && double.TryParse(def, NumberStyles.Float, CultureInfo.InvariantCulture, out double defNum))
        {
            return Math.Abs(actualNum - defNum) < 1e-9;
        }
        return false;
    }

    private static (int SavedCount, string? Warning) PersistEdits(
        string repo,
        PortLaunchProfile profile,
        IReadOnlyList<PortProfileOption> options,
        IReadOnlyDictionary<string, string> draftValues,
        IReadOnlySet<string> editedKeys,
        LauncherSettings settings,
        PortIniDocument? settingsIni,
        ControlsIniDocument? controlsIni,
        string? installDir)
    {
        if (editedKeys.Count == 0)
            return (0, null);

        bool iniDirty = false;
        bool controlsDirty = false;
        int savedCount = 0;

        foreach (PortProfileOption option in options)
        {
            if (!editedKeys.Contains(option.Key))
                continue;

            string newValue = draftValues.TryGetValue(option.Key, out string? v) ? (v ?? string.Empty).Trim() : string.Empty;
            string target = option.Target.ToLowerInvariant();
            string targetKey = option.TargetKey.Length > 0 ? option.TargetKey : option.Key;

            if (target == "ini")
            {
                settingsIni ??= LauncherPortIniStore.LoadSettings(profile, installDir: installDir);
                PortIniStorageSpec? spec = profile.Storage.SettingsIni;
                bool elide = spec?.ElideDefault ?? true;
                string defaultKeyword = spec?.DefaultKeyword is { Length: > 0 } keyword ? keyword : option.DefaultValue;

                if (elide && (newValue.Length == 0 || MatchesDefault(option, newValue)
                              || string.Equals(newValue, defaultKeyword, StringComparison.OrdinalIgnoreCase)))
                {
                    settingsIni.Remove(option.Section, targetKey);
                }
                else
                {
                    settingsIni.SetOrElide(option.Section, targetKey, newValue, defaultKeyword, elide);
                }
                iniDirty = true;
                savedCount++;
            }
            else if (target == "controls-ini")
            {
                controlsIni ??= LauncherControlsIni.Load(profile, installDir: installDir);
                bool elide = profile.Storage.ControlsIni?.ElideDefault ?? false;
                controlsIni.SetSetting(targetKey, newValue, option.Section, option.DefaultValue, elide);
                controlsDirty = true;
                savedCount++;
            }
            else
            {
                bool clearToDefault = MatchesDefault(option, newValue) || (option.Nullable && newValue.Length == 0);
                settings.SetPortProfileValue(repo, option.Key, clearToDefault ? null : newValue);
                savedCount++;
            }
        }

        var warnings = new List<string>();
        if (iniDirty && settingsIni is not null
            && !LauncherPortIniStore.SaveSettings(profile, settingsIni, out string iniError, installDir: installDir))
        {
            warnings.Add($"settings.ini: {iniError}");
        }
        if (controlsDirty && controlsIni is not null
            && !LauncherControlsIni.Save(profile, controlsIni, out string controlsError, installDir: installDir))
        {
            warnings.Add($"controls.ini: {controlsError}");
        }

        string? warning = warnings.Count > 0 ? string.Join("; ", warnings) : null;
        return (savedCount, warning);
    }

    private static void ApplyAccentControlResources(ResourceDictionary resources, SolidColorBrush accent,
        SolidColorBrush onAccent)
    {
        resources["ToggleSwitchFillOn"] = accent;
        resources["ToggleSwitchFillOnPointerOver"] = accent;
        resources["ToggleSwitchFillOnPressed"] = accent;
        resources["ToggleSwitchStrokeOn"] = accent;
        resources["ToggleSwitchStrokeOnPointerOver"] = accent;
        resources["ToggleSwitchStrokeOnPressed"] = accent;
        resources["ToggleSwitchKnobFillOn"] = onAccent;
        resources["ToggleSwitchKnobFillOnPointerOver"] = onAccent;
        resources["ToggleSwitchKnobFillOnPressed"] = onAccent;
    }

    private static string TextOrFallback(LauncherText text, string key, string fallback)
    {
        string value = text.Get(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal)
            ? fallback
            : value;
    }
}
