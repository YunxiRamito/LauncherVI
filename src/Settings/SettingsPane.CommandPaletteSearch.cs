using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    internal DataTemplate PaletteResultTemplate => SettingResults.ItemTemplate;

    internal IReadOnlyList<SettingSearchResult> PaletteSettings()
    {
        FlushPendingAppearance();
        if (!Equals(_categoryTextSource, _text)) SetCategoryText();
        return BuildSettingIndex();
    }

    internal void OpenPaletteSetting(SettingSearchResult result)
    {
        if (IsOpenAndActive) OpenSettingResult(result);
    }

    internal IReadOnlyList<WorkshopItem> PaletteWorkshopItems => WorkshopControl.PaletteItems;

    internal void OpenPaletteWorkshopQuery(string query)
    {
        int category = Array.IndexOf(_categories, WorkshopButton);
        // Queue the text after the tab transition has reset the old filters.
        OpenCategoryPage(category, workshopKind: "all",
            search: new(category, "", "", "", () => WorkshopControl.ApplyPaletteQuery(query)));
    }
}

public sealed partial class WorkshopPane
{
    // Do not load remote content, touch the file system or change filters on Ctrl+K.
    internal IReadOnlyList<WorkshopItem> PaletteItems => _items.Count > 0 ? _items : _modUpdateCatalog ?? [];

    internal void ApplyPaletteQuery(string query)
    {
        if (!IsWorkshopPageActive) return;
        SearchBox.Text = query;
        SearchBox.SelectAll();
        SearchBox.Focus(FocusState.Keyboard);
    }
}
