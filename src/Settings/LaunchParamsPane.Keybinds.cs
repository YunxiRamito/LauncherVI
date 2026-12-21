using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace LauncherVI;

/// <summary>
/// 专项端口配置档的交互式键鼠设置与实时键位录制编辑器（<c>controls.ini</c> / <c>bindings.ini</c>）：
/// 上半区渲染鼠标/镜头/提示图标/冲刺模式等参数；下半区按分组渲染动作按键胶囊，
/// 支持点击录制任意键盘按键、鼠标五键与滚轮上下（<c>Esc</c> 取消、<c>Backspace</c> 清除）、
/// 关键词筛选、单项重置与「恢复默认键位」，每次修改通过 <see cref="LauncherControlsIni"/> 原子写盘。
/// </summary>
public sealed partial class LaunchParamsPane
{
    private sealed class KeybindRowState
    {
        internal required PortKeybindAction Action { get; init; }
        internal required FrameworkElement RowContainer { get; init; }
        internal required Button PrimaryChip { get; init; }
        internal required TextBlock PrimaryChipText { get; init; }
        internal Button? SecondaryChip { get; init; }
        internal TextBlock? SecondaryChipText { get; init; }
        internal required Button ClearButton { get; init; }
        internal required Button ResetButton { get; init; }
        internal required Border CapturePanel { get; init; }
        internal required Border CapturePad { get; init; }
        internal required TextBlock CapturePromptText { get; init; }
        internal required string SearchBaseText { get; init; }
    }

    private sealed class KeybindGroupContainer
    {
        internal required FrameworkElement Container { get; init; }
        internal required List<KeybindRowState> Rows { get; init; }
    }

    private readonly List<KeybindRowState> _keybindRows = [];
    private readonly List<KeybindGroupContainer> _keybindGroupContainers = [];
    private Border? _keybindsEmptyCard;
    private string _keybindsFilterQuery = string.Empty;
    private KeybindRowState? _capturingRow;
    private int _capturingSlot; // 0 = primary, 1 = secondary

    /// <summary>当前是否正处于按键录制状态；设置页顶层按键拦截器必须先放行给这里。</summary>
    internal bool IsCapturingKeybind => _capturingRow is not null;

    /// <summary>
    /// 捕获录制态下的键盘输入（由 <see cref="SettingsPane"/> 的 <c>Pane_PreviewKeyDown</c> 最优先调用，
    /// 确保 <c>Esc</c> / <c>Backspace</c> / <c>Tab</c> / 方向键 / <c>Enter</c> / <c>Space</c> 不会被外层抽屉吞掉）。
    /// </summary>
    internal bool TryHandleCaptureKeyDown(KeyRoutedEventArgs args)
    {
        if (_capturingRow is null || _activeProfile is null)
            return false;

        args.Handled = true;
        if (args.KeyStatus.WasKeyDown)
            return true;

        if (args.Key == VirtualKey.Escape)
        {
            CancelKeybindCapture(playSound: true);
            return true;
        }

        if (args.Key == VirtualKey.Back)
        {
            ClearCapturedBinding();
            return true;
        }

        int vk = ResolveVirtualKeyForCapture(args.Key, args.KeyStatus.IsExtendedKey);
        string? token = LauncherControlsIni.TokenFromVirtualKey(vk, args.KeyStatus.IsExtendedKey);
        if (string.IsNullOrEmpty(token))
        {
            string fileName = ResolveControlsIniFileName(_activeProfile, CurrentProfileInstallDir());
            SetProfileSyncStatus(string.Format(CultureInfo.CurrentCulture,
                TextOr("keybindsUnsupportedKeyFormat", "暂不支持将该按键写入 {0}，请改按其他按键。"), fileName));
            return true;
        }

        CommitCapturedToken(token);
        return true;
    }

    private static int ResolveVirtualKeyForCapture(VirtualKey key, bool isExtended)
    {
        if (key == VirtualKey.Shift)
        {
            bool rightDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.RightShift)
                .HasFlag(CoreVirtualKeyStates.Down);
            bool leftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.LeftShift)
                .HasFlag(CoreVirtualKeyStates.Down);
            if (rightDown && !leftDown)
                return 0xA1; // VK_RSHIFT
            return 0xA0; // VK_LSHIFT
        }
        if (key == VirtualKey.Control)
            return isExtended ? 0xA3 : 0xA2; // VK_RCONTROL / VK_LCONTROL
        if (key == VirtualKey.Menu)
            return isExtended ? 0xA5 : 0xA4; // VK_RMENU / VK_LMENU

        return (int)key;
    }

    private void RenderKeybindsPage(PortLaunchProfile profile, PortProfilePage page)
    {
        PortKeybindSchema? schema = profile.KeybindSchema;
        if (schema is null)
            return;

        string locale = CurrentLocale;

        // 一、键鼠 / 镜头 / 提示风格 / 冲刺模式等非键位选项（合并页面声明与 KeybindSchema.Settings，按 Key 去重）
        var mouseOptions = new List<PortProfileOption>();
        var seenOptionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PortProfileSection section in page.Sections)
        {
            foreach (PortProfileOption option in section.Options)
            {
                if (string.Equals(option.Kind, "keybinds", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (seenOptionKeys.Add(option.Key))
                    mouseOptions.Add(option);
            }
        }
        foreach (PortProfileOption setting in schema.Settings)
        {
            if (seenOptionKeys.Add(setting.Key))
                mouseOptions.Add(setting);
        }

        if (mouseOptions.Count > 0)
        {
            var settingsCard = new Border
            {
                Style = (Style)Resources["PaneCardStyle"],
                CornerRadius = new CornerRadius(_rounded ? 8 : 0),
            };
            var stack = new StackPanel { Spacing = 10 };

            var header = new StackPanel { Spacing = 2 };
            var title = new TextBlock
            {
                Text = TextOr("keybindsSettingsTitle", "键鼠与镜头设置"),
                Style = (Style)Resources["PaneLabelStyle"],
            };
            AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
            header.Children.Add(title);
            string controlsFileName = ResolveControlsIniFileName(profile, CurrentProfileInstallDir());
            header.Children.Add(new TextBlock
            {
                Text = string.Format(CultureInfo.CurrentCulture,
                    TextOr("keybindsSettingsHintFormat", "直接同步至 {0}，立即保存生效"),
                    controlsFileName),
                Style = (Style)Resources["PaneHintStyle"],
            });
            stack.Children.Add(header);

            for (int i = 0; i < mouseOptions.Count; i++)
            {
                if (i > 0)
                {
                    stack.Children.Add(new Border
                    {
                        Height = 1,
                        Background = (Brush)Resources["PaneLineBrush"],
                        Opacity = 0.40,
                    });
                }
                OptionBinding binding = BuildOptionRow(profile, mouseOptions[i], locale, showIniKey: false);
                stack.Children.Add(binding.RowRoot);
                _activeOptionBindings.Add(binding);
            }

            settingsCard.Child = stack;
            SubPageContentHost.Children.Add(settingsCard);
        }

        // 二、分组按键绑定编辑器
        if (schema.Groups.Count == 0)
            return;

        var bindingsCard = new Border
        {
            Style = (Style)Resources["PaneCardStyle"],
            CornerRadius = new CornerRadius(_rounded ? 8 : 0),
        };
        var bindingsStack = new StackPanel { Spacing = 10 };

        // 顶栏：标题 + 恢复默认键位
        var topGrid = new Grid { ColumnSpacing = 10, RowSpacing = 6 };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerStack = new StackPanel { Spacing = 2 };
        var bindingsTitle = new TextBlock
        {
            Text = TextOr("keybindsBindingsTitle", "按键绑定"),
            Style = (Style)Resources["PaneLabelStyle"],
        };
        AutomationProperties.SetHeadingLevel(bindingsTitle, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        headerStack.Children.Add(bindingsTitle);
        headerStack.Children.Add(new TextBlock
        {
            Text = TextOr("keybindsBindingsHint", "点击按键后按任意键盘键、在录制框内点鼠标键或滚动滚轮；Esc 取消，Backspace 清除。"),
            Style = (Style)Resources["PaneHintStyle"],
        });

        var resetAllBtn = new Button
        {
            Style = (Style)Resources["PaneSecondaryButtonStyle"],
            CornerRadius = new CornerRadius(_rounded ? 6 : 0),
            VerticalAlignment = VerticalAlignment.Top,
            Content = CreateIconTextContent("\uE777", TextOr("keybindsResetAll", "恢复默认键位")),
        };
        AutomationProperties.SetAutomationId(resetAllBtn, "KeybindsResetAllButton");
        AutomationProperties.SetName(resetAllBtn, TextOr("keybindsResetAll", "恢复默认键位"));
        resetAllBtn.Click += (_, _) => ResetAllKeybinds(profile, schema);
        _subPageFocusStops.Add(resetAllBtn);

        Grid.SetColumn(headerStack, 0);
        Grid.SetColumn(resetAllBtn, 1);
        topGrid.Children.Add(headerStack);
        topGrid.Children.Add(resetAllBtn);
        bindingsStack.Children.Add(topGrid);

        // 快速筛选框
        var filterBox = new TextBox
        {
            Text = _keybindsFilterQuery,
            PlaceholderText = TextOr("keybindsFilterPlaceholder", "筛选动作名称或按键…"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Disabled,
        };
        AutomationProperties.SetAutomationId(filterBox, "KeybindsSearchBox");
        AutomationProperties.SetName(filterBox, filterBox.PlaceholderText);
        filterBox.TextChanged += (_, _) =>
        {
            _keybindsFilterQuery = filterBox.Text ?? string.Empty;
            ApplyKeybindsFilter();
        };
        bindingsStack.Children.Add(filterBox);
        _subPageFocusStops.Add(filterBox);

        foreach (PortKeybindGroup group in schema.Groups)
        {
            if (group.Actions.Count == 0)
                continue;

            var groupPanel = new StackPanel { Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
            string groupLabel = group.Label(locale);

            var groupHeader = new Grid { ColumnSpacing = 8 };
            groupHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            groupHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var groupTitle = new TextBlock
            {
                Text = groupLabel,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)Resources["PaneAccentBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            };
            var groupLine = new Border
            {
                Height = 1,
                Background = (Brush)Resources["PaneLineBrush"],
                Opacity = 0.45,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(groupTitle, 0);
            Grid.SetColumn(groupLine, 1);
            groupHeader.Children.Add(groupTitle);
            groupHeader.Children.Add(groupLine);
            groupPanel.Children.Add(groupHeader);

            var groupRows = new List<KeybindRowState>(group.Actions.Count);
            foreach (PortKeybindAction action in group.Actions)
            {
                KeybindRowState row = BuildKeybindActionRow(profile, schema, action, groupLabel, locale);
                groupPanel.Children.Add(row.RowContainer);
                groupRows.Add(row);
                _keybindRows.Add(row);
            }

            _keybindGroupContainers.Add(new KeybindGroupContainer
            {
                Container = groupPanel,
                Rows = groupRows,
            });
            bindingsStack.Children.Add(groupPanel);
        }

        _keybindsEmptyCard = new Border
        {
            Style = (Style)Resources["PaneSubCardStyle"],
            CornerRadius = new CornerRadius(_rounded ? 6 : 0),
            Visibility = Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = TextOr("keybindsFilterEmpty", "没有匹配的按键绑定。"),
                Style = (Style)Resources["PaneHintStyle"],
            },
        };
        bindingsStack.Children.Add(_keybindsEmptyCard);

        bindingsCard.Child = bindingsStack;
        SubPageContentHost.Children.Add(bindingsCard);

        ApplyKeybindsFilter();
    }

    private KeybindRowState BuildKeybindActionRow(PortLaunchProfile profile, PortKeybindSchema schema,
        PortKeybindAction action, string groupLabel, string locale)
    {
        string actionLabel = action.Label(locale);
        string actionDesc = action.Description(locale);

        var rowWrapper = new StackPanel { Spacing = 6 };
        var mainGrid = new Grid { ColumnSpacing = 8 };
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var labelStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
        labelStack.Children.Add(new TextBlock
        {
            Text = actionLabel,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Resources["PaneTextBrush"],
            TextWrapping = TextWrapping.Wrap,
        });
        if (HasDistinctDescription(actionLabel, actionDesc))
        {
            labelStack.Children.Add(new TextBlock
            {
                Text = actionDesc,
                FontSize = 11.5,
                Foreground = (Brush)Resources["PaneMutedBrush"],
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var controlsStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var primaryText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Consolas"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var primaryChip = new Button
        {
            Style = (Style)Resources["PaneKeyChipButtonStyle"],
            CornerRadius = new CornerRadius(_rounded ? 6 : 0),
            Content = primaryText,
        };
        AutomationProperties.SetAutomationId(primaryChip, $"KeybindChip_{action.Key}");
        bool dualSlot = schema.DualSlot && (profile.Id != "vodka-09" || !Vodka09Bindings.SingleKey(action.Key));
        AutomationProperties.SetName(primaryChip, dualSlot
            ? $"{actionLabel} · {TextOr("keybindsPrimarySlot", "主键")}"
            : actionLabel);
        controlsStack.Children.Add(primaryChip);
        _subPageFocusStops.Add(primaryChip);

        Button? secondaryChip = null;
        TextBlock? secondaryText = null;
        if (dualSlot)
        {
            secondaryText = new TextBlock
            {
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new FontFamily("Consolas"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            secondaryChip = new Button
            {
                Style = (Style)Resources["PaneKeyChipButtonStyle"],
                CornerRadius = new CornerRadius(_rounded ? 6 : 0),
                Content = secondaryText,
            };
            AutomationProperties.SetAutomationId(secondaryChip, $"KeybindChip2_{action.Key}");
            AutomationProperties.SetName(secondaryChip, $"{actionLabel} · {TextOr("keybindsSecondarySlot", "副键")}");
            controlsStack.Children.Add(secondaryChip);
            _subPageFocusStops.Add(secondaryChip);
        }

        var clearBtn = new Button
        {
            Style = (Style)Resources["PaneSecondaryButtonStyle"],
            MinHeight = 28,
            Padding = new Thickness(6, 2, 6, 2),
            CornerRadius = new CornerRadius(_rounded ? 5 : 0),
            Content = new FontIcon
            {
                Glyph = "\uE711",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 10.5,
            },
        };
        ToolTipService.SetToolTip(clearBtn, TextOr("portProfileClearValue", "清除"));
        AutomationProperties.SetAutomationId(clearBtn, $"KeybindClear_{action.Key}");
        AutomationProperties.SetName(clearBtn, $"{actionLabel} · {TextOr("portProfileClearValue", "清除")}");
        controlsStack.Children.Add(clearBtn);

        var resetBtn = new Button
        {
            Style = (Style)Resources["PaneSecondaryButtonStyle"],
            MinHeight = 28,
            Padding = new Thickness(6, 2, 6, 2),
            CornerRadius = new CornerRadius(_rounded ? 5 : 0),
            Content = new FontIcon
            {
                Glyph = "\uE7A7",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 11,
            },
        };
        ToolTipService.SetToolTip(resetBtn, TextOr("portProfileResetItem", "重置为默认"));
        AutomationProperties.SetAutomationId(resetBtn, $"KeybindReset_{action.Key}");
        AutomationProperties.SetName(resetBtn, $"{actionLabel} · {TextOr("portProfileResetItem", "重置为默认")}");
        controlsStack.Children.Add(resetBtn);

        Grid.SetColumn(labelStack, 0);
        Grid.SetColumn(controlsStack, 1);
        mainGrid.Children.Add(labelStack);
        mainGrid.Children.Add(controlsStack);
        rowWrapper.Children.Add(mainGrid);

        // 内联实时录制框：仅在点击当前行的按键胶囊时展开，提供独立鼠标五键/滚轮捕获区 + 明确的清除/取消按钮。
        var capturePromptText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Resources["PaneOnAccentSoftBrush"],
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var capturePadContent = new Grid { ColumnSpacing = 8 };
        capturePadContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        capturePadContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var padIcon = new FontIcon
        {
            Glyph = "\uE765",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 14,
            Foreground = (Brush)Resources["PaneAccentBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(padIcon, 0);
        Grid.SetColumn(capturePromptText, 1);
        capturePadContent.Children.Add(padIcon);
        capturePadContent.Children.Add(capturePromptText);

        var capturePad = new Border
        {
            Background = (Brush)Resources["PaneSurfaceBrush"],
            BorderBrush = (Brush)Resources["PaneAccentBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(_rounded ? 6 : 0),
            Padding = new Thickness(10, 8, 10, 8),
            Child = capturePadContent,
        };
        AutomationProperties.SetAutomationId(capturePad, $"KeybindCapturePad_{action.Key}");

        var captureActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var captureClearBtn = new Button
        {
            Style = (Style)Resources["PaneSecondaryButtonStyle"],
            CornerRadius = new CornerRadius(_rounded ? 5 : 0),
            Content = TextOr("keybindsCaptureClear", "清除 (Backspace)"),
        };
        var captureCancelBtn = new Button
        {
            Style = (Style)Resources["PaneSecondaryButtonStyle"],
            CornerRadius = new CornerRadius(_rounded ? 5 : 0),
            Content = TextOr("keybindsCaptureCancel", "取消 (Esc)"),
        };
        captureActions.Children.Add(captureClearBtn);
        captureActions.Children.Add(captureCancelBtn);

        var captureInner = new StackPanel { Spacing = 8 };
        captureInner.Children.Add(capturePad);
        captureInner.Children.Add(captureActions);

        var capturePanel = new Border
        {
            Background = (Brush)Resources["PaneAccentSoftBrush"],
            BorderBrush = (Brush)Resources["PaneAccentBrush"],
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(_rounded ? 7 : 0),
            Padding = new Thickness(10, 9, 10, 9),
            Visibility = Visibility.Collapsed,
            Child = captureInner,
        };
        rowWrapper.Children.Add(capturePanel);

        var state = new KeybindRowState
        {
            Action = action,
            RowContainer = rowWrapper,
            PrimaryChip = primaryChip,
            PrimaryChipText = primaryText,
            SecondaryChip = secondaryChip,
            SecondaryChipText = secondaryText,
            ClearButton = clearBtn,
            ResetButton = resetBtn,
            CapturePanel = capturePanel,
            CapturePad = capturePad,
            CapturePromptText = capturePromptText,
            SearchBaseText = $"{action.Key} {actionLabel} {actionDesc} {groupLabel}".ToLowerInvariant(),
        };

        primaryChip.Click += (_, _) => ToggleKeybindCapture(state, slot: 0);
        if (secondaryChip is not null)
            secondaryChip.Click += (_, _) => ToggleKeybindCapture(state, slot: 1);

        clearBtn.Click += (_, _) =>
        {
            CancelKeybindCapture(playSound: false);
            SoundRequested?.Invoke(this, "selected");
            SaveKeybindActionTokens(profile, schema, state, primary: string.Empty, secondary: string.Empty);
            SetProfileSyncStatus(string.Format(CultureInfo.CurrentCulture,
                TextOr("keybindsClearedFormat", "已清除「{0}」的按键绑定"), action.Label(CurrentLocale)));
        };

        resetBtn.Click += (_, _) =>
        {
            CancelKeybindCapture(playSound: false);
            SoundRequested?.Invoke(this, "selected");
            ResetKeybindActionToDefault(profile, schema, state);
        };

        captureClearBtn.Click += (_, _) => ClearCapturedBinding();
        captureCancelBtn.Click += (_, _) => CancelKeybindCapture(playSound: true);

        capturePad.PointerPressed += (_, args) =>
        {
            if (!ReferenceEquals(_capturingRow, state))
                return;
            var props = args.GetCurrentPoint(capturePad).Properties;
            string? buttonName = props.PointerUpdateKind switch
            {
                PointerUpdateKind.LeftButtonPressed => "LMB",
                PointerUpdateKind.RightButtonPressed => "RMB",
                PointerUpdateKind.MiddleButtonPressed => "MMB",
                PointerUpdateKind.XButton1Pressed => "Mouse4",
                PointerUpdateKind.XButton2Pressed => "Mouse5",
                _ => null,
            };
            if (buttonName is null)
                return;

            args.Handled = true;
            string? token = LauncherControlsIni.TokenFromMouseButton(buttonName);
            if (!string.IsNullOrEmpty(token))
                CommitCapturedToken(token);
        };

        capturePad.PointerWheelChanged += (_, args) =>
        {
            if (!ReferenceEquals(_capturingRow, state))
                return;
            int delta = args.GetCurrentPoint(capturePad).Properties.MouseWheelDelta;
            if (delta == 0)
                return;

            args.Handled = true;
            string? token = LauncherControlsIni.TokenFromMouseButton(delta > 0 ? "WheelUp" : "WheelDown");
            if (!string.IsNullOrEmpty(token))
                CommitCapturedToken(token);
        };

        UpdateKeybindRowVisual(state, schema.DualSlot);
        return state;
    }

    private void ToggleKeybindCapture(KeybindRowState state, int slot)
    {
        if (ReferenceEquals(_capturingRow, state) && _capturingSlot == slot)
        {
            CancelKeybindCapture(playSound: true);
            return;
        }

        CancelKeybindCapture(playSound: false);
        _capturingRow = state;
        _capturingSlot = slot;
        SoundRequested?.Invoke(this, "selected");

        string actionName = state.Action.Label(CurrentLocale);
        state.CapturePromptText.Text = string.Format(CultureInfo.CurrentCulture,
            TextOr("keybindsCapturePromptFormat", "正在录制「{0}」：按任意键盘键，或在此框内点击鼠标键 / 滚动滚轮"),
            actionName);
        state.CapturePanel.Visibility = Visibility.Visible;
        UpdateKeybindRowVisual(state, _activeProfile?.KeybindSchema?.DualSlot == true);
        state.CapturePanel.StartBringIntoView();
    }

    private void CancelKeybindCapture(bool playSound)
    {
        if (_capturingRow is null)
            return;

        KeybindRowState previous = _capturingRow;
        _capturingRow = null;
        _capturingSlot = 0;
        previous.CapturePanel.Visibility = Visibility.Collapsed;
        UpdateKeybindRowVisual(previous, _activeProfile?.KeybindSchema?.DualSlot == true);

        if (playSound)
            SoundRequested?.Invoke(this, "back");
    }

    private void ClearCapturedBinding()
    {
        if (_capturingRow is null || _activeProfile?.KeybindSchema is not { } schema)
            return;

        KeybindRowState row = _capturingRow;
        int slot = _capturingSlot;
        CancelKeybindCapture(playSound: false);
        SoundRequested?.Invoke(this, "selected");

        var (primary, secondary) = ReadEffectiveKeybindTokens(row.Action, schema.DualSlot);
        if (schema.DualSlot && slot == 1)
            secondary = string.Empty;
        else
            primary = string.Empty;

        SaveKeybindActionTokens(_activeProfile, schema, row, primary, secondary);
        SetProfileSyncStatus(string.Format(CultureInfo.CurrentCulture,
            TextOr("keybindsClearedFormat", "已清除「{0}」的按键绑定"), row.Action.Label(CurrentLocale)));
    }

    private void CommitCapturedToken(string token)
    {
        if (_capturingRow is null || _activeProfile?.KeybindSchema is not { } schema)
            return;

        KeybindRowState row = _capturingRow;
        int slot = _capturingSlot;
        CancelKeybindCapture(playSound: false);
        SoundRequested?.Invoke(this, "selected");

        var (primary, secondary) = ReadEffectiveKeybindTokens(row.Action, schema.DualSlot);
        if (schema.DualSlot && slot == 1)
            secondary = token;
        else
            primary = token;

        SaveKeybindActionTokens(_activeProfile, schema, row, primary, secondary);

        string locale = CurrentLocale;
        string displayToken = LauncherControlsIni.DisplayToken(token, locale);
        string actionName = row.Action.Label(locale);

        var shared = FindOtherActionsUsingToken(schema, row.Action.Key, token, locale);
        if (shared.Count > 0)
        {
            SetProfileSyncStatus(string.Format(CultureInfo.CurrentCulture,
                TextOr("keybindsBoundSharedFormat", "已将「{0}」绑定为 {1}（同时绑定于：{2}）"),
                actionName, displayToken, string.Join("、", shared.Take(3))));
        }
        else
        {
            SetProfileSyncStatus(string.Format(CultureInfo.CurrentCulture,
                TextOr("keybindsBoundFormat", "已将「{0}」绑定为 {1}"),
                actionName, displayToken));
        }
    }

    private List<string> FindOtherActionsUsingToken(PortKeybindSchema schema, string excludeActionKey,
        string token, string locale)
    {
        var matches = new List<string>();
        foreach (PortKeybindGroup group in schema.Groups)
        {
            foreach (PortKeybindAction action in group.Actions)
            {
                if (string.Equals(action.Key, excludeActionKey, StringComparison.OrdinalIgnoreCase))
                    continue;
                var (p, s) = ReadEffectiveKeybindTokens(action, schema.DualSlot);
                if (string.Equals(p, token, StringComparison.OrdinalIgnoreCase)
                    || (schema.DualSlot && string.Equals(s, token, StringComparison.OrdinalIgnoreCase)))
                {
                    matches.Add(action.Label(locale));
                }
            }
        }
        return matches;
    }

    private (string Primary, string Secondary) ReadEffectiveKeybindTokens(PortKeybindAction action, bool dualSlot)
    {
        string? raw = ReadRawBinding(action);
        if (raw is null)
        {
            return (
                LauncherControlsIni.NormalizeToken(action.DefaultBinding),
                dualSlot ? LauncherControlsIni.NormalizeToken(action.DefaultSecondary) : string.Empty
            );
        }

        string trimmed = raw.Trim();
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("unbound", StringComparison.OrdinalIgnoreCase)
            || trimmed.Length == 0)
        {
            return (string.Empty, string.Empty);
        }

        if (!dualSlot)
            return (LauncherControlsIni.NormalizeToken(trimmed), string.Empty);

        string[] parts = trimmed.Split(',', StringSplitOptions.TrimEntries);
        string p = parts.Length > 0 ? LauncherControlsIni.NormalizeToken(parts[0]) : string.Empty;
        string s = parts.Length > 1 ? LauncherControlsIni.NormalizeToken(parts[1]) : string.Empty;
        return (p, s);
    }

    private string? ReadRawBinding(PortKeybindAction action)
    {
        if (_controlsIni is null)
            return null;
        string section = action.Section.Length > 0 ? action.Section : _controlsIni.KeysSection;
        string? value = _controlsIni.BackingIni.Get(section, action.Key);
        if (value is null && _activeProfile?.Id == "vodka-09" && Vodka09Bindings.MissingPitchIsUnbound(_controlsIni, action.Key))
            return "none";
        return value;
    }

    private bool IsKeybindActionModified(PortKeybindAction action, bool dualSlot)
    {
        var (p, s) = ReadEffectiveKeybindTokens(action, dualSlot);
        string defP = LauncherControlsIni.NormalizeToken(action.DefaultBinding);
        string defS = dualSlot ? LauncherControlsIni.NormalizeToken(action.DefaultSecondary) : string.Empty;
        return !string.Equals(p, defP, StringComparison.OrdinalIgnoreCase)
            || (dualSlot && !string.Equals(s, defS, StringComparison.OrdinalIgnoreCase));
    }

    private void SaveKeybindActionTokens(PortLaunchProfile profile, PortKeybindSchema schema,
        KeybindRowState row, string primary, string secondary)
    {
        string? installDir = CurrentProfileInstallDir();
        _controlsIni ??= LauncherControlsIni.Load(profile, installDir: installDir);
        string section = row.Action.Section.Length > 0 ? row.Action.Section : _controlsIni.KeysSection;
        string normP = LauncherControlsIni.NormalizeToken(primary);
        string normS = row.SecondaryChip is not null ? LauncherControlsIni.NormalizeToken(secondary) : string.Empty;

        string defP = LauncherControlsIni.NormalizeToken(row.Action.DefaultBinding);
        string defS = schema.DualSlot ? LauncherControlsIni.NormalizeToken(row.Action.DefaultSecondary) : string.Empty;
        bool matchesDefault = string.Equals(normP, defP, StringComparison.OrdinalIgnoreCase)
            && (!schema.DualSlot || string.Equals(normS, defS, StringComparison.OrdinalIgnoreCase));

        string combined = normS.Length > 0 ? (normP.Length > 0 ? $"{normP}, {normS}" : normS) : normP;
        bool pitch = profile.Id == "vodka-09" && Vodka09Bindings.WritePitch(_controlsIni, row.Action, combined);
        if (!pitch && matchesDefault)
        {
            _controlsIni.BackingIni.Remove(section, row.Action.Key);
        }
        else if (!pitch && combined.Length == 0)
        {
            _controlsIni.ClearBinding(row.Action.Key, section);
        }
        else if (!pitch)
        {
            _controlsIni.SetBinding(row.Action.Key, combined, section);
        }

        if (!LauncherControlsIni.Save(profile, _controlsIni, out string error, installDir: installDir))
        {
            SetProfileSyncStatus(string.Format(CultureInfo.CurrentCulture,
                TextOr("portProfileSaveFailedFormat", "保存失败：{0}"), error));
        }

        UpdateKeybindRowVisual(row, schema.DualSlot);
        UpdateSubPageNavVisuals();
        UpdatePreview();
    }

    private void ResetKeybindActionToDefault(PortLaunchProfile profile, PortKeybindSchema schema, KeybindRowState row)
    {
        string? installDir = CurrentProfileInstallDir();
        _controlsIni ??= LauncherControlsIni.Load(profile, installDir: installDir);
        string section = row.Action.Section.Length > 0 ? row.Action.Section : _controlsIni.KeysSection;
        if (profile.Id != "vodka-09" || !Vodka09Bindings.WritePitch(_controlsIni, row.Action, row.Action.DefaultBinding))
            _controlsIni.BackingIni.Remove(section, row.Action.Key);

        if (LauncherControlsIni.Save(profile, _controlsIni, out string error, installDir: installDir))
        {
            string fileName = ResolveControlsIniFileName(profile, installDir);
            SetProfileSyncStatus(string.Format(CultureInfo.CurrentCulture,
                TextOr("portProfileSavedFileFormat", "已自动保存至 {0}"), fileName));
        }
        else
        {
            SetProfileSyncStatus(string.Format(CultureInfo.CurrentCulture,
                TextOr("portProfileSaveFailedFormat", "保存失败：{0}"), error));
        }

        UpdateKeybindRowVisual(row, schema.DualSlot);
        UpdateSubPageNavVisuals();
        UpdatePreview();
    }

    private void ResetAllKeybinds(PortLaunchProfile profile, PortKeybindSchema schema)
    {
        CancelKeybindCapture(playSound: false);
        SoundRequested?.Invoke(this, "selected");
        string? installDir = CurrentProfileInstallDir();
        _controlsIni ??= LauncherControlsIni.Load(profile, installDir: installDir);

        foreach (PortKeybindGroup group in schema.Groups)
        {
            foreach (PortKeybindAction action in group.Actions)
            {
                string section = action.Section.Length > 0 ? action.Section : _controlsIni.KeysSection;
                _controlsIni.BackingIni.Remove(section, action.Key);
            }
        }

        bool ok = LauncherControlsIni.Save(profile, _controlsIni, out string error, installDir: installDir);
        foreach (KeybindRowState row in _keybindRows)
            UpdateKeybindRowVisual(row, schema.DualSlot);

        SetProfileSyncStatus(ok
            ? TextOr("keybindsResetAllDone", "已恢复默认键位配置")
            : string.Format(CultureInfo.CurrentCulture, TextOr("portProfileSaveFailedFormat", "保存失败：{0}"), error));

        UpdateSubPageNavVisuals();
        UpdatePreview();
    }

    private void UpdateKeybindRowVisual(KeybindRowState state, bool dualSlot)
    {
        string locale = CurrentLocale;
        var (primary, secondary) = ReadEffectiveKeybindTokens(state.Action, dualSlot);
        bool modified = IsKeybindActionModified(state.Action, dualSlot);
        bool capturingPrimary = ReferenceEquals(_capturingRow, state) && _capturingSlot == 0;
        bool capturingSecondary = ReferenceEquals(_capturingRow, state) && _capturingSlot == 1;

        ApplyChipVisual(state.PrimaryChip, state.PrimaryChipText, primary, capturingPrimary,
            !string.Equals(primary, LauncherControlsIni.NormalizeToken(state.Action.DefaultBinding), StringComparison.OrdinalIgnoreCase),
            locale);

        if (dualSlot && state.SecondaryChip is not null && state.SecondaryChipText is not null)
        {
            ApplyChipVisual(state.SecondaryChip, state.SecondaryChipText, secondary, capturingSecondary,
                !string.Equals(secondary, LauncherControlsIni.NormalizeToken(state.Action.DefaultSecondary), StringComparison.OrdinalIgnoreCase),
                locale);
        }

        bool hasAnyBinding = primary.Length > 0 || (dualSlot && secondary.Length > 0);
        state.ClearButton.Visibility = hasAnyBinding ? Visibility.Visible : Visibility.Collapsed;
        state.ResetButton.Visibility = modified ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyChipVisual(Button chip, TextBlock textBlock, string token, bool isCapturing,
        bool isSlotModified, string locale)
    {
        Brush surface = (Brush)Resources["PaneSurfaceBrush"];
        Brush line = (Brush)Resources["PaneLineBrush"];
        Brush text = (Brush)Resources["PaneTextBrush"];
        Brush muted = (Brush)Resources["PaneMutedBrush"];
        Brush accent = (Brush)Resources["PaneAccentBrush"];
        Brush accentSoft = (Brush)Resources["PaneAccentSoftBrush"];
        Brush onAccentSoft = (Brush)Resources["PaneOnAccentSoftBrush"];

        if (isCapturing)
        {
            textBlock.Text = TextOr("keybindsCaptureWaiting", "请按键…");
            textBlock.Foreground = onAccentSoft;
            chip.Background = accentSoft;
            chip.BorderBrush = accent;
            chip.BorderThickness = new Thickness(1.5);
            return;
        }

        if (token.Length == 0)
        {
            textBlock.Text = TextOr("keybindsUnbound", "未绑定");
            textBlock.Foreground = muted;
            chip.Background = surface;
            chip.BorderBrush = line;
            chip.BorderThickness = new Thickness(1);
            return;
        }

        textBlock.Text = LauncherControlsIni.DisplayToken(token, locale);
        textBlock.Foreground = isSlotModified ? onAccentSoft : text;
        chip.Background = isSlotModified ? accentSoft : surface;
        chip.BorderBrush = isSlotModified ? accent : line;
        chip.BorderThickness = new Thickness(1);
    }

    private void ApplyKeybindsFilter()
    {
        if (_keybindGroupContainers.Count == 0)
            return;

        string query = (_keybindsFilterQuery ?? string.Empty).Trim().ToLowerInvariant();
        string[] tokens = query.Length > 0
            ? query.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            : [];
        string locale = CurrentLocale;
        bool dualSlot = _activeProfile?.KeybindSchema?.DualSlot == true;
        int totalVisible = 0;

        foreach (KeybindGroupContainer group in _keybindGroupContainers)
        {
            int groupVisible = 0;
            foreach (KeybindRowState row in group.Rows)
            {
                bool match = true;
                if (tokens.Length > 0)
                {
                    var (p, s) = ReadEffectiveKeybindTokens(row.Action, dualSlot);
                    string haystack = $"{row.SearchBaseText} {p} {LauncherControlsIni.DisplayToken(p, locale)} {s} {LauncherControlsIni.DisplayToken(s, locale)}"
                        .ToLowerInvariant();
                    foreach (string token in tokens)
                    {
                        if (!haystack.Contains(token, StringComparison.Ordinal))
                        {
                            match = false;
                            break;
                        }
                    }
                }
                row.RowContainer.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                if (match)
                {
                    groupVisible += 1;
                    totalVisible += 1;
                }
            }
            group.Container.Visibility = groupVisible > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_keybindsEmptyCard is not null)
            _keybindsEmptyCard.Visibility = totalVisible == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshKeybindThemeVisuals()
    {
        bool dualSlot = _activeProfile?.KeybindSchema?.DualSlot == true;
        foreach (KeybindRowState row in _keybindRows)
            UpdateKeybindRowVisual(row, dualSlot);
    }

    private void ApplyKeybindCornerRadius()
    {
        var chip = new CornerRadius(_rounded ? 6 : 0);
        var small = new CornerRadius(_rounded ? 5 : 0);
        var panel = new CornerRadius(_rounded ? 7 : 0);
        foreach (KeybindRowState row in _keybindRows)
        {
            row.PrimaryChip.CornerRadius = chip;
            if (row.SecondaryChip is not null)
                row.SecondaryChip.CornerRadius = chip;
            row.ClearButton.CornerRadius = small;
            row.ResetButton.CornerRadius = small;
            row.CapturePanel.CornerRadius = panel;
            row.CapturePad.CornerRadius = chip;
        }
    }
}
