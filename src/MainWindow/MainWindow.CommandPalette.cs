using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _commandPaletteOpen;

    private bool CanOpenPalette() =>
        !ShellInteractionBlocked && (!PreferencesPane.IsOpen || PreferencesPane.IsOpenAndActive)
        && !PreferencesPane.HasOpenTransientPopup && !HasOtherOpenContentDialog();

    private void OpenCommandPalette() =>
        _ = _modules.Core.RunAsync("OpenCommandPalette", OpenCommandPaletteAsync);

    private async Task OpenCommandPaletteAsync()
    {
        if (_commandPaletteOpen) return;
        try
        {
            if (Root.XamlRoot is not { } root || !CanOpenPalette()) return;
            Func<Task>? run;
            _commandPaletteOpen = true;
            try { run = await PickPaletteCommandAsync(root); }
            finally { _commandPaletteOpen = false; }

            // Release both dialog guards before navigation. A long-running update
            // check must not keep the palette locked after the user dismisses it.
            if (run is not null && !_closed && !_launchLoadingScreenOpen)
                await run();
        }
        catch (Exception error)
        {
            // Search text is deliberately not persisted or included in logs.
            LauncherLog.Write("ui", $"Command palette failed ({error.GetType().Name}).");
            if (!_closed)
                ShowLauncherNotice("commandPalette", _text.Get("commandPaletteTitle"), _text.Get("commandPaletteFailure"));
        }
    }

    private async Task<Func<Task>?> PickPaletteCommandAsync(XamlRoot root)
    {
        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var box = new TextBox { PlaceholderText = _text.Get("commandPaletteHint"), MaxLength = 128 };
        AutomationProperties.SetAutomationId(box, "CommandPaletteSearch");
        AutomationProperties.SetName(box, box.PlaceholderText);
        LauncherSearchTheme.Apply(box, new SolidColorBrush(theme.ControlAccent),
            new SolidColorBrush(theme.Line), _highContrast);
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = true,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = PreferencesPane.PaletteResultTemplate,
        };
        // The shared result template normally resolves these in SettingsPane.
        // A dialog has a separate resource scope under its own Popup.
        list.Resources["TextBrush"] = new SolidColorBrush(theme.Text);
        list.Resources["MutedBrush"] = new SolidColorBrush(theme.Muted);
        AutomationProperties.SetAutomationId(list, "CommandPaletteResults");
        AutomationProperties.SetName(list, _text.Get("commandPaletteTitle"));
        var content = new Grid
        {
            RowSpacing = 8,
            RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = new GridLength(1, GridUnitType.Star) } },
            Children = { box, list }
        };
        Grid.SetRow(list, 1);
        var dialog = LauncherDialog.Create(root, theme, _text.Get("commandPaletteTitle"), content,
            closeButtonText: _text.Get("close"), defaultButton: ContentDialogButton.None);
        AutomationProperties.SetAutomationId(dialog, "CommandPalette");
        // Reserve room for the title, dismiss button and the native dialog chrome.
        void Resize(XamlRoot sender, XamlRootChangedEventArgs? args) =>
            content.Height = Math.Clamp(sender.Size.Height - 202, 108, 428);

        var index = BuildCommandPaletteIndex();
        SettingSearchResult? workshopSearch = null;
        Func<Task>? selected = null;
        void UpdateResults()
        {
            string query = box.Text.Trim();
            var results = index.Find(query);
            workshopSearch = null;
            if (query.Length != 0)
            {
                // This explicit fallback is also available on a cold start with no catalog.
                workshopSearch = new(-1, "", _text.Get("commandPaletteWorkshop"), query, null);
                results = [.. results, workshopSearch];
            }
            list.ItemsSource = results;
            if (results.Count > 0) list.ScrollIntoView(results[0]);
        }

        void Choose(SettingSearchResult item)
        {
            if (selected is not null) return;
            if (ReferenceEquals(item, workshopSearch))
            {
                string query = item.Description;
                selected = () => NavigatePaletteAsync(ShellPage.Workshop,
                    () => PreferencesPane.OpenPaletteWorkshopQuery(query));
            }
            else selected = index.ActionFor(item);
            if (selected is not null) dialog.Hide();
        }

        list.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is SettingSearchResult item) Choose(item);
        };
        box.TextChanged += (_, _) => UpdateResults();
        box.KeyDown += (_, args) =>
        {
            if (args.Key is not (VirtualKey.Enter or VirtualKey.Down) || list.Items.Count == 0) return;
            args.Handled = true;
            if (args.Key == VirtualKey.Enter) Choose((SettingSearchResult)list.Items[0]);
            else
            {
                list.ScrollIntoView(list.Items[0]);
                list.UpdateLayout();
                (list.ContainerFromIndex(0) as Control ?? list).Focus(FocusState.Keyboard);
            }
        };
        list.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Up || list.ContainerFromIndex(0) is not ListViewItem first ||
                first.FocusState == FocusState.Unfocused) return;
            args.Handled = true;
            box.Focus(FocusState.Keyboard);
        };
        dialog.Opened += (_, _) =>
        {
            LauncherCornerStyle.Sweep(content);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (box.IsLoaded && !_closed) box.Focus(FocusState.Keyboard);
            });
        };
        Resize(root, null);
        root.Changed += Resize;
        try
        {
            UpdateResults();
            var shown = await LauncherDialog.TryShowSerializedAsync(dialog, canShow: CanOpenPalette);
            return shown is null ? null : selected;
        }
        finally
        {
            root.Changed -= Resize;
        }
    }
}
