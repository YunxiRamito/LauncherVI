namespace LauncherVI;

public sealed partial class SettingsPane
{
    internal Task OpenWorkshopModPickerAsync(string modId)
    {
        SelectWorkshopCategory();
        int page = _pageTransitionGeneration;
        return WorkshopControl.OpenModPickerAsync(modId, () =>
            IsOpenAndActive && page == _pageTransitionGeneration &&
            _selectedIndex == Array.IndexOf(_categories, WorkshopButton));
    }
}
