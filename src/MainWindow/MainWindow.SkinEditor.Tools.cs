using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private sealed class SkinEditorOverlay(string theme, int version)
    {
        internal readonly string Theme = theme;
        internal readonly int Version = version;
        internal Control? PreviousFocus;
        internal readonly Grid Layer = new() { TabFocusNavigation = KeyboardNavigationMode.Cycle };
        internal readonly Canvas Canvas = new();
        internal readonly List<Border> Outlines = new();
        internal readonly Border VerticalGuide = new() { Width = 1 };
        internal readonly Border HorizontalGuide = new() { Height = 1 };
        internal readonly Border Grip = new();
        internal readonly Border Toolbar = new() { Padding = new Thickness(8), Margin = new Thickness(8),
            VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center };
        internal readonly LauncherComboBox Picker = new() { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        internal readonly MenuFlyout ResetMenu = new();
        internal readonly TextBlock Hint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        internal readonly List<Button> SlotCommands = new();
        internal Button Undo = null!, Redo = null!, Cancel = null!, Apply = null!;
        internal bool Updating;
        internal SkinFrame Handle;
        internal Storyboard? Motion;
    }

    private static FontIcon SkinEditorIcon(string glyph) => new()
    {
        Glyph = glyph, FontSize = 16, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets")
    };

    private SkinEditorOverlay CreateSkinEditorOverlay(SkinEditorScope scope)
    {
        var overlay = new SkinEditorOverlay(scope.Theme, scope.LayoutVersion)
        {
            PreviousFocus = FocusManager.GetFocusedElement(Root.XamlRoot) as Control
        };
        var layer = overlay.Layer;
        Grid.SetRow(layer, 1);
        Canvas.SetZIndex(layer, 13);
        AutomationProperties.SetAutomationId(layer, "SkinEditor");
        AutomationProperties.SetName(layer, _text.Get("skinEditTitle"));
        var canvas = overlay.Canvas;
        canvas.Background = (Brush)Root.Resources["TransparentShellBrush"];
        var glyph = SkinEditorIcon("\uE747");
        glyph.Foreground = (Brush)Root.Resources["AccentLabelBrush"];
        overlay.Grip.Child = glyph;
        overlay.Grip.Background = (Brush)Root.Resources["AccentBrush"];
        LauncherCornerStyle.Apply(overlay.Grip, Border.CornerRadiusProperty, new CornerRadius(4));
        overlay.VerticalGuide.Background = overlay.HorizontalGuide.Background = (Brush)Root.Resources["FocusBrush"];
        foreach (var item in new[] { overlay.VerticalGuide, overlay.HorizontalGuide, overlay.Grip })
        {
            item.Visibility = Visibility.Collapsed;
            item.IsHitTestVisible = false;
            Canvas.SetZIndex(item, 1);
            canvas.Children.Add(item);
        }
        canvas.PointerPressed += SkinEditorPressed;
        canvas.PointerMoved += SkinEditorMoved;
        canvas.PointerReleased += SkinEditorReleased;
        canvas.PointerCanceled += SkinEditorCaptureLost;
        canvas.PointerCaptureLost += SkinEditorCaptureLost;
        canvas.PointerWheelChanged += SkinEditorWheel;
        layer.Children.Add(canvas);
        layer.PreviewKeyDown += SkinEditorKeyDown;
        layer.Children.Add(overlay.Toolbar);
        var content = new StackPanel { Spacing = 4 };
        overlay.Toolbar.Child = content;
        var row = new Grid
        {
            ColumnSpacing = 8,
            ColumnDefinitions = { new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } }
        };
        var actions = new StackPanel { Spacing = 4, Orientation = Orientation.Horizontal };
        Grid.SetColumn(actions, 1);
        row.Children.Add(overlay.Picker);
        row.Children.Add(actions);
        content.Children.Add(row);
        content.Children.Add(overlay.Hint);
        AutomationProperties.SetAutomationId(overlay.Picker, "SkinEditorComponent");
        AutomationProperties.SetName(overlay.Picker, _text.Get("skinEditComponent"));
        AutomationProperties.SetLiveSetting(overlay.Hint, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        overlay.Picker.SelectionChanged += (_, _) =>
        {
            if (overlay.Updating || _skinEditorPage is not { } page ||
                overlay.Picker.SelectedIndex is not (>= 0 and < 64) || overlay.Picker.SelectedIndex >= page.Visible.Count)
                return;
            CancelSkinGesture();
            _skinEditorSelection = page.Visible[overlay.Picker.SelectedIndex].Id;
            PaintSkinEditor();
        };

        Button Command(string key, string glyph, Action? click = null)
        {
            var button = new Button
            {
                Content = SkinEditorIcon(glyph), MinWidth = 32, Height = 32, Padding = new Thickness(6, 0, 6, 0)
            };
            AutomationProperties.SetAutomationId(button, "SkinEditor." + key);
            AutomationProperties.SetName(button, _text.Get(key));
            ToolTipService.SetToolTip(button, _text.Get(key));
            if (click is not null) button.Click += (_, _) => click();
            actions.Children.Add(button);
            return button;
        }

        overlay.Undo = Command("skinEditUndo", "\uE7A7", () => SkinEditorHistory(false));
        overlay.Redo = Command("skinEditRedo", "\uE7A6", () => SkinEditorHistory(true));
        overlay.SlotCommands.Add(Command("skinEditSmaller", "\uE738", () => StepSkinEditor(0, 0, -.05)));
        overlay.SlotCommands.Add(Command("skinEditLarger", "\uE710", () => StepSkinEditor(0, 0, .05)));
        var reset = Command("skinEditReset", "\uE777");
        reset.Flyout = overlay.ResetMenu;
        overlay.ResetMenu.AreOpenCloseAnimationsEnabled = ShellMotion;
        overlay.ResetMenu.Opening += (_, _) =>
        {
            LauncherDialog.ApplyFlyoutPalette(overlay.ResetMenu,
                LauncherDialogTheme.FromPalette(GetShellPalette(), LauncherCornerStyle.RoundedFor(Root)));
            overlay.ResetMenu.Items[0].IsEnabled = SelectedSkinSlot() != null;
        };
        foreach (var range in Enum.GetValues<SkinEditorReset>())
        {
            var name = "skinEditReset" + range;
            var item = new MenuFlyoutItem { Text = _text.Get(name) };
            AutomationProperties.SetAutomationId(item, "SkinEditor." + name);
            item.Click += (_, _) =>
            {
                CancelSkinGesture();
                if (_skinEditorPage is not { } p) return;
                _skinEditorDraft?.Reset(range, p.Scope, _skinEditorSelection);
                MeasureSkinEditor(p);
            };
            overlay.ResetMenu.Items.Add(item);
        }
        Command("skinEditMoveBar", "\uE8AB", () =>
        {
            overlay.Toolbar.VerticalAlignment = overlay.Toolbar.VerticalAlignment == VerticalAlignment.Top
                ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            AnimateSkinEditor(overlay, overlay.Toolbar, entering: true);
        });
        overlay.Cancel = Command("cancel", "\uE711", CloseSkinEditor);
        overlay.Apply = Command("skinEditApply", "\uE73E", CommitSkinEditor);
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var primary) && primary is Style style)
            overlay.Apply.Style = style;

        void Fit()
        {
            if (layer.ActualWidth < 1) return;
            bool compact = layer.ActualWidth < 540;
            overlay.Toolbar.Width = Math.Max(0, Math.Min(620, layer.ActualWidth - 16));
            overlay.Cancel.Content = compact ? SkinEditorIcon("\uE711") : _text.Get("cancel");
            overlay.Apply.Content = compact ? SkinEditorIcon("\uE73E") : _text.Get("skinEditApply");
        }

        layer.SizeChanged += (_, _) => Fit();
        layer.Loaded += (_, _) =>
        {
            if (_skinEditorOverlay != overlay) return;
            Fit();
            LauncherCornerStyle.Sweep(overlay.Toolbar);
            AnimateSkinEditor(overlay, layer, entering: true);
            overlay.Cancel.Focus(FocusState.Programmatic);
            QueueSkinEditorMeasure();
        };
        return overlay;
    }

    private void AnimateSkinEditor(SkinEditorOverlay overlay, FrameworkElement target, bool entering)
    {
        overlay.Motion?.Stop();
        if (!ShellMotion || _closed || RequiredUpdateBlocking)
        {
            if (!entering) Root.Children.Remove(overlay.Layer);
            return;
        }
        var motion = overlay.Motion = new Storyboard();
        ShellTween(motion, target, "Opacity", entering ? 0 : 1, entering ? 1 : 0, entering ? 167 : 83);
        motion.Completed += (_, _) =>
        {
            if (!ReferenceEquals(overlay.Motion, motion)) return;
            motion.Stop();
            overlay.Motion = null;
            if (!entering) Root.Children.Remove(overlay.Layer);
        };
        motion.Begin();
    }

    private void HideSkinEditorOverlay(SkinEditorOverlay overlay)
    {
        overlay.Picker.IsDropDownOpen = false;
        overlay.Toolbar.IsHitTestVisible = false;
        overlay.Layer.TabFocusNavigation = KeyboardNavigationMode.Local;
        AnimateSkinEditor(overlay, overlay.Layer, entering: false);
    }

    private string SkinEditorSlotLabel(SkinEditorSlot slot)
    {
        string? key = slot.Id switch
        {
            "home.launch" => "skinEditLaunch", "home.repository" => "skinEditRepository",
            "home.title" => "skinEditRepoTitle", "home.profile" => "skinEditProfile",
            "home.continue" => "continueSavePickSlot", "home.menu" => "skinEditMenu",
            "home.widgets" => "skinEditCards",
            "database.navigation" or "workshop.navigation" => "skinEditNavigation",
            "database.heading" or "database.title" or "settings.heading" => "skinEditHeading",
            "database.search" or "workshop.search" or "settings.search" => "skinEditSearch",
            "database.refresh" or "workshop.refresh" => "skinEditRefresh",
            "database.content" => "skinEditList",
            "workshop.filters" => "skinEditFilters", "workshop.library" => "skinEditLibrary",
            "workshop.actions" => "skinEditActions", "settings.language" => "skinEditLanguage",
            "settings.scale" => "skinEditScale", "settings.mode" => "skinEditMode",
            "settings.windowStyle" => "skinEditStyle", "settings.motion" => "skinEditMotion",
            "settings.sounds" => "skinSounds", "settings.background" => "skinTheme",
            _ when slot.Id.StartsWith("settings.", StringComparison.Ordinal) =>
                LauncherAppearanceSettings.SettingsRailPageOrder.FirstOrDefault(id =>
                    string.Equals(id, slot.Id[9..], StringComparison.OrdinalIgnoreCase)),
            _ => null
        };
        if (key != null) return _text.Get(key);
        return AutomationProperties.GetName(slot.Element) is { Length: > 0 and <= 64 } label ? label : slot.Id;
    }

    private void RenderSkinEditor()
    {
        if (_skinEditorOverlay is not { } overlay || _skinEditorPage is not { } page) return;
        var colors = GetShellPalette();
        var surface = colors.Surface;
        surface.A = 255;
        overlay.Toolbar.Background = new SolidColorBrush(surface);
        overlay.Toolbar.BorderBrush = new SolidColorBrush(colors.Line);
        overlay.Toolbar.BorderThickness = new Thickness(1);
        overlay.Hint.Foreground = new SolidColorBrush(colors.Muted);
        var selected = SelectedSkinSlot() ?? page.Visible.FirstOrDefault();
        _skinEditorSelection = selected?.Id;
        overlay.Updating = true;
        try
        {
            overlay.Picker.ItemsSource = page.Visible.Select(SkinEditorSlotLabel).ToArray();
            overlay.Picker.SelectedIndex = selected is null ? -1 : page.Visible.IndexOf(selected);
            overlay.Picker.IsEnabled = selected is not null;
            foreach (var button in overlay.SlotCommands) button.IsEnabled = selected is not null;
        }
        finally { overlay.Updating = false; }
        PaintSkinEditor();
    }

    private SkinEditorSlot? SelectedSkinSlot() =>
        _skinEditorPage?.Visible.FirstOrDefault(slot => slot.Id == _skinEditorSelection);

    private void PaintSkinEditor(SkinEditorPlacement? preview = null)
    {
        if (_skinEditorOverlay is not { } overlay || _skinEditorPage is not { } page) return;
        var canvas = overlay.Canvas;
        var selected = SelectedSkinSlot();
        if (preview is null)
        {
            overlay.Undo.IsEnabled = _skinEditorDraft?.CanUndo == true;
            overlay.Redo.IsEnabled = _skinEditorDraft?.CanRedo == true;
        }
        var hint = selected is null ? _text.Get("skinEditEmpty") :
            $"{selected.Current.Width / selected.Source.Width:P0}   {_text.Get("skinEditHint")}";
        if (overlay.Hint.Text != hint) overlay.Hint.Text = hint;
        int count = canvas.IsLoaded && page.Root.IsLoaded && page.Root.XamlRoot == canvas.XamlRoot && selected != null
            ? page.Visible.Count : 0;
        // Keep the same visual elements throughout a drag. Recreating borders,
        // fonts and the grip for every pointer sample causes layout churn.
        if (preview is null)
        {
            while (overlay.Outlines.Count < count)
            {
                var outline = new Border { IsHitTestVisible = false };
                LauncherCornerStyle.Apply(outline, Border.CornerRadiusProperty, new CornerRadius(4));
                overlay.Outlines.Add(outline);
                canvas.Children.Add(outline);
            }
            for (int i = count; i < overlay.Outlines.Count; i++)
                overlay.Outlines[i].Visibility = Visibility.Collapsed;
        }
        overlay.Handle = default;
        overlay.VerticalGuide.Visibility = overlay.HorizontalGuide.Visibility = Visibility.Collapsed;
        if (count == 0 || selected is null || overlay.Outlines.Count < count)
        {
            overlay.Grip.Visibility = Visibility.Collapsed;
            return;
        }
        var transform = page.Root.TransformToVisual(canvas);
        static void Place(Border child, double x, double y, double width, double height)
        {
            child.Width = width;
            child.Height = height;
            Canvas.SetLeft(child, x);
            Canvas.SetTop(child, y);
            child.Visibility = Visibility.Visible;
        }
        for (int i = 0; i < count; i++)
        {
            var slot = page.Visible[i];
            bool active = slot == selected;
            if (!active && preview is not null) continue;
            var frame = slot.Current;
            var rect = transform.TransformBounds(new Rect(frame.X, frame.Y, frame.Width, frame.Height));
            var outline = overlay.Outlines[i];
            if (preview is null)
            {
                outline.BorderBrush = (Brush)Root.Resources[active ? "FocusBrush" : "MutedBrush"];
                outline.BorderThickness = new Thickness(active ? 2 : 1);
                outline.Opacity = active ? 1 : .65;
            }
            Place(outline, rect.Left, rect.Top, rect.Width, rect.Height);
            if (!active) continue;
            double size = Math.Min(32, Math.Min(rect.Width, rect.Height));
            overlay.Handle = new SkinFrame(rect.Right - size, rect.Bottom - size, size, size);
            Place(overlay.Grip, rect.Right - size, rect.Bottom - size, size, size);
        }
        if (preview?.VerticalGuide is { } x)
        {
            var from = transform.TransformPoint(new Point(x, selected.Area.Y));
            var end = transform.TransformPoint(new Point(x, selected.Area.Bottom));
            Place(overlay.VerticalGuide, from.X, from.Y, 1, Math.Max(0, end.Y - from.Y));
        }
        if (preview?.HorizontalGuide is { } y)
        {
            var from = transform.TransformPoint(new Point(selected.Area.X, y));
            var end = transform.TransformPoint(new Point(selected.Area.Right, y));
            Place(overlay.HorizontalGuide, from.X, from.Y, Math.Max(0, end.X - from.X), 1);
        }
    }
}
