using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    internal static async Task CheckTitleTasksAsync(Window window)
    {
        var text = new LauncherText(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), "zh-CN");
        var accent = new SolidColorBrush(Microsoft.UI.Colors.Gold);
        var button = new Button { Width = 48, Height = 48, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top };
        var tasks = new LauncherTitleUpdates(button, accent, true);
        tasks.ApplyAppearance(LauncherPalette.Create(new Windows.UI.ViewManagement.UISettings(), false, false), false, true);
        button.Click += (_, _) => tasks.Show(button);
        int opened = 0;
        tasks.ConsoleRequested += () => opened++;
        var host = new Grid { Children = { button } };
        window.Content = host;
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 980, 720));
        window.AppWindow.Show(false);
        var children = ((Grid)button.Content).Children;
        var more = children.OfType<FontIcon>().Single(icon => icon.RenderTransform is RotateTransform { Angle: 90 });
        var download = children.OfType<FontIcon>().Single(icon => icon != more);
        var dot = children.OfType<Ellipse>().Single();
        var ring = children.OfType<ProgressRing>().Single();
        bool Visible(UIElement control) => control.Visibility == Visibility.Visible;
        void Activity(params UpdateTaskSnapshot[] items) => tasks.RefreshActivity(text, items, new Dictionary<string, bool>(), 0);
        tasks.Refresh(text, null, 0, 0);
        await Until(() => button.IsLoaded && Visible(more) && !Visible(download) && !Visible(dot) && !Visible(ring),
            "idle title command shows vertical ellipsis");
        var pageInk = new SolidColorBrush(Microsoft.UI.Colors.Navy);
        var posterInk = new SolidColorBrush(Microsoft.UI.Colors.Ivory);
        button.Foreground = pageInk;
        using (var poster = new SkinLayoutScope())
        {
            poster.Set(button, Control.ForegroundProperty, posterInk);
            await Until(() => more.Foreground == posterInk, "idle task command inherits poster foreground");
            tasks.Refresh(text, null, 1, 0);
            await Until(() => !Visible(more) && Visible(download) && Visible(dot) && dot.Fill == accent && !Visible(ring),
                "pending update shows download and accent dot");
            await Until(() => download.Foreground == posterInk, "pending task command inherits poster foreground");
        }
        await Until(() => download.Foreground == pageInk && dot.Fill == accent,
            "leaving poster restores the page foreground without changing the activity dot");
        var item = new UpdateTaskSnapshot("test", "repo", "Fixture", "", 42, 42, 100, 0, "", true, false, false,
            true, DateTime.UtcNow, true, false, false, "fixture", null);
        Activity(item, item with { Id = "queued", Percent = 0, IsQueued = true });
        await Until(() => !Visible(more) && !Visible(download) && !Visible(dot) && Visible(ring) && ring.IsActive &&
            !ring.IsIndeterminate && ring.Value == 42 && AutomationProperties.GetName(button).Contains("42%"),
            "live progress overrides update and excludes queued tasks");
        Activity(item with { Percent = 0, BytesReceived = 0, TotalBytes = 0 });
        await Until(() => ring.IsIndeterminate && Visible(ring), "unknown size does not claim a percentage");
        Activity();
        await Until(() => Visible(dot) && !ring.IsActive, "finishing a transfer restores the update reminder");
        tasks.Refresh(text, null, 0, 0);
        Press(button);
        Button? ConsoleEntry() => VisualTreeHelper.GetOpenPopupsForXamlRoot(host.XamlRoot)
            .Where(p => p.IsOpen).SelectMany(p => VisualDescendants<Button>(p.Child))
            .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "ConsoleButton");
        await Until(() => tasks.IsActivityFlyoutOpen && ConsoleEntry()?.ActualWidth > 0, "log action available in task center");
        var view = VisualTreeHelper.GetOpenPopupsForXamlRoot(host.XamlRoot).Where(p => p.IsOpen)
            .SelectMany(p => VisualDescendants<TaskCenterView>(p.Child)).Single();
        await view.CheckTrayAsync(tasks, text);
        tasks.Refresh(text, null, 0, 1);
        await Until(() => !view.TrayVisible && VisualDescendants<Button>(view)
            .Any(b => Visible(b) && AutomationProperties.GetAutomationId(b) == "ModUpdateChip"),
            "pending Mod replaces the empty artwork");
        tasks.Refresh(text, null, 0, 0);
        bool pauseRequested = false, cancelRequested = false;
        tasks.PauseTaskRequested += (id, pause) => pauseRequested = id == item.Id && pause;
        tasks.CancelTaskRequested += id => cancelRequested = id == item.Id;
        var queue = Enumerable.Range(1, 12).Select(i => item with { Id = $"queue{i}", IsQueued = true }).Prepend(item).ToArray();
        tasks.RefreshActivity(text, queue, new Dictionary<string, bool> { [item.Id] = false }, 5);
        await Until(() => !view.TrayVisible && view.LimitText == "5 MiB/s" && view.QueueExtent > 0 &&
            view.FooterFits,
            "a long queue scrolls independently of the footer");
        Button Command(string id) => VisualDescendants<Button>(view).Single(b => AutomationProperties.GetAutomationId(b) == id);
        Press(Command("TaskPause_test"));
        Press(Command("TaskCancel_test"));
        await Until(() => pauseRequested && cancelRequested, "icon commands route to the active transfer");
        tasks.RefreshActivity(text, [item], new Dictionary<string, bool> { [item.Id] = true }, 0);
        await Until(() => AutomationProperties.GetName(Command("TaskPause_test")).Contains(text.Get("taskCenterResume")),
            "paused transfer exposes the localized resume command");
        Activity();
        await Until(() => view.TrayVisible && view.QueueExtent == 0, "empty tray returns after queue removal");
        Press(ConsoleEntry()!);
        await Until(() => opened == 1 && !tasks.IsActivityFlyoutOpen && Visible(more), "log action dismisses the flyout once");
        var console = new LauncherConsolePane();
        console.AttachServices(Program.Runtime.Jobs, () => @"D:\FixtureGame");
        console.ApplyLocalization(text);
        host.Children.Add(console);
        await console.CheckLogReadingAsync(button);
    }
}

public sealed partial class LauncherConsolePane
{
    private async Task CheckFooterAsync()
    {
        double Center(FrameworkElement item) => item.TransformToVisual(LogFooter).TransformPoint(default).Y + item.ActualHeight / 2;
        bool Fits(FrameworkElement item)
        {
            var origin = item.TransformToVisual(LogFooter).TransformPoint(default);
            return item.ActualWidth > 0 && origin.X >= -1 && origin.X + item.ActualWidth <= LogFooter.ActualWidth + 1 &&
                origin.Y + item.ActualHeight <= LogFooter.ActualHeight + 1;
        }
        FrameworkElement[] controls = [LevelPicker, LevelLabel, ClearButton, ExportButton, CopyButton, CancelAllButton];
        foreach (var language in new[] { "en", "ja", "zh-Hant", "zh-CN" })
        {
            ApplyLocalization(new LauncherText(System.Globalization.CultureInfo.GetCultureInfo(language), language));
            if (ShareStatus.Text == "consoleShareHint" || string.IsNullOrWhiteSpace(ShareStatus.Text))
                throw new InvalidOperationException($"Missing {language} log sharing hint");
            CancelAllButton.Visibility = Visibility.Visible;
            LogFooter.Width = 610;
            UpdateLayout();
            await AiChatDrawerPane.Until(() => controls.All(item => Fits(item) && Math.Abs(Center(item) - Center(LevelPicker)) < 1.1) &&
                LevelPicker.CornerRadius.TopLeft > 0 && LevelPicker.CornerRadius.TopLeft == CopyButton.CornerRadius.TopLeft,
                $"{language} rounded filter and log commands share a center line");
            LogFooter.Width = 260;
            UpdateLayout();
            await AiChatDrawerPane.Until(() => controls.All(Fits) && Center(CancelAllButton) > Center(LevelPicker) + 30,
                $"{language} narrow log footer wraps without clipping");
        }
        LogFooter.ClearValue(WidthProperty);
        UpdateCancelState();
        LauncherCornerStyle.Sweep(LogFooter, false);
        await AiChatDrawerPane.Until(() => LevelPicker.CornerRadius.TopLeft == 0, "square log filter preference");
        LauncherCornerStyle.Sweep(LogFooter, true);
        await AiChatDrawerPane.Until(() => LevelPicker.CornerRadius.TopLeft > 0, "rounded log filter restored");
        LevelPicker.IsDropDownOpen = true;
        await AiChatDrawerPane.Until(() => LevelPicker.IsDropDownOpen && LevelAll.IsLoaded &&
            VisualTreeHelper.GetChild(LevelPicker, 0) is FrameworkElement root &&
            root.FindName("PopupBorder") is Border { ActualHeight: > 0 } border &&
            border.CornerRadius.TopLeft == LevelPicker.CornerRadius.TopLeft, "log menu matches the filter corners");
        LevelPicker.IsDropDownOpen = false;
    }

    internal async Task CheckLogReadingAsync(Button button)
    {
        Open(button, reduceMotion: true);
        await AiChatDrawerPane.Until(() => _loaded && OutputScroller.ViewportHeight > 0, "log surface ready");
        // Freeze the fixture, not the pane's lifetime: StopPump also cancels the active read.
        _pumpTimer?.Stop();
        await AiChatDrawerPane.Until(() => !_pumping, "pending log read finished");
        await CheckFooterAsync();
        _previousLines.Clear();
        _currentLines.Clear();
        _currentLines.AddRange(Enumerable.Range(0, 150).Select(i => $"[info] {i}"));
        _currentLines.AddRange(["[warn] fixture", "[crash:fixture] sample"]);
        RebuildBlocks();
        bool AtTail() => OutputScroller.ScrollableHeight > 0 &&
            OutputScroller.ScrollableHeight - OutputScroller.VerticalOffset <= 1;
        await AiChatDrawerPane.Until(() => AtTail() && CurrentBody.Children.Count == 152, "all levels follow the latest line");
        OutputScroller.ChangeView(null, 120, null, true);
        await AiChatDrawerPane.Until(() => !_followTail && !AtTail(), "reading history pauses following");
        double offset = OutputScroller.VerticalOffset;
        void AppendRows()
        {
            for (int i = 0; i < 10; i++)
            {
                string line = $"[info] append {_currentLines.Count}";
                _currentLines.Add(line);
                CurrentBody.Children.Add(NewLine(line));
            }
            RefreshOutput();
            OutputScroller.UpdateLayout();
        }
        AppendRows();
        await Task.Delay(120);
        if (_followTail || Math.Abs(OutputScroller.VerticalOffset - offset) > 1)
            throw new InvalidOperationException("New lines moved the reader away from history.");
        OutputScroller.ChangeView(null, OutputScroller.ScrollableHeight, null, true);
        await AiChatDrawerPane.Until(() => AtTail() && _followTail, "returning to the bottom restores following");
        AppendRows();
        await AiChatDrawerPane.Until(AtTail, "new lines remain visible at the bottom");
        LevelPicker.SelectedIndex = 1;
        await AiChatDrawerPane.Until(() => CurrentBody.Children.Count == 2, "warnings include errors");
        LevelPicker.SelectedIndex = 2;
        await AiChatDrawerPane.Until(() => CurrentBody.Children.Count == 1, "errors exclude warnings");
        if (!CopyButton.IsEnabled || !ExportButton.IsEnabled || !BuildTranscript().Contains("[warn] fixture"))
            throw new InvalidOperationException("Share actions must include all cached levels, regardless of display filter.");
        LevelPicker.SelectedIndex = 0;
        await AiChatDrawerPane.Until(() => CurrentBody.Children.Count == 172, "all levels restore cached lines");
        AiChatDrawerPane.Press(ClearButton);
        await AiChatDrawerPane.Until(() => !CopyButton.IsEnabled && !ExportButton.IsEnabled &&
            BuildTranscript().Length == 0 && ShareStatus.Text == Text("consoleShareHint"), "clearing disables both share actions");
        Dismiss();
        await AiChatDrawerPane.Until(() => !IsOpen && Visibility == Visibility.Collapsed, "log pane dismissed");
    }
}

public sealed partial class TaskCenterView
{
    internal bool TrayVisible => EmptyState.Visibility == Visibility.Visible;
    internal string LimitText => LimitLabel.Text;
    internal double QueueExtent => TaskScroll.ScrollableHeight;
    internal bool FooterFits => Footer.TransformToVisual(this).TransformPoint(default).Y + Footer.ActualHeight <= ActualHeight + 1;

    internal async Task CheckTrayAsync(LauncherTitleUpdates tasks, LauncherText text)
    {
        await AiChatDrawerPane.Until(() => TrayVisible && Illustration.ActualHeight > 0 &&
            ConsoleAction.Foreground is SolidColorBrush brush && ReferenceEquals(brush, Sparkles.Stroke) &&
            LimitLabel.Text == text.Get("taskCenterUnlimited"), "empty tray, accent and compact speed label");
        foreach (var language in new[] { "en", "ja", "zh-Hant", "zh-CN" })
        {
            var strings = new LauncherText(System.Globalization.CultureInfo.GetCultureInfo(language), language);
            tasks.Refresh(strings, null, 0, 0);
            UpdateLayout();
            await AiChatDrawerPane.Until(() => EmptyLabel.Text == strings.Get("taskCenterEmpty") &&
                LimitAction.ActualWidth + UpdatesAction.ActualWidth <= Footer.ActualWidth - 16 &&
                TitleLabel.ActualWidth + ConsoleAction.ActualWidth <= ActualWidth &&
                AutomationProperties.GetName(LimitAction).Contains(strings.Get("taskCenterUnlimited")),
                $"{language} task header and footer fit and announce the limit");
        }
    }
}
