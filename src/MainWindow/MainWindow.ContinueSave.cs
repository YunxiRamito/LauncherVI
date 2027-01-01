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
    private readonly ContinueSave _continueSave = new();
    private LauncherSaves.SlotChoice? _featuredContinueSave => _continueSave.Options.FirstOrDefault();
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

        _ = _modules.Save.RunAsync("saves.continue", () => _continueSave.RefreshAsync(_settingsSession,
            () => !_closed && CanShowContinueSaveNow() ? SelectedRepository : null,
            profile => profile == 0 ? _text.Get("savesOriginal") : string.Format(_text.Get("savesProfile"), profile),
            () =>
            {
                ContinueSaveCard.Visibility = Visibility.Collapsed;
                _spatialCentersValid = false;
            }, UpdateContinueSaveVisuals, _modules.Save.Token));
    }

    private bool CanShowContinueSaveNow() => LaunchRequest.CanContinue(
        new(SelectedRepository, RepositoryPickerPanel.SelectedVersion), CustomRepositoryId,
        _launchInFlight || _inlineLaunchLoading || _launchLoadingScreenOpen || _settingsSession.Game.IsRunning,
        _settingsSession.Current, LaunchButtonNeedsGameDirectory,
        (repo, version) => BlockedLaunchVersion(repo, version) != null);

    private string ContinueSourceLabel(LauncherSaves.SlotChoice choice) =>
        _continueSave.Options.Any(other => !ReferenceEquals(choice, other) &&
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

        var result = _continueSave.Select(_settingsSession, repo, option);
        if (result != ContinueSave.Selection.Ready)
        {
            RefreshContinueSaveCard();
            if (result == ContinueSave.Selection.Stale)
                ShowLauncherNotice("saves.changed", _text.Get("savesHeading"), _text.Get("savesFolderChanged"));
            return;
        }

        LaunchButton_Click(ContinueSaveButton, new RoutedEventArgs());
    }
}
