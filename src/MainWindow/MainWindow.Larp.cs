using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml.Controls;
using Choice = LauncherVI.NvidiaLaunchProfile.Choice;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private Task PrepareLarpShaderHeapAsync(string exe, IReadOnlyList<string> args, string workdir, CancellationToken token,
        string? repo = null, LauncherJob? job = null, bool interactive = true) =>
        NvidiaLaunchProfile.PrepareAsync(exe, args, workdir, repo, job, _settingsSession, () => !_closed,
            interactive ? ShowNvidiaProfilePromptAsync : null, ShowNvidiaNotice, token);

    private void ShowNvidiaNotice(NvidiaLaunchProfile.Notice notice, string detail)
    {
        switch (notice)
        {
            case NvidiaLaunchProfile.Notice.Applied:
                ShowLauncherNotice("nvidia.success", _text.Get("nvidiaProfileTitle"), _text.Get("nvidiaProfileAppliedNotice"));
                break;
            case NvidiaLaunchProfile.Notice.Failed:
                ShowLauncherNotice("nvidia.failure", _text.Get("nvidiaProfileTitle"),
                    string.Format(CultureInfo.CurrentCulture, _text.Get("nvidiaProfileFailedFormat"), detail));
                break;
            case NvidiaLaunchProfile.Notice.SaveFailed:
                ShowLauncherNotice("settings.save", _text.Get("settings"), _text.Get("updatePreferenceSaveFailed"));
                break;
        }
    }

    private async Task<Choice> ShowNvidiaProfilePromptAsync(CancellationToken token)
    {
        if (_closed || _errorDialogOpen || Root.XamlRoot is not { } xamlRoot)
            return Choice.Skip;

        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);

        var dialog = LauncherDialog.Create(
            xamlRoot,
            theme,
            _text.Get("nvidiaProfilePromptTitle"),
            LauncherDialog.Text(_text.Get("nvidiaProfilePromptBody"), theme),
            primaryButtonText: _text.Get("nvidiaProfileApplyAdmin"),
            secondaryButtonText: _text.Get("nvidiaProfileContinueAnyway"),
            closeButtonText: _text.Get("nvidiaProfileDontAskAgain"),
            defaultButton: ContentDialogButton.Primary);
        AttachDialogBackSound(dialog);

        ContentDialogResult result;
        bool dialogOpen = true;
        void HideIfOpen()
        {
            if (!dialogOpen)
                return;
            try
            {
                dialog.Hide();
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                // Window or dialog may already be tearing down.
            }
        }

        using var dismiss = token.Register(() =>
        {
            if (DispatcherQueue.HasThreadAccess)
                HideIfOpen();
            else
                DispatcherQueue.TryEnqueue(HideIfOpen);
        });
        using var dialogScope = EnterPreLaunchDialogScope();
        _errorDialogOpen = true;
        try
        {
            var shown = await LauncherDialog.TryShowSerializedAsync(dialog, "ui");
            if (shown is not { } dialogResult)
                return Choice.Skip;
            result = dialogResult;
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException
                                          or System.Runtime.InteropServices.COMException)
        {
            LauncherLog.Write("ui", $"NVIDIA 着色器缓存提醒弹窗失败：{error.Message}");
            return Choice.Skip;
        }
        finally
        {
            dialogOpen = false;
            _errorDialogOpen = false;
        }
        token.ThrowIfCancellationRequested();

        return result switch
        {
            ContentDialogResult.Primary => Choice.Apply,
            ContentDialogResult.None => Choice.Dismiss,
            _ => Choice.Skip
        };
    }
}
