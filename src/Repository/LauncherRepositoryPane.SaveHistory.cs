using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class LauncherRepositoryPane
{
    private sealed record SaveHistoryEntry(LauncherSaves.BackupHistoryEntry Archive, LauncherSettings Snapshot,
        int Generation)
    {
        internal string File => Archive.File;
    }

    private const int SaveHistoryPageSize = 12;
    private readonly List<Control> _saveHistoryStops = [];
    private CancellationTokenSource? _historyRead;
    private int _historyGeneration;

    private void SetSaveHistoryEnabled(bool ready)
    {
        foreach (var control in _saveHistoryStops) control.IsEnabled = ready;
    }

    private void RefreshSaveHistory(bool visible)
    {
        _historyRead?.Cancel();
        ++_historyGeneration;
        _saveHistoryStops.Clear();
        SaveBackupHistory.Children.Clear();
        if (visible && SavePageVisible) _ = LoadSaveHistoryAsync(SaveHistoryPageSize);
    }

    private async Task LoadSaveHistoryAsync(int limit)
    {
        using var read = new CancellationTokenSource();
        _historyRead = read;
        var snapshot = SaveSnapshot(_access.Current);
        int view = _saveViewGeneration;
        int generation = _historyGeneration;
        bool Current() => !read.IsCancellationRequested && generation == _historyGeneration &&
            IsCurrentSaveView(view) && SameSaveContext(snapshot);

        var loading = HistoryText(Loc("savesHistoryLoading", "正在读取备份…"));
        SaveBackupHistory.Children.Add(loading);
        try
        {
            var (rows, more) = await Task.Run(() =>
                LauncherSaves.ReadBackupHistory(snapshot, limit, read.Token), read.Token);
            if (!Current()) return;
            int previous = _saveHistoryStops.Count;
            SaveBackupHistory.Children.Clear();
            _saveHistoryStops.Clear();
            if (rows.Count == 0)
                SaveBackupHistory.Children.Add(HistoryText(Loc("savesHistoryEmpty", "暂无备份。首次备份后，记录会显示在这里。")));

            DateTime? day = null;
            foreach (var archive in rows)
            {
                DateTime local = archive.WrittenUtc.ToLocalTime();
                if (local.Date != day)
                {
                    day = local.Date;
                    var header = HistoryText(local.ToString("d", CultureInfo.CurrentCulture), heading: true);
                    header.Margin = new Thickness(0, 12, 0, 4);
                    SaveBackupHistory.Children.Add(header);
                }
                AddSaveHistoryRow(new(archive, snapshot, generation), local);
            }

            if (more)
            {
                var next = HistoryButton(Loc("savesHistoryMore", "显示更多备份"), "SavesHistoryMore");
                next.HorizontalAlignment = HorizontalAlignment.Center;
                next.Margin = new Thickness(0, 8, 0, 0);
                next.Click += (_, _) =>
                {
                    if (!Current() || _historyRead != null || _savesBusy || _readingSlots) return;
                    _saveHistoryStops.Remove(next);
                    SaveBackupHistory.Children.Remove(next);
                    _ = LoadSaveHistoryAsync(limit + SaveHistoryPageSize);
                };
                SaveBackupHistory.Children.Add(next);
            }
            SetSaveHistoryEnabled(!_readingSlots && !_savesBusy && SaveRowsCurrent);
            if (limit > SaveHistoryPageSize && _saveHistoryStops.Count > previous)
                _saveHistoryStops[previous].Focus(FocusState.Programmatic);
            if (!_reduceMotion && !IsHighContrastPalette() && limit == SaveHistoryPageSize)
            {
                var motion = new TranslateTransform();
                SaveBackupHistory.RenderTransform = motion;
                AnimatePair(SaveBackupHistory, motion, 0, 1, 4, 0, 0, 167);
            }
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error) when (IsFolderError(error))
        {
            if (Current())
                SaveBackupHistory.Children.Add(HistoryText(Loc("savesHistoryUnavailable",
                    "无法读取备份位置，请检查目录和访问权限后刷新。")));
        }
        finally
        {
            if (ReferenceEquals(_historyRead, read))
            {
                _historyRead = null;
                if (loading.Parent == SaveBackupHistory) SaveBackupHistory.Children.Remove(loading);
            }
        }
    }

    private TextBlock HistoryText(string text, bool heading = false) => new()
    {
        Text = text, FontSize = heading ? 14 : 12,
        FontWeight = heading ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        Foreground = heading ? _textBrush : _mutedBrush, TextWrapping = TextWrapping.Wrap,
    };

    private Button HistoryButton(string label, string id)
    {
        var button = new Button
        {
            Content = label, Style = (Style)Resources["SavesSecondaryButtonStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        SetFocusBrushes(button, _accentBrush, _accentSoftBrush);
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, label);
        LauncherCornerStyle.Sweep(button);
        _saveHistoryStops.Add(button);
        return button;
    }

    private string HistoryLabel(string file)
    {
        if (file.EndsWith("-before-import.zip", StringComparison.OrdinalIgnoreCase))
            return Loc("savesHistoryBeforeImport", "导入前备份");
        if (file.EndsWith("-before-activate.zip", StringComparison.OrdinalIgnoreCase))
            return Loc("savesHistoryBeforeActivate", "切换存档前备份");
        if (file.EndsWith("-before-restore.zip", StringComparison.OrdinalIgnoreCase))
            return Loc("savesHistoryBeforeRestore", "还原前备份");
        if (file.EndsWith("-before-delete.zip", StringComparison.OrdinalIgnoreCase))
            return Loc("savesHistoryBeforeDelete", "删除前备份");
        return Loc("savesHistoryBackup", "本机备份");
    }

    private void AddSaveHistoryRow(SaveHistoryEntry entry, DateTime local)
    {
        var archive = entry.Archive;
        var info = archive.Info;
        var grid = new Grid { ColumnSpacing = 12, MinHeight = 48 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        string title = $"{local.ToString("T", CultureInfo.CurrentCulture)}  ·  {HistoryLabel(entry.File)}";
        if (info.Status == "cnf") title = "CNF · " + title;
        string status = info.Status switch
        {
            "ok" or "cnf" => string.Format(CultureInfo.CurrentCulture, Loc("savesHistorySlots", "{0} 个槽位"), info.SlotCount),
            "multiple_roots" => Loc("savesHistoryMultiRoot", "包含多个目录，请使用导入功能"),
            "empty" or "no_save_slots" => Loc("savesHistoryNoSlots", "未找到有效存档"),
            _ => Loc("savesHistoryInvalid", "备份损坏或无法读取"),
        };
        var content = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(HistoryText(title, heading: true));
        content.Children.Add(HistoryText($"{status}  ·  {LauncherPaths.FormatBytes(archive.Bytes)}"));
        ToolTipService.SetToolTip(content, Path.GetFileName(entry.File));
        grid.Children.Add(content);
        if (info.Status == (CnfSaveView ? "cnf" : "ok"))
        {
            var restore = HistoryButton(Loc("savesHistoryRestore", "还原"),
                $"SavesHistoryRestore_{archive.WrittenUtc.Ticks}_{_saveHistoryStops.Count}");
            AutomationProperties.SetName(restore, $"{restore.Content} · {local:d} · {title} · {status}");
            restore.Click += async (_, _) => await RestoreHistoryEntryAsync(entry);
            Grid.SetColumn(restore, 1);
            grid.Children.Add(restore);
        }
        var row = new Border
        {
            Child = grid, Style = (Style)Resources["RepositoryCardStyle"],
            Padding = new Thickness(16, 8, 16, 8),
        };
        LauncherCornerStyle.Sweep(row);
        SaveBackupHistory.Children.Add(row);
    }

    private bool HistoryMatches(SaveHistoryEntry history, LauncherSaves.BackupInfo info, LauncherSettings settings) =>
        history.Generation == _historyGeneration && SameSaveContext(history.Snapshot) &&
        LauncherSaves.MatchesBackupHistory(history.Archive, info, settings);

    private async Task RestoreHistoryEntryAsync(SaveHistoryEntry entry)
    {
        if (!SavePageVisible || _savesBusy || _readingSlots || entry.Generation != _historyGeneration) return;
        try
        {
            if (HistoryMatches(entry, entry.Archive.Info, _access.Current))
            {
                // Pin the same ZIP from the confirmation preview through extraction.
                // The shared restore flow takes care of the pre-restore backup and selection reset.
                using var source = File.OpenRead(entry.File);
                await RestoreSavesAsync(entry);
                return;
            }
        }
        catch (Exception error) when (IsFolderError(error))
        {
            if (entry.Generation != _historyGeneration || !SavePageVisible) return;
        }
        ShowSavesNotice("savesFolderChanged");
        RefreshSaveHistory(_saveTab == SaveTab.History);
    }
}
