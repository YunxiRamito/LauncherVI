using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private bool _modsRefreshedThisDispatch;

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
    internal void PrepareLaunchProfilePage(string pageId) => LaunchParamsControl.PrepareProfilePage(pageId);

    internal event Action<string> QuickSettingsRequested
    {
        add => LaunchParamsControl.QuickSettingsRequested += value;
        remove => LaunchParamsControl.QuickSettingsRequested -= value;
    }
    internal void SelectSavesCategory() => OpenProtocolCategory(SavesButton);
    internal void SelectRepositoryCategory() => OpenProtocolCategory(RepositoryButton);
    internal void SelectPrecompileCategory() => OpenProtocolCategory(PrecompileButton);
    internal void SelectModsCategory() => OpenProtocolCategory(ModsButton);
    internal void SelectUpdatesCategory() => OpenProtocolCategory(UpdatesButton);
    internal void SelectWorkshopCategory() => OpenProtocolCategory(WorkshopButton);

    internal void OpenPresetWorkshop(bool publish)
    {
        OpenWorkshopCategoryFiltered("preset");
        if (publish) _ = WorkshopControl.OpenPresetPublishAsync();
    }

    internal void SelectPluginsCategory() => OpenProtocolCategory(PluginsButton);
    internal void SelectAiIntegrationCategory() => OpenProtocolCategory(AiIntegrationButton);
    internal void SelectAboutCategory() => OpenProtocolCategory(AboutButton);

    internal Task<string> RequestRepositoryUninstallAsync(string repoId) =>
        RepositoryManageControl.RequestUninstallByRepoAsync(repoId);

    private string? _requestedWorkshopKind;

    internal void OpenWorkshopCategoryFiltered(string kind)
    {
        // Select the requested subset on the first pass. Building every item
        // just before filtering would cancel a screenful of preview requests.
        if (IsOpenAndActive && _selectedIndex != Array.IndexOf(_categories, WorkshopButton))
        {
            _requestedWorkshopKind = kind;
            try { SelectWorkshopCategory(); }
            finally { _requestedWorkshopKind = null; }
        }
        else WorkshopControl.SetKindFilter(kind);
    }

    internal Task FocusWorkshopItemAsync(string kind, string id)
    {
        SelectWorkshopCategory();
        return WorkshopControl.FocusItemAsync(kind, id);
    }

    internal void RefreshWorkshopState() => WorkshopControl.OnOpened();

    internal event Action<int> ModUpdateCountChanged
    {
        add => WorkshopControl.ModUpdateCountChanged += value;
        remove => WorkshopControl.ModUpdateCountChanged -= value;
    }

    internal async Task CheckModUpdatesAsync(CancellationToken cancellation)
    {
        _workshopChecks++;
        SetUpdateCheckActivity();
        RefreshUpdateFilters();
        try { await WorkshopControl.CheckModUpdatesAsync(cancellation); }
        finally
        {
            _workshopChecks--;
            SetUpdateCheckActivity();
            RefreshUpdateFilters();
        }
    }
    internal Task ShowModUpdatesAsync(XamlRoot root) => WorkshopControl.ShowModUpdatesAsync(root);

    internal void NotifyAccountStateChanged() => AiIntegrationControl.NotifyAccountStateChanged();

    private void OpenProtocolCategory(Button categoryButton)
    {
        int index = Array.IndexOf(_categories, categoryButton);
        if (!IsOpenAndActive || index < 0)
            return;
        if (_selectedIndex == index)
        {
            if (categoryButton == SavesButton)
                RepositorySettingsControl.ShowSection(true, _reduceMotion);
            else if (categoryButton == ModsButton)
                RefreshModsCategory();
            return;
        }
        SelectCategory(index);
        OpenCategoryPage(index);
    }

    private void RefreshModsCategory()
    {
        // A protocol open of a closed drawer selects the category during Open and
        // again immediately afterward. Coalesce both before scheduling the background inventory.
        if (_modsRefreshedThisDispatch)
            return;
        _modsRefreshedThisDispatch = DispatcherQueue.TryEnqueue(() => _modsRefreshedThisDispatch = false);
        ModsControl.OnOpened();
    }
}
