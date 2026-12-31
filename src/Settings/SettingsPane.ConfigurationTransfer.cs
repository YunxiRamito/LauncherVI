using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private enum TransferAction { None, Export, Import, Copy, Paste, Sync }
    private bool _transferring;

    private static string TransferScopeTitle(string scope) => scope switch
    {
        PortableConfiguration.Preferences => "transferPreferences",
        PortableConfiguration.Graphics => "transferGraphics",
        PortableConfiguration.Game => "transferGame",
        _ => throw new InvalidDataException(),
    };

    private async void OpenConfigurationTransfer()
    {
        if (_transferring || !IsOpenAndActive || XamlRoot is not { } root) return;
        _transferring = true;
        int generation = _pageTransitionGeneration;
        bool Active() => IsOpenAndActive && root == XamlRoot && generation == _pageTransitionGeneration;
        try
        {
            var (action, scope) = await SelectTransferAsync(root);
            if (!Active() || action == TransferAction.None) return;
            if (action is TransferAction.Import or TransferAction.Paste)
            {
                var document = await ReadTransferAsync(root, action);
                if (document is not null && Active()) await PreviewTransferAsync(root, document, Active);
                return;
            }

            var source = await Task.Run(() => CaptureTransfer(scope));
            if (!Active()) return;
            if (source is null)
            {
                await TransferNoticeAsync(root, _text("workshopPresetNoProfile"));
                return;
            }
            if (action == TransferAction.Copy)
            {
                string code = await Task.Run(source.ShareCode);
                if (!Active()) return;
                var package = new DataPackage();
                package.SetText(code);
                Clipboard.SetContent(package);
                await TransferNoticeAsync(root, _text("transferCopied"));
                return;
            }

            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, App.MainWindowHandle());
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || !Active()) return;
            string suffix = action == TransferAction.Export ? "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") : "";
            if (scope == PortableConfiguration.Game) suffix = "-" + source.Repository.Replace('/', '_') + suffix;
            string path = Path.Combine(folder.Path, $"LauncherVI-{scope}{suffix}.lviconfig");
            byte[]? expected = null;
            if (action == TransferAction.Sync)
            {
                try { expected = await Task.Run(() => PortableConfiguration.ReadFile(path)); }
                catch (FileNotFoundException) { /* Publish a new folder snapshot after confirmation. */ }
                if (expected is not null)
                {
                    var remote = PortableConfiguration.Decode(expected);
                    if (remote.Scope != scope || remote.Repository != source.Repository) throw new InvalidDataException();
                    if (Active()) await PreviewTransferAsync(root, remote, Active, path, expected);
                    return;
                }
                if (!Active() || await ShowTransferAsync(root, "transferSync", LauncherDialog.Text(
                    string.Format(_text("transferNew"), _text(TransferScopeTitle(scope)), path), _personalizationTheme),
                    "transferPush") != ContentDialogResult.Primary || !Active()) return;
            }
            if (action == TransferAction.Sync && !await SourceStillCurrentAsync(source)) throw new IOException();
            if (!Active()) return;
            await Task.Run(() => source.Publish(path, null));
            if (Active()) await TransferNoticeAsync(root, _text("transferSaved") + "\n" + path);
        }
        catch (Exception error)
        {
            LauncherLog.Write("settings", $"Configuration transfer failed ({error.GetType().Name}).");
            if (Active()) await TransferNoticeAsync(root, _text(error is InvalidDataException or FormatException
                or System.Text.Json.JsonException ? "transferInvalid" : "transferFailed"));
        }
        finally { _transferring = false; }
    }

    private async Task<(TransferAction, string)> SelectTransferAsync(XamlRoot root)
    {
        string[] scopes = [PortableConfiguration.Preferences, PortableConfiguration.Graphics, PortableConfiguration.Game];
        var scope = new LauncherComboBox
        {
            Header = _text("transferScope"), ItemsSource = scopes.Select(s => _text(TransferScopeTitle(s))).ToArray(),
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(scope, "TransferScope");
        AutomationProperties.SetName(scope, _text("transferScope"));
        scope.DropDownOpened += (_, _) => LauncherCornerStyle.Sweep(scope, _personalizationTheme.Rounded);
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(scope);
        body.Children.Add(LauncherDialog.Text(_text("transferSafety"), _personalizationTheme));
        var dialog = LauncherDialog.Create(root, _personalizationTheme, _text("settingsTransferTitle"), body,
            closeButtonText: _text("close"), defaultButton: ContentDialogButton.Close, useNativeTitle: true);
        AutomationProperties.SetAutomationId(dialog, "ConfigurationTransfer");
        var action = TransferAction.None;
        Button Command(TransferAction command)
        {
            string label = _text("transfer" + command);
            var button = new Button
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 36,
            };
            AutomationProperties.SetAutomationId(button, "Transfer" + command);
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) =>
            {
                if (action != TransferAction.None) return;
                action = command;
                dialog.Hide();
            };
            return button;
        }
        void Pair(TransferAction left, TransferAction right)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(Command(left));
            var second = Command(right);
            Grid.SetColumn(second, 1);
            row.Children.Add(second);
            body.Children.Add(row);
        }
        Pair(TransferAction.Export, TransferAction.Copy);
        body.Children.Add(Command(TransferAction.Sync));
        body.Children.Add(LauncherDialog.Text(_text("transferSyncHint"), _personalizationTheme));
        Pair(TransferAction.Import, TransferAction.Paste);
        LauncherCornerStyle.Sweep(body, _personalizationTheme.Rounded);
        await LauncherDialog.ShowSerializedAsync(dialog, "settings");
        return (action, scopes[Math.Clamp(scope.SelectedIndex, 0, scopes.Length - 1)]);
    }

    private async Task<PortableConfiguration?> ReadTransferAsync(XamlRoot root, TransferAction action)
    {
        if (action == TransferAction.Paste)
        {
            var input = new TextBox { Header = _text("transferCode"), MaxLength = PortableConfiguration.MaxCodeLength,
                TextWrapping = TextWrapping.Wrap, MaxHeight = 128, IsSpellCheckEnabled = false };
            AutomationProperties.SetAutomationId(input, "TransferCode");
            AutomationProperties.SetName(input, _text("transferCode"));
            if (await ShowTransferAsync(root, "transferPaste", input, "transferPreview") != ContentDialogResult.Primary)
                return null;
            string code = input.Text.Trim();
            return await Task.Run(() => PortableConfiguration.ParseCode(code));
        }
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add(".lviconfig");
        InitializeWithWindow.Initialize(picker, App.MainWindowHandle());
        var file = await picker.PickSingleFileAsync();
        if (file is null) return null;
        string path = file.Path;
        return await Task.Run(() => PortableConfiguration.Decode(PortableConfiguration.ReadFile(path)));
    }

    private PortableConfiguration? CaptureTransfer(string scope)
    {
        if (scope != PortableConfiguration.Game) return PortableConfiguration.Capture(_access.Current, scope);
        var game = _presetService.CapturePortablePreset();
        return game is null ? null : new(scope, game.Settings, game.RepositoryId, game.GameVersion, game.EndpointId);
    }

    private Task<bool> SourceStillCurrentAsync(PortableConfiguration before) => Task.Run(() =>
    {
        if (!PortableConfiguration.IsLocalRevisionCurrent(_access.ReadDiskRevision(), _access.Current)) return false;
        var latest = CaptureTransfer(before.Scope);
        return latest is not null && latest.Repository == before.Repository && latest.Build == before.Build
            && latest.Profile == before.Profile && latest.Values.Count == before.Values.Count
            && before.Values.All(pair => latest.Values.GetValueOrDefault(pair.Key) == pair.Value);
    });

    private async Task PreviewTransferAsync(XamlRoot root, PortableConfiguration incoming, Func<bool> active,
        string? syncPath = null, byte[]? expected = null)
    {
        var scope = incoming.Scope;
        var local = await Task.Run(() => CaptureTransfer(scope));
        if (!active()) return;
        if (local is null)
        {
            await TransferNoticeAsync(root, _text("workshopPresetNoProfile"));
            return;
        }
        var body = new StackPanel { Spacing = 8 };
        void Line(string text) => body.Children.Add(LauncherDialog.Text(text, _personalizationTheme));
        Line(_text(TransferScopeTitle(scope)));
        if (syncPath is not null) Line(syncPath);
        Line(_text(syncPath is null ? "transferCompare" : "transferCompareSync"));
        int count = 0;
        PresetPreview? preview = null;
        string[] keys = [];
        if (scope == PortableConfiguration.Game)
        {
            string language = _launcherText?.Language ?? "zh-CN";
            preview = await Task.Run(() => _presetService.Preview(incoming.Preset(), language));
            if (!active()) return;
            if (preview.Compatibility == "incompatible")
            {
                await TransferNoticeAsync(root, _text("workshopPresetCannotApply"));
                return;
            }
            Line($"{local.Repository} {local.Build} → {incoming.Repository} {incoming.Build}");
            if (preview.Shared) Line(_text("workshopPresetShared"));
            var changed = preview.Changes.Where(c => c.Supported && c.Changed).ToArray();
            keys = changed.Select(c => c.Key).ToArray();
            count = keys.Length;
            int skipped = preview.Changes.Count(c => !c.Supported);
            if (skipped > 0) Line(string.Format(_text("transferSkipped"), skipped));
            if (changed.Any(c => c.Pinned)) Line(_text("transferUnpin"));
            foreach (var field in changed) Line($"{field.Group} / {field.Label}\n{field.Before} → {field.After}");
        }
        else
        {
            if (scope == PortableConfiguration.Graphics) Line(_text("transferGraphicsHint"));
            foreach (var field in PortableConfiguration.Fields(scope))
            {
                string from = local.Values[field.Key], to = incoming.Values[field.Key];
                if (from == to) continue;
                Line($"{_text(field.Label)}\n{field.Display(from, _text)} → {field.Display(to, _text)}");
                ++count;
            }
        }
        if (count == 0)
        {
            await TransferNoticeAsync(root, _text("workshopPresetIdentical"));
            return;
        }
        bool canPush = syncPath is not null && local.Build == incoming.Build && local.Profile == incoming.Profile
            && local.Values.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(incoming.Values.Keys);
        if (syncPath is not null && !canPush) Line(_text("transferDifferentBuild"));
        if (!active()) return;
        var result = await ShowTransferAsync(root, "transferPreview", body,
            syncPath is null ? "workshopPresetApply" : "transferPull", canPush ? "transferPush" : null);
        if (!active() || result == ContentDialogResult.None) return;
        if (syncPath is not null && expected is not null)
        {
            if (result == ContentDialogResult.Secondary && canPush)
            {
                if (!await SourceStillCurrentAsync(local)) throw new IOException();
                if (!active()) return;
                await Task.Run(() => local.Publish(syncPath, expected));
                if (active()) await TransferNoticeAsync(root, _text("transferSaved") + "\n" + syncPath);
                return;
            }
            var latest = await Task.Run(() => PortableConfiguration.ReadFile(syncPath));
            if (!latest.SequenceEqual(expected)) throw new IOException();
        }
        if (result != ContentDialogResult.Primary || !active()) return;
        if (GameSettingsSession.IsRunning && scope != PortableConfiguration.Preferences)
        {
            await TransferNoticeAsync(root, _text("workshopPresetGameRunning"));
            return;
        }
        if (preview is not null)
        {
            _presetService.Apply(preview, keys);
            // The parameters page reloads on entry. Do not initialize a hidden editor here.
        }
        else
        {
            if (!incoming.TryApply(local, _access.Read, _access.TryCommit)) throw new IOException();
            if (scope == PortableConfiguration.Preferences)
            {
                SyncGeneralLaunchToggles();
                RefreshNotifications();
                LauncherInfoWindowClient.Current?.Pump();
            }
        }
        if (active()) await TransferNoticeAsync(root, _text("transferDone"));
    }

    private Task<ContentDialogResult> TransferNoticeAsync(XamlRoot root, string message) =>
        ShowTransferAsync(root, "settingsTransferTitle", LauncherDialog.Text(message, _personalizationTheme));

    private Task<ContentDialogResult> ShowTransferAsync(XamlRoot root, string title, FrameworkElement body,
        string? primary = null, string? secondary = null)
    {
        var dialog = LauncherDialog.Create(root, _personalizationTheme, _text(title), body,
            primary is null ? null : _text(primary), secondary is null ? null : _text(secondary),
            _text(primary is null ? "close" : "cancel"), ContentDialogButton.Close, useNativeTitle: true);
        AutomationProperties.SetAutomationId(dialog, title + "Dialog");
        LauncherCornerStyle.Sweep(body, _personalizationTheme.Rounded);
        return LauncherDialog.ShowSerializedAsync(dialog, "settings");
    }
}
