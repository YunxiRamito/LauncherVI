using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    internal bool IsOpenAndActive => _isOpen && !_isClosing;

    internal event Action<string?>? WorkshopRepositoryPickerRequested;

    internal void SelectAccountCategory() => OpenProtocolCategory(AccountButton);
    internal void SelectRepositoryCategory() => OpenProtocolCategory(RepositoryButton);
    internal void SelectPersonalizationCategory() => OpenProtocolCategory(PersonalizationButton);
    internal void SelectPluginsCategory() => OpenProtocolCategory(PluginsButton);
    internal void SelectModsCategory() => OpenProtocolCategory(ModsButton);
    internal void SelectWorkshopCategory() => OpenProtocolCategory(WorkshopButton);

    internal void OpenWorkshopCategoryFiltered(string kind)
    {
        SelectWorkshopCategory();
        WorkshopControl.SetKindFilter(kind);
    }

    internal Task FocusWorkshopItemAsync(string kind, string id)
    {
        SelectWorkshopCategory();
        return WorkshopControl.FocusItemAsync(kind, id);
    }

    internal void RefreshWorkshopState() => WorkshopControl.OnOpened();

    internal void SelectGameDirectoryCategory() => OpenProtocolCategory(GameDirectoryButton);

    private void OpenProtocolCategory(Button categoryButton)
    {
        int index = Array.IndexOf(_categories, categoryButton);
        if (index < 0)
            return;
        SelectCategory(index);
        OpenCategoryPage(index);
    }
}
