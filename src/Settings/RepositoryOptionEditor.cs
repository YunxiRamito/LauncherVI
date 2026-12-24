using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// 把 version.json 的 <c>settings[]</c> 渲染成"标签 + 控件"的行。
/// 首次启动的弹窗与侧栏「启动参数」页共用这一份，两处行为才可能一致；
/// 值的读写都按 <c>settings[].key</c> 走，存进每个仓库各自的启动配置。
/// </summary>
internal sealed class RepositoryOptionEditor
{
    private readonly List<(RepositorySetting Setting, FrameworkElement Control)> _rows = [];
    private readonly string _language;

    /// <summary>丢进面板/弹窗的根元素。</summary>
    internal StackPanel Root { get; } = new() { Spacing = 12 };

    /// <summary>这个版本没有任何可编辑选项。</summary>
    internal bool IsEmpty => _rows.Count == 0;

    internal RepositoryOptionEditor(IReadOnlyList<RepositorySetting> settings,
        IReadOnlyDictionary<string, string> current, string language)
    {
        _language = language;
        foreach (RepositorySetting setting in settings)
        {
            if (setting.Key.Length == 0)
                continue;
            string value = current.TryGetValue(setting.Key, out string? saved) && !string.IsNullOrWhiteSpace(saved)
                ? saved
                : setting.DefaultValue;
            FrameworkElement control = CreateControl(setting, value);
            var row = new StackPanel { Spacing = 5 };
            var label = new TextBlock
            {
                Text = LabelOf(setting),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            };
            row.Children.Add(label);
            row.Children.Add(control);
            AutomationProperties.SetName(control, label.Text);
            Root.Children.Add(row);
            _rows.Add((setting, control));
        }
    }

    /// <summary>当前控件上的值；空值不入表（留给契约默认值）。</summary>
    internal IReadOnlyDictionary<string, string> Collect()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((RepositorySetting setting, FrameworkElement control) in _rows)
        {
            string value = control switch
            {
                ToggleSwitch toggle => toggle.IsOn ? "true" : "false",
                ComboBox combo => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty,
                NumberBox number => double.IsNaN(number.Value)
                    ? setting.DefaultValue
                    : ((int)Math.Round(number.Value)).ToString(CultureInfo.InvariantCulture),
                TextBox box => (box.Text ?? string.Empty).Trim(),
                _ => string.Empty,
            };
            if (value.Length > 0)
                values[setting.Key] = value;
        }
        return values;
    }

    private FrameworkElement CreateControl(RepositorySetting setting, string value)
    {
        switch (setting.Type.ToLowerInvariant())
        {
            case "boolean":
                return new ToggleSwitch
                {
                    IsOn = value is "true" or "1" or "yes" or "on",
                    OnContent = string.Empty,
                    OffContent = string.Empty,
                    MinWidth = 0,
                };

            case "select":
            {
                var combo = new LauncherComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (string option in setting.Options)
                    combo.Items.Add(new ComboBoxItem { Content = option, Tag = option });
                int index = setting.Options.ToList().FindIndex(option =>
                    string.Equals(option, value, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                {
                    LauncherLog.Write("ui",
                        $"设置 {setting.Key} 的默认值 '{value}' 不在选项里（{string.Join("/", setting.Options)}）");
                }
                combo.SelectedIndex = index >= 0 ? index : (combo.Items.Count > 0 ? 0 : -1);
                return combo;
            }

            case "integer":
            case "number":
            {
                var box = new NumberBox
                {
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                if (setting.Min is { } min)
                    box.Minimum = min;
                if (setting.Max is { } max)
                    box.Maximum = max;
                if (setting.Step is { } step && step > 0)
                    box.SmallChange = step;
                box.Value = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                    ? parsed
                    : 0;
                return box;
            }

            default:
                return new TextBox { Text = value, HorizontalAlignment = HorizontalAlignment.Stretch };
        }
    }

    /// <summary>四语标签：先按当前语言，再退回简中，最后退回键名。</summary>
    private string LabelOf(RepositorySetting setting)
    {
        foreach (string key in new[] { _language, "zh-CN", "en", "ja", "zh-Hant", "zh-TW" })
        {
            if (setting.Labels.TryGetValue(key, out string? label) && !string.IsNullOrWhiteSpace(label))
                return label;
        }
        return setting.Key;
    }
}
