using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    // Keep the real ScrollViewer detached, as on the first pass before Loaded.
    internal async Task CheckFirstOverviewLayoutAsync(Window window)
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
            Program.Record("PASS " + name);
        }

        _isOpen = true;
        SetOverviewMode(true);
        CategoryScroll.Visibility = Visibility.Visible;
        var original = OverviewTiles.Children.ToArray();
        var slots = new Dictionary<string, SkinLayoutSlot>();
        CollectSkinLayoutSlots(slots, workshop: false);
        var categories = _overviewEntries.Select(entry => slots[entry.Slot]).ToArray();
        Check(categories.Length == 14 && categories.All(slot => slot.SourcePanel == OverviewTiles &&
            slot.VisibilityOwner == CategoryScroll), "only native overview categories supply their owner");
        Check(slots["settings.search"].SourcePanel is null, "search has no fallback owner");
        var target = new Grid();
        var node = new SkinLayoutNode("slot", "settings.general") { Width = 190 };
        var general = slots[node.Id];
        if (general.Element.Parent is null)
        {
            using var legacy = new SkinLayoutScope();
            Check(legacy.Move(general with { SourcePanel = null }, target, node) is null,
                "first layout skips a detached category without a supplied source");
        }
        for (int pass = 0; pass < 2; ++pass)
        {
            using var layout = new SkinLayoutScope();
            var holders = categories.Select(slot => layout.Move(slot, target, node) ??
                throw new InvalidOperationException("Category was skipped on first layout")).ToArray();
            Check(holders.SelectMany(holder => holder.Children).SequenceEqual(original),
                "all original controls adopted in order");
            Check(holders.All(holder => holder.Visibility == Visibility.Visible), "overview initially visible");
            _settingIndex = [];
            ShowSettingResults("language");
            Check(holders.All(holder => holder.Visibility == Visibility.Collapsed), "search hides adopted categories");
            ShowSettingResults("");
            Check(holders.All(holder => holder.Visibility == Visibility.Visible), "clearing search restores categories");
            SkinLayoutScope.NativeWidth(general.Element, 180 + pass);
            using var repeated = new SkinLayoutScope();
            Check(repeated.Move(general, target, node) is null, "a second layout cannot adopt the same control");
            layout.Dispose();
            Check(OverviewTiles.Children.SequenceEqual(original) && general.Element.Width == 180 + pass,
                "restore order and last native size");
            CategoryScroll.Visibility = Visibility.Collapsed;
            Check(holders.All(holder => holder.Visibility == Visibility.Visible && holder.Children.Count == 0),
                "disposed layout detached visibility handlers");
            CategoryScroll.Visibility = Visibility.Visible;
        }

        using var stale = new SkinLayoutScope();
        var unrelated = new Grid();
        Check(stale.Move(general with { SourcePanel = unrelated }, target, node) is null &&
            OverviewTiles.Children.SequenceEqual(original), "stale ownership cannot move a category");
        _isOpen = false;

        // Once WinUI has connected a live parent, stale slots cannot adopt its children either.
        var button = new Button();
        var live = new Grid { Children = { button } };
        window.Content = new Grid { Children = { live, target } };
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-30000, -30000, 720, 480));
        window.AppWindow.Show(false);
        await AiChatDrawerPane.Until(() => button.IsLoaded && button.Parent == live, "native parent connected");
        var slot = new SkinLayoutSlot(button, button, SourcePanel: unrelated);
        Check(stale.Move(slot, target, node) is null && live.Children.Contains(button),
            "a live parent must agree with an explicitly supplied source");
        using var mounted = new SkinLayoutScope();
        var host = mounted.Move(slot with { SourcePanel = live }, target, node)
            ?? throw new InvalidOperationException("Connected slot was not adopted");
        target.Children.Add(host);
        await AiChatDrawerPane.Until(() => button.Parent == host, "slot connected to new layout");
        Check(stale.Move(slot with { SourcePanel = null }, target, node) is null && host.Children.Contains(button),
            "another layout cannot steal an adopted child even without a supplied source");
        mounted.Dispose();
        Check(live.Children.Contains(button) && host.Children.Count == 0, "connected slot restored");
    }
}
