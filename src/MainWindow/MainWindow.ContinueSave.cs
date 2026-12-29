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
    private sealed record ContinueSaveContext(string Repo, string GameDir, int Profile, string Configured,
        string Active, string Pending)
    {
        internal static ContinueSaveContext Capture(LauncherSettings settings, string repo) => new(
            repo, settings.GameDir, settings.Saves.Profile, settings.Saves.Dir,
            LauncherSaves.ActiveSlotFor(settings, repo), LauncherSaves.PendingSlotSourceFor(settings, repo));
    }

    private readonly List<LauncherSaves.SlotChoice> _continueSaveOptions = [];
    private LauncherSaves.SlotChoice? _featuredContinueSave;
    private int _continueSaveScanVersion;
    private ContinueSaveContext? _continueSaveContext;
    private double ContinueSaveHeight => ContinueSaveCard.Visibility == Visibility.Visible
        ? ContinueSaveCard.ActualHeight + ContinueSaveCard.Margin.Bottom : 0;

    private void ApplyContinueSaveLocalization()
    {
        if (ContinueSaveButton is null)
            return;
        UpdateContinueSaveVisuals();
    }

    private void RefreshContinueSaveCard()
    {
        if (_closed || ContinueSaveCard is null)
            return;

        int scanVersion = ++_continueSaveScanVersion;
        string? repo = SelectedRepository;
        var context = CanShowContinueSaveNow() && !string.IsNullOrWhiteSpace(repo)
            ? ContinueSaveContext.Capture(LauncherRuntime.Settings, repo) : null;
        if (context is null || context != _continueSaveContext)
        {
            _continueSaveOptions.Clear();
            _featuredContinueSave = null;
            _continueSaveContext = context;
            ContinueSaveCard.Visibility = Visibility.Collapsed;
            _spatialCentersValid = false;
        }
        if (context is null) return;
        string label = context.Profile == 0 ? _text.Get("savesOriginal") :
            string.Format(_text.Get("savesProfile"), context.Profile);
        _ = Task.Run(() => ScanContinueSaveSlots(context, label))
            .ContinueWith(task =>
            {
                if (_closed || task.IsFaulted || task.IsCanceled)
                    return;
                var results = task.Result;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_closed || scanVersion != _continueSaveScanVersion ||
                        SelectedRepository != context.Repo ||
                        ContinueSaveContext.Capture(LauncherRuntime.Settings, context.Repo) != context)
                        return;
                    _continueSaveOptions.Clear();
                    _continueSaveOptions.AddRange(results);
                    _featuredContinueSave = results.FirstOrDefault();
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

    private static List<LauncherSaves.SlotChoice> ScanContinueSaveSlots(ContinueSaveContext context, string label)
    {
        try
        {
            var snapshot = new LauncherSettings
            {
                GameDir = context.GameDir, Ui = { SelectedRepo = context.Repo },
                Saves = { Profile = context.Profile, Dir = context.Configured },
            };
            // Other locations are recovery sources on the saves page. Never nominate one for Continue.
            return LauncherSaves.ReadSlotChoices(snapshot, context.Repo, label, context.Active, context.Pending,
                    discover: static () => [])
                .Slots.Where(s => !s.Ambiguous && s.Slot.SlotNumber is >= 0 and <= LauncherSaves.ManualSlotCount)
                .OrderByDescending(s => s.IsActive).ThenByDescending(s => s.Slot.Modified).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return [];
        }
    }

    private string ContinueSourceLabel(LauncherSaves.SlotChoice choice) =>
        _continueSaveOptions.Any(other => !ReferenceEquals(choice, other) &&
            string.Equals(other.Slot.Id, choice.Slot.Id, StringComparison.OrdinalIgnoreCase))
            ? $" · {choice.Label} · {choice.Slot.Provider}/{choice.Slot.User}" : string.Empty;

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
        ContinueSaveMeta.Text = (relativeTime.Length > 0 ? $"{relativeTime} · {slotLabel}" : slotLabel)
            + ContinueSourceLabel(featured);

        string fullTip = string.Format(CultureInfo.CurrentCulture, _text.Get("continueSaveButtonTooltip"), title, slotLabel);
        ToolTipService.SetToolTip(ContinueSaveButton, fullTip + ContinueSourceLabel(featured));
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
            return string.Format(CultureInfo.CurrentCulture, _text.Get("continueSaveSlotFormat"), LauncherSaves.ManualSlotLabel(num));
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

    private void LaunchWithSaveSlot(LauncherSaves.SlotChoice option)
    {
        string? repo = SelectedRepository;
        if (_closed || MainInteractionBlocked || !CanShowContinueSaveNow() || string.IsNullOrWhiteSpace(repo))
            return;

        var settings = LauncherRuntime.Settings;
        if (_continueSaveContext != ContinueSaveContext.Capture(settings, repo) ||
            !_continueSaveOptions.Contains(option) || !LauncherSaves.IsCurrentChoice(option))
        {
            RefreshContinueSaveCard();
            ShowLauncherNotice("saves.changed", _text.Get("savesHeading"), _text.Get("savesFolderChanged"));
            return;
        }
        if (!option.IsActive)
        {
            bool marked = LauncherSaves.TryMarkActiveSlot(
                settings, repo, option.RootDir, option.Slot.Id, () => LauncherRuntime.Save());
            if (!marked)
            {
                RefreshContinueSaveCard();
                return;
            }
            // Do not invent an active row that does not belong to this scan.
            // The next refresh reads the persisted source and current group.
        }

        LaunchButton_Click(ContinueSaveButton, new RoutedEventArgs());
    }
}
