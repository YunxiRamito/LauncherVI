using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private sealed record ContinueSaveOption(string RootDir, SaveSlot Slot, bool IsActive);

    private readonly List<ContinueSaveOption> _continueSaveOptions = [];
    private ContinueSaveOption? _featuredContinueSave;
    private int _continueSaveScanVersion;
    private string? _continueSaveRepo;
    private double ContinueSaveHeight => ContinueSaveCard.Visibility == Visibility.Visible
        ? ContinueSaveCard.ActualHeight + ContinueSaveCard.Margin.Bottom : 0;

    private void ApplyContinueSaveLocalization()
    {
        if (ContinueSaveButton is null)
            return;
        string menuTip = _text.Get("continueSavePickSlot");
        ToolTipService.SetToolTip(ContinueSaveMenuButton, menuTip);
        AutomationProperties.SetName(ContinueSaveMenuButton, menuTip);
        UpdateContinueSaveVisuals();
    }

    private void RefreshContinueSaveCard()
    {
        if (_closed || ContinueSaveCard is null)
            return;

        int scanVersion = ++_continueSaveScanVersion;
        string? repo = SelectedRepository;
        bool ready = CanShowContinueSaveNow();
        if (!ready || !string.Equals(repo, _continueSaveRepo, StringComparison.OrdinalIgnoreCase))
        {
            _continueSaveOptions.Clear();
            _featuredContinueSave = null;
            ContinueSaveCard.Visibility = Visibility.Collapsed;
            _spatialCentersValid = false;
        }
        if (!ready || string.IsNullOrWhiteSpace(repo)) return;
        _continueSaveRepo = repo;
        var settings = LauncherRuntime.Settings;
        string activeSlotId = LauncherSaves.ActiveSlotFor(settings, repo);
        string configuredDir = settings.Saves.Dir;

        _ = Task.Run(() => ScanContinueSaveSlots(settings, repo, activeSlotId, configuredDir))
            .ContinueWith(task =>
            {
                if (_closed || task.IsFaulted || task.IsCanceled)
                    return;
                var results = task.Result;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_closed || scanVersion != _continueSaveScanVersion)
                        return;
                    _continueSaveOptions.Clear();
                    _continueSaveOptions.AddRange(results);
                    _featuredContinueSave = results.FirstOrDefault(o => o.IsActive) ?? results.FirstOrDefault();
                    UpdateContinueSaveVisuals();
                });
            }, TaskScheduler.Default);
    }

    private bool CanShowContinueSaveNow()
    {
        if (_launchInFlight || _inlineLaunchLoading || _launchLoadingScreenOpen || GameSettingsSession.IsRunning)
            return false;
        if (LaunchButtonNeedsGameDirectory())
            return false;
        string? repo = SelectedRepository;
        if (string.IsNullOrWhiteSpace(repo) || repo == CustomRepositoryId)
            return false;
        var installed = LauncherRuntime.InstalledFor(repo);
        string wanted = RepositoryPickerPanel.SelectedVersion;
        return BlockedLaunchVersion(repo, wanted) is null && RepositoryInstallAction(installed, wanted) is null;
    }

    private static List<ContinueSaveOption> ScanContinueSaveSlots(
        LauncherSettings settings, string repo, string activeSlotId, string configuredDir)
    {
        var output = new List<ContinueSaveOption>();
        try
        {
            var roots = LauncherSaves.DiscoverRoots(settings);
            if (roots.Count == 0)
                return output;

            string currentSavesDir = LauncherSaves.ResolveSavesDir(settings);
            string activeSavesDir = LauncherSaves.CanonicalPath(currentSavesDir);
            SaveRoot? primaryRoot = roots.FirstOrDefault(r =>
                string.Equals(LauncherSaves.CanonicalPath(r.SavesDir), activeSavesDir, StringComparison.OrdinalIgnoreCase));

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void CollectFrom(SaveRoot root)
            {
                try
                {
                    foreach (SaveSlot slot in LauncherSaves.ListSlots(root.SavesDir, recover: false))
                    {
                        string sig = $"{slot.Id}|{slot.Title}|{slot.Size}";
                        if (!seen.Add(sig))
                            continue;
                        bool isActive = activeSlotId.Length > 0 &&
                            string.Equals(slot.Id, activeSlotId, StringComparison.OrdinalIgnoreCase);
                        output.Add(new ContinueSaveOption(root.SavesDir, slot, isActive));
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }

            if (primaryRoot is not null)
                CollectFrom(primaryRoot);
            if (configuredDir.Length == 0)
            {
                foreach (SaveRoot root in roots)
                {
                    if (primaryRoot is not null &&
                        string.Equals(LauncherSaves.CanonicalPath(root.SavesDir), activeSavesDir, StringComparison.OrdinalIgnoreCase))
                        continue;
                    CollectFrom(root);
                }
            }

            output.Sort((a, b) =>
            {
                if (a.IsActive != b.IsActive)
                    return a.IsActive ? -1 : 1;
                return b.Slot.Modified.CompareTo(a.Slot.Modified);
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }

        return output;
    }

    private void UpdateContinueSaveVisuals()
    {
        if (ContinueSaveCard is null)
            return;

        if (!CanShowContinueSaveNow() || _featuredContinueSave is not { } featured)
        {
            ContinueSaveCard.Visibility = Visibility.Collapsed;
            _spatialCentersValid = false;
            return;
        }

        string title = FormatSaveSlotHeadline(featured.Slot);
        string slotLabel = FormatSaveSlotBadge(featured.Slot);
        string relativeTime = FormatSaveRelativeTime(featured.Slot.Modified);
        ContinueSaveTitle.Text = string.Format(CultureInfo.CurrentCulture, _text.Get("continueSaveTitleFormat"), title);
        ContinueSaveMeta.Text = relativeTime.Length > 0 ? $"{relativeTime} · {slotLabel}" : slotLabel;

        string fullTip = string.Format(CultureInfo.CurrentCulture, _text.Get("continueSaveButtonTooltip"), title, slotLabel);
        ToolTipService.SetToolTip(ContinueSaveButton, fullTip);
        AutomationProperties.SetName(ContinueSaveButton, ContinueSaveTitle.Text + "，" + ContinueSaveMeta.Text);

        ContinueSaveCard.Visibility = Visibility.Visible;
        _spatialCentersValid = false;
    }

    private string FormatSaveSlotHeadline(SaveSlot slot)
    {
        if (slot.CleanTitle.Length > 0)
            return slot.CleanTitle;
        return FormatSaveSlotBadge(slot);
    }

    private string FormatSaveSlotBadge(SaveSlot slot)
    {
        if (slot.IsAutosave)
            return _text.Get("continueSaveAutosave");
        if (slot.SlotNumber is int num)
            return string.Format(CultureInfo.CurrentCulture, _text.Get("continueSaveSlotFormat"), num);
        return _text.Get("continueSaveManual");
    }

    private string FormatSaveRelativeTime(DateTime modifiedUtcOrLocal)
    {
        if (modifiedUtcOrLocal == default)
            return string.Empty;
        DateTime local = modifiedUtcOrLocal.Kind == DateTimeKind.Utc
            ? modifiedUtcOrLocal.ToLocalTime()
            : modifiedUtcOrLocal;
        TimeSpan delta = DateTime.Now - local;
        if (delta.TotalMinutes < 2)
            return _text.Get("continueSaveJustNow");
        if (delta.TotalHours < 1)
            return string.Format(CultureInfo.CurrentCulture, _text.Get("continueSaveMinutesAgo"), Math.Max(1, (int)delta.TotalMinutes));
        if (delta.TotalDays < 1)
            return string.Format(CultureInfo.CurrentCulture, _text.Get("continueSaveHoursAgo"), Math.Max(1, (int)delta.TotalHours));
        if (delta.TotalDays < 7)
            return string.Format(CultureInfo.CurrentCulture, _text.Get("continueSaveDaysAgo"), Math.Max(1, (int)delta.TotalDays));
        return local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    private void ContinueSaveButton_Click(object sender, RoutedEventArgs args)
    {
        if (_featuredContinueSave is not { } featured || !CanShowContinueSaveNow())
            return;
        LaunchWithSaveSlot(featured);
    }

    private void ContinueSaveButton_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Enter or VirtualKey.GamepadA or VirtualKey.Space)
        {
            args.Handled = true;
            ContinueSaveButton_Click(sender, new RoutedEventArgs());
        }
    }

    private void ContinueSaveMenuButton_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Enter or VirtualKey.GamepadA or VirtualKey.Space)
        {
            args.Handled = true;
            ContinueSaveMenuButton_Click(sender, new RoutedEventArgs());
        }
    }

    private void ContinueSaveMenuButton_Click(object sender, RoutedEventArgs args)
    {
        if (_continueSaveOptions.Count == 0 || !CanShowContinueSaveNow())
            return;

        PlayThemeSound("selected");
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedRight };

        foreach (ContinueSaveOption option in _continueSaveOptions.Take(6))
        {
            string title = FormatSaveSlotHeadline(option.Slot);
            string badge = FormatSaveSlotBadge(option.Slot);
            string rel = FormatSaveRelativeTime(option.Slot.Modified);
            string label = rel.Length > 0 ? $"{title}  ·  {badge} ({rel})" : $"{title}  ·  {badge}";

            var item = new MenuFlyoutItem
            {
                Text = label,
                Icon = new FontIcon
                {
                    Glyph = option.IsActive ? "\uE73E" : "\uE768",
                    FontFamily = _iconFontFamily,
                },
            };
            ContinueSaveOption captured = option;
            item.Click += (_, _) => LaunchWithSaveSlot(captured);
            menu.Items.Add(item);
        }

        menu.Items.Add(new MenuFlyoutSeparator());

        var manageItem = new MenuFlyoutItem
        {
            Text = _text.Get("continueSaveOpenManager"),
            Icon = new FontIcon
            {
                Glyph = "\uE8B7",
                FontFamily = LegacyIconFont,
                Tag = "KeepLegacyIconFont",
            },
        };
        manageItem.Click += (_, _) =>
            OpenSettingsCategory(PreferencesPane.SelectSavesCategory, ContinueSaveMenuButton, initialCategory: "savesSection");
        menu.Items.Add(manageItem);

        var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        menu.Opening += (_, _) =>
        {
            LauncherDialog.ApplyFlyoutPalette(menu, theme);
            ApplyIconFontToFlyout(ContinueSaveMenuButton);
        };
        menu.ShowAt(ContinueSaveMenuButton);
    }

    private void LaunchWithSaveSlot(ContinueSaveOption option)
    {
        string? repo = SelectedRepository;
        if (_closed || MainInteractionBlocked || !CanShowContinueSaveNow() || string.IsNullOrWhiteSpace(repo) ||
            !string.Equals(repo, _continueSaveRepo, StringComparison.OrdinalIgnoreCase) || !_continueSaveOptions.Contains(option))
            return;

        var settings = LauncherRuntime.Settings;
        if (!option.IsActive)
        {
            bool marked = LauncherSaves.TryMarkActiveSlot(
                settings, repo, option.RootDir, option.Slot.Id, () => LauncherRuntime.Save());
            if (!marked)
            {
                RefreshContinueSaveCard();
                return;
            }
            _featuredContinueSave = option with { IsActive = true };
            UpdateContinueSaveVisuals();
        }

        LaunchButton_Click(ContinueSaveButton, new RoutedEventArgs());
    }
}
