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
using Slot = LauncherVI.Engine.KeybindAssignments.Slot;

namespace LauncherVI;

/// <summary>Shared binding list. Only the active row owns a recording surface.</summary>
internal sealed class KeybindEditor
{
    private sealed record Row(PortKeybindGroup Group, PortKeybindAction Action, StackPanel Panel,
        Button Primary, Button? Secondary, Button Reset, string Search);
    private readonly PortLaunchProfile _profile;
    private readonly string? _installDir;
    private readonly string _locale;
    private readonly Func<string, string> _text;
    private readonly Action<string> _sound;
    private readonly Action<string> _status;
    private readonly Action _changed;
    private readonly Func<bool> _canEdit;
    private readonly Func<LauncherDialogTheme>? _dialogTheme;
    private readonly bool _compact;
    private readonly bool _dual;
    private readonly bool _motion;
    private readonly ResourceDictionary _resources;
    private readonly List<Row> _rows = [];
    private readonly List<(PortKeybindGroup Group, TextBlock Title)> _headers = [];
    private readonly TextBlock _count;
    private readonly Grid _columns;
    private readonly Button _resetAll;
    private KeybindAssignments _bindings;
    private Row? _recording;
    private Slot _slot;
    private Border? _feedback;
    private readonly List<Button> _choices = [];
    private int _choiceIndex;
    private bool _conflict;
    private string _query = "";
    private bool _only;
    internal bool HasResults { get; private set; }

    internal StackPanel Root { get; } = new();
    internal ControlsIniDocument Document { get; private set; }
    internal bool IsCapturing => _recording != null;
    internal int ModifiedCount => _rows.Count(r => _bindings.IsModified(r.Action));
    internal FrameworkElement? Find(string key) => _rows.FirstOrDefault(r => r.Action.Key == key)?.Panel;
    internal IEnumerable<Control> FocusStops
    {
        get
        {
            foreach (var row in _rows)
            {
                yield return row.Primary;
                if (row.Secondary != null) yield return row.Secondary;
                yield return row.Reset;
            }
            yield return _resetAll;
        }
    }

    internal KeybindEditor(UserControl owner, PortLaunchProfile profile, ControlsIniDocument document,
        string? installDir, string locale, Func<string, string> text, Action<string> sound, Action<string> status,
        Action changed, Func<bool> canEdit, bool animate, Func<LauncherDialogTheme>? dialogTheme = null)
    {
        _profile = profile;
        Document = document;
        _bindings = new(profile, document);
        _installDir = installDir;
        _locale = locale;
        _text = text;
        _sound = sound;
        _status = status;
        _changed = changed;
        _canEdit = canEdit;
        _motion = animate;
        _dialogTheme = dialogTheme;
        _compact = owner is LaunchParamsFlyoutPane;
        _resources = owner.Resources;
        _dual = profile.KeybindSchema!.DualSlot;
        _columns = Columns();
        _count = Label("", "Muted", 12);
        Add(_columns, _count, 0);
        Add(_columns, Center(text("keybindsPrimarySlot")), 1);
        if (_dual) Add(_columns, Center(text("keybindsSecondarySlot")), 2);
        Root.Children.Add(_columns);
        foreach (var group in profile.KeybindSchema.Groups.Where(g => g.Actions.Count > 0))
        {
            var title = Label(group.Label(locale), _compact ? "AccentStrong" : "Accent", 12);
            title.FontWeight = FontWeights.SemiBold;
            title.Margin = new Thickness(0, 10, 0, 3);
            AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level3);
            Root.Children.Add(title);
            _headers.Add((group, title));
            foreach (var action in group.Actions) BuildRow(group, action);
        }
        _resetAll = Command(text("keybindsResetAll"), "KeybindsResetAllButton", ConfirmReset);
        _resetAll.HorizontalAlignment = HorizontalAlignment.Right;
        _resetAll.Margin = new Thickness(0, 10, 0, 0);
        Root.Children.Add(_resetAll);
        Root.Unloaded += (_, _) => CancelCapture();
        LauncherCornerStyle.Sweep(Root);
        RefreshTheme();
    }

    private Brush Color(string name) => (Brush)_resources[(_compact ? "Fp" : "Pane") + name + "Brush"];
    private string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, _text(key), args);
    private TextBlock Label(string text, string brush, double size) => new()
    {
        Text = text, FontSize = size, Foreground = Color(brush),
        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
    };
    private TextBlock Center(string value)
    {
        var label = Label(value, "Muted", 12);
        label.TextAlignment = TextAlignment.Center;
        return label;
    }
    private static void Add(Grid grid, FrameworkElement element, int column)
    {
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private Grid Columns()
    {
        var grid = new Grid { ColumnSpacing = _compact ? 5 : 8 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < (_dual ? 2 : 1); i++)
            grid.ColumnDefinitions.Add(new()
            {
                Width = new GridLength(_compact ? .54 : .38, GridUnitType.Star),
                MinWidth = 48, MaxWidth = _compact ? 92 : 122,
            });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(30) });
        return grid;
    }

    private Button Command(string name, string id, Action run, bool chip = false)
    {
        var button = new Button
        {
            Style = (Style)_resources[_compact ? "FpActionStyle" : chip ? "PaneKeyChipButtonStyle" : "PaneSecondaryButtonStyle"],
            Content = name, MinWidth = 0, MinHeight = 30, Padding = new Thickness(chip ? 3 : 8, 3, chip ? 3 : 8, 3),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(button, id);
        LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(6));
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => run();
        button.KeyDown += (_, args) =>
        {
            if (args.Key is not (VirtualKey.Enter or VirtualKey.GamepadA)) return;
            args.Handled = true;
            if (!args.KeyStatus.WasKeyDown) run();
        };
        if (_motion) LauncherButtonMotion.AttachFade(button);
        return button;
    }

    private void BuildRow(PortKeybindGroup group, PortKeybindAction action)
    {
        string label = action.Label(_locale), description = action.Description(_locale);
        var panel = new StackPanel { Spacing = 4 };
        var grid = Columns();
        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(Label(label, "Text", 13));
        if (!string.IsNullOrWhiteSpace(description) && description != label)
        {
            if (_compact) ToolTipService.SetToolTip(labels, description);
            else labels.Children.Add(Label(description, "Muted", 12));
        }
        Add(grid, labels, 0);
        Row row = null!;
        var primary = Command(label, $"KeybindChip_{action.Key}", () => Start(row, false), true);
        Add(grid, primary, 1);
        Button? secondary = null;
        if (_bindings.HasSecondary(action))
        {
            secondary = Command(label, $"KeybindChip2_{action.Key}", () => Start(row, true), true);
            Add(grid, secondary, 2);
        }
        else if (_dual)
        {
            var dash = Center("—");
            ToolTipService.SetToolTip(dash, _text("keybindsSingle"));
            Add(grid, dash, 2);
        }
        var reset = Command($"{label} · {_text("portProfileResetItem")}", $"KeybindReset_{action.Key}",
            () => Save(changes => changes.Reset(action)));
        LauncherFocusFrost.SetContentPadding(reset, new Thickness(3));
        reset.Content = new FontIcon { Glyph = "\uE7A7", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12 };
        ToolTipService.SetToolTip(reset, _text("portProfileResetItem"));
        Add(grid, reset, _dual ? 3 : 2);
        panel.Children.Add(new Border
        {
            BorderBrush = Color("Line"), BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, _compact ? 5 : 9, 0, _compact ? 5 : 9), Child = grid,
        });
        row = new(group, action, panel, primary, secondary, reset, $"{action.Key} {label} {description} {group.Label(_locale)}");
        _rows.Add(row);
        if (_motion) LauncherButtonMotion.AttachFade(panel);
        Root.Children.Add(panel);
    }

    internal void RefreshTheme()
    {
        foreach (var row in _rows) UpdateRow(row);
        Filter(_query, _only);
    }

    private void UpdateRow(Row row)
    {
        var pair = _bindings.Read(row.Action);
        SetKey(row.Primary, pair.Primary, false, row.Action.DefaultBinding);
        if (row.Secondary != null) SetKey(row.Secondary, pair.Secondary, true, row.Action.DefaultSecondary);
        row.Reset.Visibility = _bindings.IsModified(row.Action) ? Visibility.Visible : Visibility.Collapsed;

        void SetKey(Button chip, string token, bool secondary, string original)
        {
            bool active = _recording == row && _slot.Secondary == secondary;
            bool modified = !token.Equals(LauncherControlsIni.NormalizeToken(original), StringComparison.OrdinalIgnoreCase);
            string value = LauncherControlsIni.DisplayToken(token, _locale);
            string title = row.Action.Label(_locale) + " · " + _text(secondary ? "keybindsSecondarySlot" : "keybindsPrimarySlot");
            string caption = active ? "…" : token.Length == 0 ? "+" : value;
            var content = Label(caption, active || modified ? "OnAccentSoft" : token.Length == 0 ? "Muted" : "Text", 12);
            content.FontWeight = FontWeights.SemiBold;
            content.TextAlignment = TextAlignment.Center;
            chip.Content = content;
            AutomationProperties.SetName(chip, $"{title} · {(active ? _text("keybindsCaptureWaiting") : value)}");
            ToolTipService.SetToolTip(chip, $"{title} · {value}");
            chip.BorderThickness = new Thickness(1);
            chip.BorderBrush = Color(active || modified ? "Accent" : "Line");
            chip.Background = Color(active || modified ? "AccentSoft" : "Surface");
        }
    }

    internal void Filter(string query, bool modifiedOnly)
    {
        if (_query != query || _only != modifiedOnly) CancelCapture();
        (_query, _only) = (query, modifiedOnly);
        var terms = query.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        int count = 0;
        foreach (var row in _rows)
        {
            bool show = !modifiedOnly || _bindings.IsModified(row.Action);
            if (show && terms.Length > 0)
            {
                var (p, s) = _bindings.Read(row.Action);
                string haystack = $"{row.Search} {p} {LauncherControlsIni.DisplayToken(p, _locale)} {s} {LauncherControlsIni.DisplayToken(s, _locale)}";
                show = terms.All(term => haystack.Contains(term, StringComparison.OrdinalIgnoreCase));
            }
            row.Panel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) count++;
        }
        foreach (var (group, title) in _headers)
            title.Visibility = _rows.Any(r => r.Group == group && r.Panel.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
        _count.Text = Format("keybindsActionCount", count);
        HasResults = count > 0;
        _columns.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _resetAll.Visibility = !_compact && count > 0 && ModifiedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Start(Row row, bool secondary)
    {
        var slot = new Slot(row.Action, secondary);
        bool same = _recording == row && _slot == slot;
        CancelCapture();
        if (same) { _sound("back"); return; }
        if (!_canEdit()) return;
        _recording = row;
        _slot = slot;
        _sound("selected");
        UpdateRow(row);
        var prompt = Label(Format("keybindsCapturePromptFormat", row.Action.Label(_locale)), "Text", 12);
        string rulesKey = "keybindsCaptureRulesHint";
        string rulesText = _text(rulesKey);
        if (string.Equals(rulesText, rulesKey, StringComparison.Ordinal))
        {
            rulesText = _locale switch
            {
                "zh-Hant" => "按 Backspace 清空目前槽位 · Esc 取消 · 滑鼠按鍵與滾輪須在此框內觸發 · 暫不支援手把按鍵",
                "en" => "Press Backspace to clear · Esc to cancel · Click mouse or scroll inside this box · Gamepad buttons are not supported yet",
                "ja" => "Backspace でクリア · Esc でキャンセル · マウス操作はこの枠内で入力 · コントローラーは未対応",
                _ => "按 Backspace 清空当前槽位 · Esc 取消 · 鼠标按键与滚轮需在此框内触发 · 暂不支持手柄按键",
            };
        }
        var padContent = new StackPanel { Spacing = 4 };
        padContent.Children.Add(prompt);
        padContent.Children.Add(Label(rulesText, "Muted", 11));
        var pad = new Border
        {
            Background = Color("Surface"), BorderBrush = Color("Accent"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(9), Child = padContent,
        };
        AutomationProperties.SetAutomationId(pad, $"KeybindCapturePad_{row.Action.Key}");
        pad.PointerPressed += (_, args) =>
        {
            if (_recording != row || _conflict) return;
            string? button = args.GetCurrentPoint(pad).Properties.PointerUpdateKind switch
            {
                PointerUpdateKind.LeftButtonPressed => "LMB",
                PointerUpdateKind.RightButtonPressed => "RMB",
                PointerUpdateKind.MiddleButtonPressed => "MMB",
                PointerUpdateKind.XButton1Pressed => "Mouse4",
                PointerUpdateKind.XButton2Pressed => "Mouse5",
                _ => null,
            };
            if (LauncherControlsIni.TokenFromMouseButton(button) is not { } token) return;
            args.Handled = true;
            Propose(token);
        };
        pad.PointerWheelChanged += (_, args) =>
        {
            if (_recording != row || _conflict) return;
            int delta = args.GetCurrentPoint(pad).Properties.MouseWheelDelta;
            if (delta == 0) return;
            args.Handled = true;
            Propose(delta > 0 ? "WheelUp" : "WheelDown");
        };
        ShowFeedback(pad, Command(_text("portProfileClearValue"), "KeybindClear_" + row.Action.Key, ClearSlot),
            CancelButton());
    }

    private Button CancelButton() => Command(_text("keybindsCaptureCancel"), "KeybindCancel", () => CancelCapture(true));

    private void ShowFeedback(FrameworkElement message, params Button[] buttons)
    {
        if (_recording is not { } row) return;
        if (_feedback != null) row.Panel.Children.Remove(_feedback);
        _choices.Clear();
        _choices.AddRange(buttons);
        _choiceIndex = 0;
        var actions = new Grid { ColumnSpacing = 5 };
        foreach (var button in buttons)
        {
            actions.ColumnDefinitions.Add(new());
            LauncherFocusFrost.SetContentPadding(button, new Thickness(2, 4, 2, 4));
            button.Content = CenteredButtonText((string)button.Content);
            Add(actions, button, actions.ColumnDefinitions.Count - 1);
        }
        var body = new StackPanel { Spacing = 7 };
        body.Children.Add(message);
        body.Children.Add(actions);
        _feedback = new Border
        {
            Background = Color("AccentSoft"), CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8), Child = body,
        };
        if (_motion) LauncherButtonMotion.AttachFade(_feedback);
        row.Panel.Children.Add(_feedback);
        LauncherCornerStyle.Sweep(_feedback);
        var current = _feedback;
        current.Loaded += (_, _) =>
        {
            if (_feedback != current) return;
            if (_conflict) _choices[0].Focus(FocusState.Keyboard);
            current.StartBringIntoView();
        };
    }

    private static TextBlock CenteredButtonText(string text) => new()
    {
        Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
    };

    internal void CancelCapture(bool playSound = false)
    {
        if (_recording is not { } row) return;
        var chip = _slot.Secondary ? row.Secondary! : row.Primary;
        _recording = null;
        if (_feedback != null) row.Panel.Children.Remove(_feedback);
        _feedback = null;
        _choices.Clear();
        _conflict = false;
        UpdateRow(row);
        if (playSound)
        {
            _sound("back");
            chip.Focus(FocusState.Programmatic);
        }
    }

    internal bool TryHandleCaptureKeyDown(KeyRoutedEventArgs args)
    {
        if (_recording == null) return false;
        args.Handled = true;
        if (args.KeyStatus.WasKeyDown) return true;
        if (args.Key == VirtualKey.Escape) { CancelCapture(true); return true; }
        if (_conflict)
        {
            if (args.Key is VirtualKey.Tab or VirtualKey.Right or VirtualKey.Left)
            {
                bool back = args.Key == VirtualKey.Left || (args.Key == VirtualKey.Tab &&
                    InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down));
                _choiceIndex = (_choiceIndex + (back ? -1 : 1) + _choices.Count) % _choices.Count;
                _choices[_choiceIndex].Focus(FocusState.Keyboard);
            }
            else if (args.Key is VirtualKey.Enter or VirtualKey.Space or VirtualKey.GamepadA)
            {
                // Let the focused command receive the key, without routing it to the outer drawer.
                args.Handled = false;
            }
            return true;
        }
        if (args.Key == VirtualKey.Back) { ClearSlot(); return true; }
        int vk = ResolveVirtualKeyForCapture(args.Key, args.KeyStatus.IsExtendedKey);
        string? token = LauncherControlsIni.TokenFromVirtualKey(vk, args.KeyStatus.IsExtendedKey);
        if (!string.IsNullOrEmpty(token)) Propose(token);
        else _status(Format("keybindsUnsupportedKeyFormat", System.IO.Path.GetFileName(Document.FilePath)));
        return true;
    }

    private void ClearSlot()
    {
        var target = _slot;
        Save(changes => changes.Assign(target, ""));
    }

    private void Propose(string token)
    {
        if (_recording is not { } row) return;
        var target = _slot;
        var hits = _bindings.Conflicts(row.Group, target, token).ToList();
        if (hits.Count == 0) { Save(changes => changes.Assign(target, token)); return; }
        _conflict = true;
        var choices = new List<Button> { CancelButton() };
        // Never guess which existing action a multi-way swap should overwrite.
        if (hits.All(h => h.Action != row.Action))
            choices.Add(Command(_text("keybindsShare"), "KeybindShare", () => Save(c => c.Assign(target, token))));
        var other = hits[0];
        if (hits.Count == 1 && _bindings.Value(target).Length > 0)
            choices.Add(Command(_text("keybindsSwap"), "KeybindSwap", () => Save(c => c.Assign(target, token, other))));
        var names = hits.Select(hit => hit.Action.Label(_locale) + " · " +
            _text(hit.Secondary ? "keybindsSecondarySlot" : "keybindsPrimarySlot"));
        ShowFeedback(Label(Format("keybindsConflict", LauncherControlsIni.DisplayToken(token, _locale),
            string.Join(" / ", names)), "Text", 13), choices.ToArray());
    }

    private async void ConfirmReset()
    {
        CancelCapture();
        if (_dialogTheme == null || Root.XamlRoot is not { } root || !_canEdit()) return;
        var theme = _dialogTheme();
        var dialog = LauncherDialog.Create(root, theme, _text("keybindsResetAll"),
            LauncherDialog.Text(Format("keybindsResetConfirm", ModifiedCount), theme),
            primaryButtonText: _text("keybindsResetAll"), closeButtonText: _text("cancel"),
            defaultButton: ContentDialogButton.Close);
        if (await LauncherDialog.ShowSerializedAsync(dialog) == ContentDialogResult.Primary && Root.IsLoaded)
            Save(changes => changes.ResetAll());
    }

    private void Save(Action<KeybindAssignments> change)
    {
        var chip = _slot.Secondary ? _recording?.Secondary : _recording?.Primary;
        CancelCapture();
        if (!Root.IsLoaded || !_canEdit()) return;
        var next = LauncherControlsIni.Load(_profile, installDir: _installDir);
        var edits = new KeybindAssignments(_profile, next);
        // Edits to camera settings may coexist with a capture. A stale binding must never overwrite a newer choice.
        if (_rows.Any(row => edits.Read(row.Action) != _bindings.Read(row.Action)))
        {
            Document = next;
            _bindings = edits;
            RefreshTheme();
            _changed();
            _status(_text("keybindsChangedExternally"));
            return;
        }
        change(edits);
        if (!LauncherControlsIni.Save(_profile, next, out string error, installDir: _installDir))
        {
            _status(Format("portProfileSaveFailedFormat", error));
            return;
        }
        Document = next;
        _bindings = edits;
        RefreshTheme();
        _changed();
        _status(Format("portProfileSavedFileFormat", System.IO.Path.GetFileName(next.FilePath)));
        _sound("selected");
        chip?.Focus(FocusState.Programmatic);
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
}
