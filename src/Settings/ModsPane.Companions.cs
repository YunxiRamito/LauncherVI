using CompanionHint = LauncherVI.LauncherWorkshopStore.CompanionHint;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class ModsPane
{
    private readonly HashSet<string> _installedPlugins = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<WorkshopItem> _pluginCatalog = [];
    private readonly Dictionary<string, List<CompanionHint>> _companionHints = new(StringComparer.OrdinalIgnoreCase);
    internal LauncherPluginHost? PluginHost { get; set; }
    internal Func<string, Task>? OpenCompanionAsync { get; set; }

    internal void RefreshCompanions()
    {
        if (!IsModsPageActive || _inventory.Count == 0) return;
        ReadInstalledPlugins(LauncherWorkshopRegistry.Default().Load());
        ResolveCompanionHints();
        _refreshModTitles?.Invoke();
    }

    private void ReadInstalledPlugins(IReadOnlyList<WorkshopInstalledRecord> records)
    {
        _installedPlugins.Clear();
        // Include disabled and manually installed plugins. Ignore stale ledger paths.
        if (PluginHost is { } host)
            _installedPlugins.UnionWith(host.Plugins.Select(p => p.Manifest.Id));
        foreach (var record in records)
            if (record.Kind == "plugin" && Directory.Exists(record.InstalledPath))
                _installedPlugins.Add(record.Id);
    }

    private void ResolveCompanionHints()
    {
        _companionHints.Clear();
        foreach (var hint in LauncherWorkshopStore.MissingCompanionHints(
            _inventory, [.. _catalog.Values, .. _pluginCatalog], _installedPlugins, _language, T))
        {
            if (!_companionHints.TryGetValue(hint.ModId, out var list))
                _companionHints[hint.ModId] = list = [];
            list.Add(hint);
        }
    }

    private Action BindCompanionHints(WorkshopInstalledRecord mod, string safeKey, StackPanel head)
    {
        if (mod.SourceType != "workshop") return static () => { };
        IReadOnlyList<CompanionHint> previous = [];
        var rows = new List<FrameworkElement>();
        return () =>
        {
            var hints = _companionHints.GetValueOrDefault(mod.Id) ?? [];
            if (previous.SequenceEqual(hints)) return;
            previous = hints;
            foreach (var row in rows)
            {
                if (row is Button link)
                {
                    _dynamicButtons.Remove(link);
                    FocusButtonRemoved?.Invoke(link);
                }
                head.Children.Remove(row);
            }
            rows.Clear();
            foreach (var hint in hints)
            {
                var text = new TextBlock { Text = hint.Message, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = _mutedBrush };
                if (hint.TargetId is not { } id || OpenCompanionAsync is not { } open)
                {
                    rows.Add(text);
                    continue;
                }
                text.Text += " · " + T("modsCompanionOpen", "在工坊查看插件");
                text.ClearValue(TextBlock.ForegroundProperty);
                var link = CreateActionButton(text.Text, $"ModCompanion_{safeKey}_{id}", padding: new Thickness(6, 2, 6, 2));
                link.Content = text;
                link.Click += async (_, _) =>
                {
                    SoundRequested?.Invoke(this, "selected");
                    await open(id);
                };
                rows.Add(link);
            }
            foreach (var row in rows)
            {
                if (ModMotionEnabled) LauncherButtonMotion.AttachFade(row);
                head.Children.Add(row);
            }
        };
    }
}
