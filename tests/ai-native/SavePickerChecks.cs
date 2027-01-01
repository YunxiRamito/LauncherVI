using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static LauncherVI.AiChatDrawerPane;

namespace LauncherVI;

public sealed partial class LauncherSavePickerPanel
{
    internal static async Task CheckAsync(Window window)
    {
        var repository = new LauncherRepositoryPickerPanel();
        var picker = new LauncherSavePickerPanel();
        var host = new Grid { Width = 620, Height = 400, Children = { repository, picker } };
        window.Content = host;
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 1140, 820));
        window.AppWindow.Show(false);
        await Until(() => host.IsLoaded && host.ActualWidth > 0, "picker host ready");
        picker.ShareAppearance(repository);
        var surface = new SolidColorBrush(Microsoft.UI.Colors.MidnightBlue);
        repository.SetReadingSurface(surface);
        repository.SetShellBackgroundEnabled(true);
        picker.SetDockAnchor(new LauncherPickerDock(70, 90, null));
        int selected = -1, managed = 0, back = 0, closed = 0;
        picker.SoundRequested += (_, sound) => { if (sound == "back") back++; };
        picker.Dismissed += (_, _) => closed++;
        picker.ManageRequested += () => managed++;
        var titles = new (string Text, string Title, double? Percent)[]
        {
            ("整装待发 (42.5%)", "整装待发", 42.5), ("【自动保存】任务名（99,8％）", "任务名", 99.8),
            ("0%", "", 0), ("完成 100%", "完成", 100), ("无效 101%", "无效 101%", null),
            ("章节 06", "章节 06", null), ("SARC0005 (6%)", "", 6), ("途中 50% 之后", "途中 50% 之后", null)
        };
        await Until(() => titles.All(t => new Engine.SaveSlot { Title = t.Text, HasHeaderTitle = true }.DisplayProgress() == (t.Title, t.Percent)) &&
            new Engine.SaveSlot { Title = "fallback 80%" }.DisplayProgress().Percent is null, "only valid header percentages become progress");
        void Fill(int count, int check) => picker.SetRows(Enumerable.Range(0, count).Reverse().Select(i =>
            new Entry($"HomeSaveSlot{i:D2}", i, i == 15 ? "自动保存" : $"存档 {i + 1:D2}", i is 1 or 15 ? "整装待发" : "", i == 1 ? 42.5 : null,
                "2026-12-31 19:03", i == check ? "Selected" : null, () => selected = picker.IsOpen ? -2 : i)), "Empty", "Manage");
        bool Checked(int index) => picker.Slots.Children[index] is Button { Content: SavePickerRow content } button &&
            content.FindName("Check") is Viewbox { Visibility: Visibility.Visible, Child: SymbolIcon { Symbol: Symbol.Accept } } &&
            AutomationProperties.GetItemStatus(button) == "Selected";
        Fill(16, 1);
        picker.Show(false);
        await Until(() => picker.Sheet.Opacity == 1 && picker.Scroller.ScrollableHeight > 0 &&
            picker.Manage.ActualHeight > 0 && picker.Sheet.ActualHeight <= 306 && picker.Sheet.Margin.Right == 70 &&
            picker.Sheet.Margin.Bottom == 90, "long save list scrolls inside the anchored sheet");
        await Until(() => ReferenceEquals(picker.Sheet.Background, surface) && picker.Sheet.BorderThickness.Left == 0 &&
            picker.Scrim.Background.Opacity == 0 && !VisualTreeHelper.GetOpenPopupsForXamlRoot(host.XamlRoot).Any(p => p.IsOpen),
            "save and repository share the surface without a popup");
        await Until(() => Checked(2) && Enumerable.Range(0, 16).Count(Checked) == 1 &&
            picker.Slots.Children[2] is Button { FocusState: not FocusState.Unfocused }, "only the current slot is checked and focused");
        SavePickerRow Row(int index) => (SavePickerRow)((Button)picker.Slots.Children[index]).Content;
        await Until(() => Row(0).FindName("Headline") is TextBlock { Text: "自动保存" } &&
            Row(0).FindName("NumberLabel") is TextBlock { Text: "整装待发" } &&
            Row(0).FindName("AutoGlyph") is FontIcon { Visibility: Visibility.Visible } &&
            Enumerable.Range(1, 15).All(i => Row(i).FindName("AutoGlyph") is FontIcon { Visibility: Visibility.Collapsed } &&
                AutomationProperties.GetAutomationId(picker.Slots.Children[i]) == $"HomeSaveSlot{i - 1:D2}"),
            "autosave alone gets the refresh icon and precedes manual saves in numeric order");
        await Until(() => Row(1).FindName("Headline") is TextBlock { Text: "存档 01" } &&
            Row(1).FindName("Progress") is StackPanel { Visibility: Visibility.Collapsed } &&
            Row(2).FindName("Headline") is TextBlock { Text: "整装待发" } &&
            Row(2).FindName("NumberLabel") is TextBlock { Text: "存档 02" } &&
            Row(2).FindName("Progress") is StackPanel progress && progress.Children[0] is ProgressRing { IsIndeterminate: false, Value: 42.5 },
            "mission first, number fallback and optional progress");
        bool Shown(string name) => picker.CloudIndicator.FindName(name) is UIElement { Opacity: 1 };
        bool cloud = false;
        picker.CloudRequested += () => picker.SetCloud(cloud = !cloud, false, "Cloud", "Hint");
        picker.SetCloudFeedback("old message");
        picker.SetCloud(false, true, "Cloud", "Hint", available: false);
        await Until(() => picker.CloudCommand.Visibility == Visibility.Collapsed &&
            picker.CloudFeedback.Visibility == Visibility.Collapsed && Grid.GetColumnSpan(picker.Manage) == 2,
            "local-only saves leave just the management action");
        picker.SetCloud(false, false, "Cloud", "Hint");
        await Until(() => picker.CloudCommand.Visibility == Visibility.Visible && Grid.GetColumnSpan(picker.Manage) == 1,
            "a supported port restores the cloud action");
        await Until(() => Shown("CloudOutline") && Shown("OffLabel") && !Shown("CloudFill"), "cloud starts outlined and off");
        Press(picker.CloudCommand);
        await Until(() => cloud && Shown("CloudFill") && Shown("OnLabel") && !Shown("OffLabel") && picker.IsOpen && selected == -1,
            "cloud activation settles on solid ON without selecting a save");
        Press(picker.CloudCommand);
        Press(picker.CloudCommand);
        Press(picker.CloudCommand);
        await Until(() => !cloud && Shown("CloudOutline") && Shown("OffLabel") && !Shown("OnLabel"), "cloud transition reverses cleanly");
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            picker.RequestedTheme = theme;
            var accent = new SolidColorBrush(theme == ElementTheme.Light ? Microsoft.UI.Colors.MidnightBlue : Microsoft.UI.Colors.Gold);
            var muted = new SolidColorBrush(theme == ElementTheme.Light ? Microsoft.UI.Colors.Gray : Microsoft.UI.Colors.Silver);
            picker.CloudIndicator.SetState(true, true, accent, muted);
            await Until(() => Shown("OnLabel") && picker.CloudIndicator.FindName("CloudFill") is Microsoft.UI.Xaml.Shapes.Path fill &&
                ReferenceEquals(fill.Fill, accent) && picker.CloudIndicator.FindName("CloudSweep") is UIElement { Opacity: 0 }, $"{theme} reduced motion ON");
            picker.CloudIndicator.SetState(false, true, accent, muted);
            await Until(() => Shown("OffLabel") && picker.CloudIndicator.FindName("OffLabel") is TextBlock off &&
                ReferenceEquals(off.Foreground, muted), $"{theme} muted OFF");
        }
        repository.ApplyCornerStyle(false);
        await Until(() => picker.Sheet.CornerRadius.TopLeft == 0, "window corner preference reaches both sheets");
        repository.ApplyCornerStyle(true);
        host.Width = 380;
        await Until(() => picker.Sheet.Width == 298 && picker.Sheet.Margin.Right == 70,
            "save sheet narrows before losing the button alignment");
        host.Width = 290;
        await Until(() => picker.Sheet.Width == 220 && picker.Sheet.Margin.Right == 58 &&
            picker.Sheet.CornerRadius.TopLeft > 0, "narrow dock keeps both insets");
        await Until(() => Math.Abs(picker.CloudCommand.ActualWidth - picker.Manage.ActualWidth) <= 1 &&
            Math.Abs(picker.CloudCommand.ActualHeight - picker.Manage.ActualHeight) <= 1 &&
            picker.CloudCommand.ActualWidth >= 90, "equal cloud and manage targets on a narrow sheet");
        picker.SetCloudFeedback("Offline");
        await Until(() => picker.CloudFeedback.ActualHeight > 0 && picker.CloudFeedback.Visibility == Visibility.Visible,
            "cloud action can give visible inline feedback");
        picker.SetCloudFeedback("");
        Fill(3, 2);
        await Until(() => Checked(2) && !Checked(1) && picker.Scroller.ScrollableHeight == 0,
            "asynchronous refresh replaces rows and checkmark");
        Press((Button)picker.Slots.Children[0]);
        await Until(() => !picker.IsOpen && selected == 0 && closed == 1 && back == 0, "slot activation runs once after collapse");
        Fill(0, -1);
        picker.Show(true);
        await Until(() => picker.Manage.FocusState != FocusState.Unfocused && picker.Slots.Children.Single() is TextBlock,
            "empty picker keeps the manager reachable with reduced motion");
        Press(picker.Manage);
        await Until(() => !picker.IsOpen && managed == 1 && selected == 0, "manage does not select a slot");
        Fill(2, 0);
        picker.Show(false);
        picker.RequestBack();
        picker.RequestBack();
        await Until(() => !picker.IsOpen && closed == 3 && back == 1 && managed == 1 && selected == 0,
            "interrupted opening closes once without applying a choice");
        repository.Shutdown();
    }
}
