using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace LauncherVI;

public sealed partial class MainWindow
{
    // Only keep a path through the top-level tabs. Each page owns its own nested navigation.
    private readonly List<ShellPage> _pagePath = [];

    private void RememberShellPage(ShellPage destination)
    {
        int previous = _pagePath.IndexOf(destination);
        if (previous >= 0)
            _pagePath.RemoveRange(previous, _pagePath.Count - previous);
        else
            _pagePath.Add(_visiblePage);
    }

    private void ReturnToPreviousPage()
    {
        ShellPage target = _pagePath.Count > 0 ? _pagePath[^1] : _basePage;
        if (target == _visiblePage) target = ShellPage.Home;
        _ = _modules.Core.RunAsync("NavigateTo", () => NavigateToAsync(target));
    }

    private bool ShellOwnsShortcut(bool presentingNotice = false)
    {
        if (_closed || (!presentingNotice && RequiredUpdateBlocking) ||
            _startupHomePending || _launchLoadingScreenOpen || _themePlaybackHidesCaption ||
            _customRepositoryDialogOpen || _closePromptOpen || _taskExitPromptOpen || _errorDialogOpen ||
            Root.XamlRoot is not { } root || PreferencesPane.HasOpenTransientPopup ||
            PreferencesPane.CapturingShortcut || ParamsFlyout.CapturingShortcut)
            return false;

        // Ignore tooltips, but never navigate through an open dialog, menu or combo box.
        return !VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p =>
            p.IsOpen && (p.IsLightDismissEnabled || p.Child is ContentDialog));
    }

    private void ShellShortcutKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!args.Handled && _wordmarkSkip is not null && !_closePromptOpen && !_taskExitPromptOpen &&
            args.Key is VirtualKey.Escape or VirtualKey.Tab)
        {
            args.Handled = true;
            if (args.Key == VirtualKey.Escape) SkipWordmark();
            return;
        }
        if (args.Handled || args.KeyStatus.WasKeyDown) return;
        if (!args.KeyStatus.IsMenuKeyDown && Down(VirtualKey.Control) && Down(VirtualKey.Shift))
        {
            if (args.Key == VirtualKey.F12 && CanRestoreNativeSkin && ShellOwnsShortcut())
            {
                args.Handled = true;
                RestoreNativeSkin();
                return;
            }
            if (args.Key == VirtualKey.E && !SkinEditorOpen && !TransientOverlayOpen && ShellOwnsShortcut()
                && ActiveSkinPack is not null)
            {
                args.Handled = true;
                EditCurrentSkin();
                return;
            }
        }
        if (SkinEditorOpen) return;
        if (args.Key == VirtualKey.Escape && !MainOverlayOpen && _visiblePage == ShellPage.Multiplayer && ShellOwnsShortcut())
        {
            if (!TryBackMultiplayer()) ReturnToPreviousPage();
            args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.Escape && !MainOverlayOpen && OnLaunchPage && ShellOwnsShortcut())
        {
            if (DatabaseSearch.FocusState != FocusState.Unfocused && DatabaseSearch.Text.Length > 0)
                DatabaseSearch.Text = string.Empty;
            else if (!TryBackDatabase()) return;
            args.Handled = true;
            return;
        }
        if (args.KeyStatus.IsMenuKeyDown)
        {
            if (args.Key == VirtualKey.Left && ShellOwnsShortcut())
                args.Handled = TryReturnInShell();
            return;
        }

        static bool Down(VirtualKey key) =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

        if (args.Key is not (VirtualKey.K or VirtualKey.J) || !Down(VirtualKey.Control) ||
            Down(VirtualKey.Shift) || TransientOverlayOpen || !ShellOwnsShortcut()) return;
        args.Handled = true;
        if (args.Key == VirtualKey.K) OpenCommandPalette();
        else OpenTaskCenter();
    }

    private void ShellBackPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (!args.Handled && !SkinEditorOpen && args.GetCurrentPoint(Root).Properties.PointerUpdateKind == PointerUpdateKind.XButton1Pressed &&
            ShellOwnsShortcut())
            args.Handled = TryReturnInShell();
    }

    private bool TryReturnInShell()
    {
        if (SavePickerPanel.IsOpen) SavePickerPanel.RequestBack();
        else if (RepositoryPicker.IsOpen) RepositoryPickerPanel.GoBack();
        else if (ParamsFlyout.IsOpen) ParamsFlyout.Dismiss();
        else if (AiChatDrawer.IsOpen) AiChatDrawer.Dismiss();
        else if (ConsolePane.IsOpen) ConsolePane.Dismiss();
        else if (PreferencesPane.IsOpenAndActive) PreferencesPane.HandleEscapeFromOutside();
        else if (!PreferencesPane.IsOpen && TryBackMultiplayer()) return true;
        else if (!PreferencesPane.IsOpen && OnLaunchPage && TryBackDatabase()) return true;
        else if (!PreferencesPane.IsOpen && _pagePath.Count != 0) ReturnToPreviousPage();
        else return false;
        return true;
    }
}
