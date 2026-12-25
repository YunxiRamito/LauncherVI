using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class GameDirectoryPane
{
    internal Func<LauncherDialogTheme>? StorageTheme { get; set; }
    internal Func<bool>? StorageInUse { get; set; }
    internal Func<StorageEntry, Task<bool>>? UninstallStorageVersion { get; set; }
    private bool _analyzing;

    private LauncherDialogTheme StorageDialogTheme() => StorageTheme?.Invoke() ??
        LauncherDialogTheme.FromBrushes((Brush)Resources["PaneCardBrush"], (Brush)Resources["PaneLineBrush"],
            (Brush)Resources["PaneTextBrush"], (Brush)Resources["PaneTextBrush"],
            (Brush)Resources["PaneMutedBrush"], (Brush)Resources["PaneAccentBrush"],
            LauncherDialogTheme.RoundedFromResources());

    private string StorageLabel(StorageKind kind) => _loc(kind switch
    {
        StorageKind.Repository => "diskVersions",
        StorageKind.Shader => "gameDirShaderTitle",
        StorageKind.CrashDump => "gameDirCrashDumpsTitle",
        _ => "gameDirDownloadsTitle",
    });

    private string StorageDetail(StorageEntry item)
    {
        if (item.Kind == StorageKind.CrashDump)
        {
            string source = _loc(item.DumpSource switch
            {
                CrashDumpSource.Archive => "diskDumpArchive",
                CrashDumpSource.TitleTemp => "diskDumpTitleTemp",
                _ => "diskDumpSystem",
            });
            if (!item.CanClean) return $"{source} · {_loc("diskDumpBusy")}";
            if (item.IsFreshDump) return $"{source} · {_loc("diskDumpFresh")}";
            return source;
        }
        if (item.IsCurrent) return _loc("diskActive");
        if (item.IsLatest) return _loc("diskRecent");
        if (!item.CanClean) return _loc("diskProtected");
        if (item.Kind == StorageKind.Shader && item.Version.Length == 0) return _loc("precompileCacheShared");
        if (item.ExpiresUtc is { } expires) return string.Format(_loc("diskExpires"), expires.ToLocalTime().ToShortDateString());
        return "";
    }

    private static TextBlock StorageText(string label, LauncherDialogTheme theme, bool muted = false)
    {
        var text = LauncherDialog.Text(label, theme, fontSize: muted ? 12 : 13);
        text.IsTextSelectionEnabled = false;
        if (muted) text.Foreground = new SolidColorBrush(theme.Muted);
        return text;
    }

    private Expander StorageGroup(StorageKind kind, StorageEntry[] entries, LauncherDialogTheme theme,
        HashSet<StorageEntry> selection, Action update)
    {
        var group = new Expander
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Foreground = new SolidColorBrush(theme.Text),
            BorderBrush = new SolidColorBrush(theme.Line),
            IsExpanded = entries.Any(selection.Contains),
        };
        AutomationProperties.SetAutomationId(group, "StorageGroup" + kind);
        string heading = $"{StorageLabel(kind)} · {entries.Length} · {LauncherPaths.FormatBytes(entries.Sum(e => e.Bytes))}";
        AutomationProperties.SetName(group, heading);
        group.Header = StorageText(heading, theme);
        // Delay creating check boxes until expanded. A cache may contain hundreds of packages.
        group.Expanding += (_, _) => Populate();
        if (group.IsExpanded) Populate();
        return group;

        void Populate()
        {
            if (group.Content != null) return;
            var list = new StackPanel { Spacing = 4 };
            int index = 0;
            foreach (var item in entries)
            {
                string size = LauncherPaths.FormatBytes(item.Bytes);
                string hint = StorageDetail(item);
                var label = new StackPanel { Spacing = 2 };
                label.Children.Add(StorageText(item.Title, theme));
                label.Children.Add(StorageText(hint.Length == 0 ? size : $"{size} · {hint}", theme, true));
                var check = new CheckBox
                {
                    Content = label, IsEnabled = item.CanClean, IsChecked = selection.Contains(item),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    MinWidth = 0,
                };
                AutomationProperties.SetName(check, $"{item.Title} {size} {hint}");
                AutomationProperties.SetAutomationId(check, $"Storage{kind}{index++}");
                ToolTipService.SetToolTip(check, item.Path);
                check.Click += (_, _) =>
                {
                    if (check.IsChecked == true) selection.Add(item);
                    else selection.Remove(item);
                    update();
                };
                list.Children.Add(check);
            }
            LauncherCornerStyle.Sweep(list, theme.Rounded);
            group.Content = list;
        }
    }

    private async void StorageAnalysis_Click(object sender, RoutedEventArgs args)
    {
        if (_analyzing || _cacheClearing || _managingDownloads || _managingCrashDumps || XamlRoot is not { } root) return;
        var oldContent = StorageAnalysisButton.Content;
        _analyzing = true;
        StorageAnalysisButton.IsEnabled = false;
        var settings = LauncherRuntime.Settings;
        var theme = StorageDialogTheme();
        string title = _loc("gameDirAnalysis");
        using var cancel = new CancellationTokenSource();
        var selected = new HashSet<StorageEntry>();
        var body = new StackPanel { Spacing = 8 };
        var estimate = StorageText("", theme);
        estimate.Foreground = new SolidColorBrush(theme.Accent);
        estimate.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        AutomationProperties.SetLiveSetting(estimate, AutomationLiveSetting.Polite);
        var loader = new ProgressBar { IsIndeterminate = true, Foreground = estimate.Foreground };
        // Keep the selection summary visible even with large display scaling and long lists.
        var scroll = LauncherDialog.Scroll(body, Math.Clamp(root.Size.Height - 226, 110, 350));
        var dialog = LauncherDialog.Create(root, theme, title, new StackPanel
        {
            MinWidth = Math.Clamp(root.Size.Width - 96, 200, 408), Spacing = 8, Children = { estimate, scroll }
        }, primaryButtonText: _loc("diskPreview"), closeButtonText: _loc("cancel"), defaultButton: ContentDialogButton.Primary);
        dialog.IsPrimaryButtonEnabled = false;
        AutomationProperties.SetAutomationId(dialog, "StorageAnalysisDialog");
        void Update()
        {
            dialog.IsPrimaryButtonEnabled = selected.Count > 0;
            estimate.Text = string.Format(_loc("diskAmount"), selected.Count, LauncherPaths.FormatBytes(selected.Sum(i => i.Bytes)));
        }
        async Task Notice(string text)
        {
            if (!IsLoaded || XamlRoot != root) return;
            await LauncherDialog.ShowSerializedAsync(LauncherDialog.Create(root, theme, title,
                LauncherDialog.Scroll(LauncherDialog.Text(text, theme)), closeButtonText: _loc("close")), "storage");
        }

        try
        {
            body.Children.Add(StorageText(_loc("diskInspecting"), theme));
            body.Children.Add(loader);
            var token = cancel.Token;
            var scan = Task.Run(() => LauncherStorage.Scan(settings, token), token);
            async Task DisplayResults()
            {
                try
                {
                    var rows = await scan;
                    if (token.IsCancellationRequested) return;
                    loader.IsIndeterminate = false;
                    body.Children.Clear();
                    if (!_reduceMotion && new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
                        body.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 5 } };
                    body.Children.Add(StorageText(_loc(rows.Count == 0 ? "diskNone" : "diskHint"), theme, true));
                    foreach (var kind in Enum.GetValues<StorageKind>())
                    {
                        var entries = rows.Where(e => e.Kind == kind).OrderByDescending(e => e.Bytes).ToArray();
                        if (entries.Length > 0) body.Children.Add(StorageGroup(kind, entries, theme, selected, Update));
                    }
                    LauncherCornerStyle.Sweep(body, theme.Rounded);
                    if (rows.Count > 0) Update();
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception error)
                {
                    LauncherLog.Write("storage", $"Scan: {error.GetType().Name}");
                    if (token.IsCancellationRequested) return;
                    body.Children.Clear();
                    body.Children.Add(StorageText(_loc("diskFailed"), theme));
                }
            }
            var fill = DisplayResults();
            while (true)
            {
                var choice = await LauncherDialog.ShowSerializedAsync(dialog, "storage");
                cancel.Cancel();
                await fill;
                if (choice != ContentDialogResult.Primary || selected.Count == 0) return;
                var review = new StackPanel { Spacing = 8 };
                review.Children.Add(StorageText(estimate.Text, theme));
                foreach (var group in selected.GroupBy(row => row.Kind))
                {
                    string warning = group.Key switch
                    {
                        StorageKind.Repository => "diskRepoWarning",
                        StorageKind.Shader => "diskShaderWarning",
                        StorageKind.CrashDump => "diskCrashDumpWarning",
                        _ => "diskPackageWarning",
                    };
                    review.Children.Add(StorageText(_loc(warning), theme));
                    foreach (var row in group)
                    {
                        review.Children.Add(StorageText($"{row.Title} · {LauncherPaths.FormatBytes(row.Bytes)}", theme));
                        if (row.Kind == StorageKind.Download) continue;
                        foreach (var path in row.Kind == StorageKind.Repository ? row.Directories : new[] { row.Path })
                            review.Children.Add(StorageText(path, theme, true));
                    }
                }
                var confirm = LauncherDialog.Create(root, theme, _loc("diskConfirm"), LauncherDialog.Scroll(review),
                    primaryButtonText: _loc("diskRemove"), secondaryButtonText: _loc("diskBack"),
                    closeButtonText: _loc("cancel"), defaultButton: ContentDialogButton.Close);
                AutomationProperties.SetAutomationId(confirm, "StorageConfirmDialog");
                var decision = await LauncherDialog.ShowSerializedAsync(confirm, "storage");
                if (decision == ContentDialogResult.Secondary) continue;
                if (decision != ContentDialogResult.Primary) return;
                break;
            }

            int done = 0;
            bool busy;
            using (var lease = LauncherRuntime.PortOperation.TryEnter())
            {
                busy = lease == null || StorageInUse?.Invoke() != false || _cacheClearing || _managingDownloads ||
                    _managingCrashDumps || settings != LauncherRuntime.Settings;
                if (!busy)
                {
                    IsEnabled = false;
                    StorageAnalysisButton.Content = _loc("diskWorking");
                    // A version may be the only remaining reference to its isolated shader cache.
                    var caches = selected.Where(i => i.Kind != StorageKind.Repository).ToArray();
                    if (caches.Length != 0 && StorageInUse?.Invoke() == false && settings == LauncherRuntime.Settings)
                        done += (await Task.Run(() => LauncherStorage.Clean(settings, caches))).Count;
                    foreach (var version in selected.Where(i => i.Kind == StorageKind.Repository))
                    {
                        if (StorageInUse?.Invoke() != false || settings != LauncherRuntime.Settings) break;
                        if (UninstallStorageVersion != null && await UninstallStorageVersion(version)) done++;
                    }
                }
            }
            if (busy) { await Notice(_loc("shaderCleanupBusy")); return; }
            StorageAnalysisButton.Content = oldContent;
            Refresh();
            await Notice(string.Format(_loc("diskDone"), done, selected.Count - done) +
                (done == selected.Count ? "" : "\n" + _loc("diskFailed")));
        }
        catch (Exception error)
        {
            LauncherLog.Write("storage", $"Analysis: {error.GetType().Name}");
            await Notice(_loc("diskFailed"));
        }
        finally
        {
            cancel.Cancel();
            _analyzing = false;
            IsEnabled = true;
            StorageAnalysisButton.Content = oldContent;
            StorageAnalysisButton.IsEnabled = !_cacheClearing && !_managingDownloads && !_managingCrashDumps;
        }
    }
}
