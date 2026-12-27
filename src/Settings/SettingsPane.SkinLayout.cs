using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    // This is the body owned by the current settings/workshop page. The caller cannot
    // enumerate arbitrary named elements, dialogs, account fields or privileged actions.
    internal Grid SkinPageRoot => SettingsPages;

    internal void CollectSkinLayoutSlots(Dictionary<string, SkinLayoutSlot> slots, bool workshop)
    {
        if (!_isOpen) return;
        if (workshop)
        {
            if (!InWorkshop) return;
            slots.Add("workshop.navigation", new(LauncherGroup, LauncherGroup));
            slots.Add("workshop.title", new(PaneHeading, PaneHeading, false));
            if (WorkshopControl.Visibility == Visibility.Visible) WorkshopControl.CollectSkinLayoutSlots(slots);
            return;
        }

        if (IsSettingsOverview)
        {
            slots.Add("settings.search", new(NavSearchHost, NavSearchBox));
            foreach (var entry in _overviewEntries)
            {
                string id = "settings." + ((string)entry.Button.Tag).ToLowerInvariant();
                slots.Add(id, new(entry.Button, entry.Button, true, entry.Title));
            }
            return;
        }

        slots.Add("settings.heading", new(CategoryHeading, CategoryHeading));
        if (_selectedIndex < 0 || _selectedIndex >= _categories.Length) return;
        var selected = _categories[_selectedIndex];
        if (selected == GeneralButton)
        {
            slots.Add("settings.language", new(LanguageCard, LanguageCard));
            slots.Add("settings.scale", new(ScaleCard, ScaleCard));
        }
        else if (selected == PersonalizationButton)
        {
            slots.Add("settings.mode", new(ThemeCard, ThemeCard));
            slots.Add("settings.windowStyle", new(WindowStyleCard, WindowStyleCard));
            slots.Add("settings.motion", new(AnimationSummaryButton, AnimationSummaryButton));
            slots.Add("settings.sounds", new(ThemeKeySoundCard, ThemeKeySoundCard));
            slots.Add("settings.background", new(BackgroundSummaryButton, BackgroundSummaryButton));
        }
    }

    internal void OrderSkinOverview(IReadOnlyDictionary<FrameworkElement, int> order, SkinLayoutScope scope)
    {
        if (!IsSettingsOverview || !_overviewEntries.Any(entry => order.ContainsKey(entry.Button))) return;
        var original = _overviewEntries.ToArray();
        void Apply(OverviewEntry[] entries)
        {
            // Keyboard navigation and responsive row assignment must follow this exact sequence.
            _overviewEntries.Clear();
            _overviewEntries.AddRange(entries);
            if (_showingOverview) LayoutOverviewTiles();
        }
        scope.OnReset(() => Apply(original));
        Apply(SkinLayoutBounds.Order(original, entry => order.TryGetValue(entry.Button, out int value) ? value : null));
    }
}

public sealed partial class WorkshopPane
{
    internal void CollectSkinLayoutSlots(Dictionary<string, SkinLayoutSlot> slots)
    {
        slots.Add("workshop.search", new(SearchBox, SearchBox));
        slots.Add("workshop.refresh", new(RefreshButton, RefreshButton));
        slots.Add("workshop.library", new(LibraryButton, LibraryButton));
        slots.Add("workshop.filters", new(KindButtons, KindButtons));
        slots.Add("workshop.actions", new(HeaderActions, HeaderActions));
    }
}
