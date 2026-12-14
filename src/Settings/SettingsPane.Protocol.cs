using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    internal bool IsOpenAndActive => _isOpen && !_isClosing;

    internal event Action<string?>? WorkshopRepositoryPickerRequested;

    internal void SelectNotificationsCategory() => OpenProtocolCategory(NotificationsButton);
    internal void SelectGeneralCategory() => OpenProtocolCategory(GeneralButton);
    internal void SelectAccountCategory() => OpenProtocolCategory(AccountButton);
    internal void SelectPersonalizationCategory() => OpenProtocolCategory(PersonalizationButton);
    internal void SelectWidgetsCategory() => OpenProtocolCategory(WidgetsButton);
    internal void SelectConnectionCategory() => OpenProtocolCategory(ConnectionButton);
    internal void SelectGameDirectoryCategory() => OpenProtocolCategory(GameDirectoryButton);
    internal void SelectLaunchParamsCategory() => OpenProtocolCategory(LaunchParamsButton);
    internal void SelectSavesCategory() => OpenProtocolCategory(SavesButton);
    internal void SelectRepositoryCategory() => OpenProtocolCategory(RepositoryButton);
    internal void SelectPrecompileCategory() => OpenProtocolCategory(PrecompileButton);
    internal void SelectModsCategory() => OpenProtocolCategory(ModsButton);
    internal void SelectUpdatesCategory() => OpenProtocolCategory(UpdatesButton);
    internal void SelectWorkshopCategory() => OpenProtocolCategory(WorkshopButton);
    internal void SelectPluginsCategory() => OpenProtocolCategory(PluginsButton);
    internal void SelectAiIntegrationCategory() => OpenProtocolCategory(AiIntegrationButton);
    internal void SelectAboutCategory() => OpenProtocolCategory(AboutButton);

    internal Task<string> RequestRepositoryUninstallAsync(string repoId) =>
        RepositoryManageControl.RequestUninstallByRepoAsync(repoId);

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

    internal void NotifyAccountStateChanged() => AiIntegrationControl.NotifyAccountStateChanged();

    private void OpenProtocolCategory(Button categoryButton)
    {
        int index = Array.IndexOf(_categories, categoryButton);
        if (index < 0)
            return;
        SelectCategory(index);
        OpenCategoryPage(index);
    }
}
