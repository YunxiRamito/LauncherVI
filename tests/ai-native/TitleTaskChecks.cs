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
        tasks.Refresh(text, null, 1, 0);
        await Until(() => !Visible(more) && Visible(download) && Visible(dot) && dot.Fill == accent && !Visible(ring),
            "pending update shows download and accent dot");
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
        Press(ConsoleEntry()!);
        await Until(() => opened == 1 && !tasks.IsActivityFlyoutOpen && Visible(more), "log action dismisses the flyout once");
        var console = new LauncherConsolePane();
        console.AttachServices(Program.Runtime.Jobs);
        console.ApplyLocalization(text);
        host.Children.Add(console);
        await console.CheckLogReadingAsync(button);
    }
}

public sealed partial class LauncherConsolePane
{
    internal async Task CheckLogReadingAsync(Button button)
    {
        Open(button, reduceMotion: true);
        await AiChatDrawerPane.Until(() => _loaded && OutputScroller.ViewportHeight > 0, "log surface ready");
        StopPump();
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
        LevelPicker.SelectedIndex = 0;
        await AiChatDrawerPane.Until(() => CurrentBody.Children.Count == 172, "all levels restore cached lines");
        Dismiss();
        await AiChatDrawerPane.Until(() => !IsOpen && Visibility == Visibility.Collapsed, "log pane dismissed");
    }
}
