using System.IO;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class ModsPane
{
    internal Func<WorkshopInstalledRecord, Task>? CheckUpdateAsync { get; set; }
    private bool _modActionBusy;

    private StackPanel BuildModActions(string key, Func<Task>? menu, Func<Task>? check, Func<Task> uninstall,
        bool showUpdate = true)
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        void Add(string label, string action, Func<Task> handler)
        {
            var button = CreateActionButton(label, $"Mod{action}_{key}");
            button.Click += async (_, _) =>
            {
                if (_modActionBusy) return;
                _modActionBusy = true;
                SoundRequested?.Invoke(this, "selected");
                try { await handler(); }
                catch (Exception error)
                {
                    LauncherLog.Write("workshop", $"Mod action {action} failed: {error.Message}");
                    StatusText.Text = T("modsActionFailed", "无法完成操作，请检查模组文件后重试。");
                }
                finally { _modActionBusy = false; }
            };
            actions.Children.Add(button);
        }
        if (menu is not null) Add(T("modsMenu", "菜单"), "Menu", menu);
        if (showUpdate) Add(T("aiCheckUpdate", "检查更新"), "Check", check ?? (() =>
        {
            StatusText.Text = T("modsNoUpdateSource", "此 Mod 没有独立更新源，请从原安装来源检查更新。");
            return Task.CompletedTask;
        }));
        Add(T("workshopUninstall", "卸载"), "Uninstall", uninstall);
        return actions;
    }

    private async Task<bool> ConfirmRemovalAsync(WorkshopInstalledRecord mod)
    {
        if (XamlRoot is not { } root) return false;
        var theme = WorkshopModDialogs.BuildDialogTheme(_cardBrush, _lineBrush, _textBrush, _mutedBrush, _accentBrush);
        var dialog = LauncherDialog.Create(root, theme, T("modsLocalConfirmUninstall", "确认卸载此 Mod 吗？"),
            LauncherDialog.Text($"{mod.EffectiveDisplayName}\n{mod.TargetRepo} · {mod.TargetVersion}\n{mod.InstalledPath}", theme),
            primaryButtonText: T("workshopUninstall", "卸载"), closeButtonText: T("cancel", "取消"),
            defaultButton: ContentDialogButton.Close);
        return await LauncherDialog.ShowSerializedAsync(dialog, "mods") == ContentDialogResult.Primary;
    }

    private async Task ShowMenuAsync(ModMenu menu, string title)
    {
        if (XamlRoot is not { } root) return;
        var theme = WorkshopModDialogs.BuildDialogTheme(_cardBrush, _lineBrush, _textBrush, _mutedBrush, _accentBrush);
        var values = menu.Read();
        var panel = new StackPanel { Spacing = 12 };
        if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            panel.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 6 } };
        panel.Children.Add(LauncherDialog.Text(T("modsMenuShared", "此 Mod 的所有仓库和版本共用以下设置。"), theme));
        var readers = new Dictionary<string, Func<JsonElement>>();
        var resets = new List<Action>();
        foreach (var field in menu.Fields)
        {
            string label = WorkshopItem.PickLocalized(field.Label, _language, field.Key);
            var current = values.TryGetValue(field.Key, out var value) && field.Accepts(value) ? value : field.Default;
            Control control;
            switch (field.Type)
            {
                case "toggle":
                    var toggle = new ToggleSwitch { Header = label, IsOn = current.GetBoolean() };
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(toggle.IsOn);
                    resets.Add(() => toggle.IsOn = field.Default.GetBoolean());
                    control = toggle;
                    break;
                case "slider":
                    var slider = new Slider { Minimum = field.Min, Maximum = field.Max, StepFrequency = 1,
                        Value = current.GetInt32(), Header = $"{label} · {current.GetInt32()}" };
                    slider.ValueChanged += (_, e) => slider.Header = $"{label} · {e.NewValue:0}";
                    readers[field.Key] = () => JsonSerializer.SerializeToElement((int)Math.Round(slider.Value));
                    resets.Add(() => slider.Value = field.Default.GetInt32());
                    control = slider;
                    break;
                case "choice":
                    var combo = new ComboBox { Header = label, ItemsSource = field.Choices,
                        SelectedItem = current.GetString(), HorizontalAlignment = HorizontalAlignment.Stretch };
                    readers[field.Key] = () => JsonSerializer.SerializeToElement(combo.SelectedItem as string);
                    resets.Add(() => combo.SelectedItem = field.Default.GetString());
                    control = combo;
                    break;
                default: throw new InvalidDataException();
            }
            AutomationProperties.SetName(control, label);
            AutomationProperties.SetAutomationId(control, "ModSetting_" + field.Key);
            panel.Children.Add(control);
        }
        LauncherCornerStyle.Sweep(panel, _rounded);
        var dialog = LauncherDialog.Create(root, theme, title, LauncherDialog.Scroll(panel),
            primaryButtonText: T("modsMenuSave", "保存"), secondaryButtonText: T("modsMenuDefaults", "恢复默认"),
            closeButtonText: T("cancel", "取消"), defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "ModSettingsDialog");
        dialog.SecondaryButtonClick += (_, e) =>
        {
            e.Cancel = true;
            foreach (var reset in resets) reset();
        };
        if (await LauncherDialog.ShowSerializedAsync(dialog, "mods") != ContentDialogResult.Primary) return;
        menu.Save(readers.ToDictionary(pair => pair.Key, pair => pair.Value()));
        StatusText.Text = T("modsMenuSaved", "已保存此 Mod 的共享设置。");
    }
}
