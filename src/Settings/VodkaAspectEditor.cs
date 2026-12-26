using LauncherVI.Engine;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

namespace LauncherVI;

internal static class VodkaAspectEditor
{
    private static readonly Dictionary<string, string> Labels = new()
    {
        ["zh-CN"] = "宽高比", ["zh-Hant"] = "寬高比", ["en"] = "Aspect ratio", ["ja"] = "アスペクト比",
    };

    private static readonly Dictionary<string, string> Automatic = new()
    {
        ["zh-CN"] = "自动", ["zh-Hant"] = "自動", ["en"] = "Auto", ["ja"] = "自動",
    };

    internal static bool Supports(PortLaunchProfile profile, PortProfileOption option) =>
        profile.Id is "vodka-09" or "vodka-rdna" && option.Key == "resolution" && option.Kind == "select";

    internal static string Label(string locale) => LauncherPortProfiles.Localize(Labels, locale);

    internal static ComboBox Attach(ComboBox resolution, string repo, string locale)
    {
        var aspect = new LauncherComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(aspect, "PortOption_aspectRatio");
        AutomationProperties.SetName(aspect, Label(locale));
        aspect.SetBinding(Control.IsEnabledProperty, new Binding
        {
            Source = resolution, Path = new PropertyPath(nameof(Control.IsEnabled)), Mode = BindingMode.OneWay,
        });
        var items = resolution.Items.Cast<ComboBoxItem>().ToArray();
        var sizes = items.Select(item => (string)item.Tag).ToArray();
        var groups = sizes.Select(VodkaAspectRatio.Group).ToArray();
        var ratios = VodkaAspectRatio.Groups.Where(ratio => groups.Contains(ratio)).ToArray();
        aspect.Items.Add(LauncherPortProfiles.Localize(Automatic, locale));
        foreach (string ratio in ratios) aspect.Items.Add(ratio);

        string Current() => (resolution.SelectedItem as ComboBoxItem)?.Tag as string ?? "default";

        // Keep all items addressable for reset and disk sync, including when
        // only one aspect group is currently visible to the user.
        void SyncFromResolution()
        {
            string group = VodkaAspectRatio.Group(Current());
            aspect.SelectedIndex = Array.IndexOf(ratios, group) + 1;
            for (int i = 0; i < items.Length; i++)
            {
                bool visible = group == "default" || groups[i] == group;
                items[i].Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                items[i].IsEnabled = visible;
            }
        }

        SyncFromResolution();
        resolution.SelectionChanged += (_, _) => SyncFromResolution();
        aspect.SelectionChanged += (_, _) =>
        {
            if (aspect.SelectedIndex < 0) return;
            string group = aspect.SelectedIndex == 0 ? "default" : ratios[aspect.SelectedIndex - 1];
            string current = Current();
            if (group == VodkaAspectRatio.Group(current)) return;
            var display = DisplayArea.Primary.OuterBounds;
            var settings = LauncherRuntime.Settings;
            string size = VodkaAspectRatio.Select(group, current, sizes, display.Width, display.Height,
                settings.GetPortProfileValue(repo, "console") == "series-x",
                LauncherPortProfiles.IsTruthy(settings.GetPortProfileValue(repo, "ultrawide") ?? "false"));
            int index = Array.IndexOf(sizes, size);
            if (index < 0) return;
            items[index].Visibility = Visibility.Visible;
            items[index].IsEnabled = true;
            resolution.SelectedIndex = index;
        };
        return aspect;
    }
}
