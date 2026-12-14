using LauncherVI.Ai;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private AiOfficialMemeCatalog _composerMemeCatalog = AiOfficialMemeCatalog.Empty;
    private int _memeCatalogGeneration;

    private async Task RefreshComposerMemeCatalogAsync()
    {
        int generation = ++_memeCatalogGeneration;
        AiServiceMode mode = _settings.Mode;
        if (mode != AiServiceMode.Official)
        {
            _composerMemeCatalog = AiOfficialMemeCatalog.Empty;
            MemeButton.Visibility = Visibility.Collapsed;
            return;
        }
        AiOfficialMemeCatalog catalog = await LoadMemeCatalogAsync(mode, CancellationToken.None);
        if (generation != _memeCatalogGeneration || _settings.Mode != mode) return;
        _composerMemeCatalog = catalog;
        MemeButton.Visibility = catalog.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(MemeButton, T("aiOfficialMemesButton", "选择哦鲸鲸表情包"));
        ToolTipService.SetToolTip(MemeButton, T("aiOfficialMemesButton", "选择哦鲸鲸表情包"));
    }

    private async void MemeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isStreaming || _settings.Mode != AiServiceMode.Official) return;
        if (_composerMemeCatalog.Count == 0)
            await RefreshComposerMemeCatalogAsync();
        if (_composerMemeCatalog.Count == 0) return;
        var flyout = new MenuFlyout();
        foreach (var asset in _composerMemeCatalog.Assets.Take(AiOfficialMemeCatalog.MaxMemes))
        {
            var item = new MenuFlyoutItem { Text = $"{asset.Caption} · {asset.Tag} · {asset.License}" };
            item.Click += (_, _) =>
            {
                if (_settings.Mode != AiServiceMode.Official || !_composerMemeCatalog.TryGetAsset(_settings.Mode, asset.Id, out _)) return;
                string marker = "[meme:" + asset.Id + "]";
                InputBox.Text = string.IsNullOrWhiteSpace(InputBox.Text) ? marker : InputBox.Text.TrimEnd() + Environment.NewLine + marker;
                InputBox.Focus(FocusState.Programmatic);
            };
            flyout.Items.Add(item);
        }
        if (flyout.Items.Count > 0) flyout.ShowAt(MemeButton);
    }
}
