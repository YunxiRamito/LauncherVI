using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

internal enum ModUpdatePhase { Idle, Queued, Active, Done, Failed }

public sealed partial class ModsPane
{
    private sealed record UpdateStatus(WorkshopModUpdate Update, ModUpdatePhase Phase, double Ratio, string Message);

    // The ledger is reloaded during each install. Retain the state across redraws, never the old controls.
    private readonly Dictionary<string, UpdateStatus> _updateStatus = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Action> _updateRowRefresh = new(StringComparer.OrdinalIgnoreCase);

    private static string UpdateRowKey(WorkshopInstalledRecord mod) =>
        $"{mod.Id}\0{mod.TargetRepo}\0{LauncherWorkshopRegistry.NormalizePath(mod.InstalledPath)}";

    internal void ShowUpdateProgress(WorkshopModUpdate update, ModUpdatePhase phase, double ratio, string message)
    {
        string key = UpdateRowKey(update.Installed);
        var status = new UpdateStatus(update, phase, ratio, message);
        if (phase == ModUpdatePhase.Idle) _updateStatus.Remove(key);
        else _updateStatus[key] = status;
        _updateRowRefresh.GetValueOrDefault(key)?.Invoke();
        if (phase != ModUpdatePhase.Done) return;

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(_updateStatus.GetValueOrDefault(key), status)) return;
            _updateStatus.Remove(key);
            if (IsLoaded) _updateRowRefresh.GetValueOrDefault(key)?.Invoke();
        };
        timer.Start();
    }

    private Action BindUpdateProgress(WorkshopInstalledRecord mod, string safeKey, StackPanel head, Button button)
    {
        if (mod.SourceType != "workshop")
        {
            button.Visibility = Visibility.Collapsed;
            return static () => { };
        }
        string key = UpdateRowKey(mod);
        ProgressBar? bar = null;
        TextBlock? error = null;
        if (ModMotionEnabled)
        {
            LauncherButtonMotion.AttachFade(button);
            head.ChildrenTransitions = new TransitionCollection { new AddDeleteThemeTransition() };
        }

        void Refresh()
        {
            var status = _updateStatus.GetValueOrDefault(key);
            bool available = HasUpdate(mod);
            if (status?.Phase == ModUpdatePhase.Failed && (!available || !status.Update.Matches(mod)))
            {
                _updateStatus.Remove(key);
                status = null;
            }
            var phase = status?.Phase ?? ModUpdatePhase.Idle;
            double ratio = status?.Ratio ?? 0;
            string label = phase switch
            {
                ModUpdatePhase.Queued => T("modsUpdateQueued", "排队中"),
                ModUpdatePhase.Active when ratio <= 0 => T("modsUpdatePreparing", "准备中"),
                ModUpdatePhase.Active when ratio >= 1 => T("modsUpdateInstalling", "安装中"),
                ModUpdatePhase.Active => $"{ratio:P0}",
                ModUpdatePhase.Done => T("modsUpdateDone", "已更新"),
                ModUpdatePhase.Failed => T("themeStoreRetry", "重试"),
                _ => T("workshopUpdate", "更新"),
            };
            button.Content = label;
            button.IsEnabled = available && phase is ModUpdatePhase.Idle or ModUpdatePhase.Failed;
            button.Visibility = available || status != null ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(button, $"{ModTitle(mod)} · {label}");

            if (phase == ModUpdatePhase.Active)
            {
                if (bar == null)
                {
                    bar = new ProgressBar { Maximum = 100, MinHeight = 4, Foreground = _accentBrush };
                    AutomationProperties.SetAutomationId(bar, "ModUpdateProgress_" + safeKey);
                    AutomationProperties.SetName(bar, ModTitle(mod));
                    head.Children.Add(bar);
                }
                bar.IsIndeterminate = ratio is <= 0 or >= 1;
                bar.Value = ratio * 100;
            }
            else if (bar != null)
            {
                head.Children.Remove(bar);
                bar = null;
            }

            if (phase == ModUpdatePhase.Failed && !string.IsNullOrWhiteSpace(status?.Message))
            {
                if (error == null)
                {
                    error = new TextBlock { FontSize = 12, Foreground = _accentBrush, TextWrapping = TextWrapping.Wrap,
                        MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
                    AutomationProperties.SetAutomationId(error, "ModUpdateError_" + safeKey);
                    head.Children.Add(error);
                }
                error.Text = status.Message;
                ToolTipService.SetToolTip(error, status.Message);
            }
            else if (error != null)
            {
                head.Children.Remove(error);
                error = null;
            }
        }

        _updateRowRefresh[key] = Refresh;
        return Refresh;
    }
}
