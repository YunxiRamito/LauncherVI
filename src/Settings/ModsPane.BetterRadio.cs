using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class ModsPane
{
    internal Func<BetterRadioBridge.Target, string?, Task>? OpenRadioAsync { get; set; }

    // A file name only marks a candidate. Ownership and the actual state are confirmed by the adapter.
    private Border BuildRadioCard(InstalledBuild build)
    {
        string key = "Radio_" + LauncherPaths.SafeSegment($"{build.Repo}_{build.Version}_{build.BuildId}");
        var content = new StackPanel { Spacing = 7 };
        content.Children.Add(new TextBlock { Text = T("betterRadioTitle", "Better Radio - 网易云电台"), FontSize = 13.5,
            TextWrapping = TextWrapping.Wrap, Foreground = _textBrush,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        content.Children.Add(new TextBlock { Text = $"{build.Version} · {build.BuildId} · " +
            T("modsRadioInspect", "在菜单中核对电台和共享组件状态"), FontSize = 11.5,
            Foreground = _mutedBrush, TextWrapping = TextWrapping.Wrap });
        var target = new BetterRadioBridge.Target(build.Repo, build.Version, build.BuildId, build.Directory, build.FileName);
        Task Open(string? action) => OpenRadioAsync?.Invoke(target, action) ?? Task.CompletedTask;
        content.Children.Add(BuildModActions(key, () => Open(null), null, () => Open("uninstall"), showUpdate: false));
        var card = new Border { Background = _cardBrush, BorderBrush = _lineBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 11, 14, 11), Child = content };
        LauncherCornerStyle.Sweep(card, _rounded);
        return card;
    }
}
