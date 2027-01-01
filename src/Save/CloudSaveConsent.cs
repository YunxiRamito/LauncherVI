using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

internal static class CloudSaveConsent
{
    internal static bool ShouldAsk(long? owner) => owner is null;
    internal static bool IsEnabled(long? owner, long uid) => uid > 0 && owner == uid;

    internal static bool Commit(WindowSettings settings, long? expected, long owner) =>
        settings.TryCommit(draft =>
        {
            if (settings.Current.Saves.CloudBackupOwner != expected || draft.Saves.CloudBackupOwner != expected)
                return false;
            draft.Saves.CloudBackupOwner = owner;
            return true;
        }, (live, saved) => live.Saves.CloudBackupOwner = saved.Saves.CloudBackupOwner);

    internal static ContentDialog Create(XamlRoot root, LauncherDialogTheme theme, LauncherText text, bool loggedIn)
    {
        var dialog = LauncherDialog.Create(root, theme, text.Get("savesCloudAsk"),
            LauncherDialog.Scroll(LauncherDialog.Text(text.Get("savesCloudAskBody"), theme)),
            primaryButtonText: text.Get(loggedIn ? "savesCloudEnable" : "savesCloudSignInEnable"),
            secondaryButtonText: text.Get("savesCloudDecline"), closeButtonText: text.Get("savesCloudLater"),
            defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "SavesCloudFirstLaunch");
        return dialog;
    }

    internal static ContentDialog CreateConflict(XamlRoot root, LauncherDialogTheme theme, LauncherText text,
        CloudSaveConflict conflict)
    {
        string ManualSlot(int number) => string.Format(text.Get("savesSlotManualBadgeFormat"),
            LauncherSaves.ManualSlotLabel(number));

        StackPanel Summary(string id, string label, SaveSlot slot, string hash)
        {
            string badge = !slot.IsAutosave && slot.SlotNumber is int number
                ? ManualSlot(number) : text.Get("savesSlotAutosaveBadge");
            string title = slot.CleanTitle is { Length: > 0 } name ? name : text.Get("savesSlotUnnamed");
            var heading = LauncherDialog.Text($"{label} · {badge}", theme, fontSize: 14);
            heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var section = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    heading,
                    LauncherDialog.Text(title, theme, fontSize: 14),
                    LauncherDialog.Text($"{slot.ModifiedLabel} · {slot.SizeLabel} · SHA-256 {hash[..12]}", theme, fontSize: 12),
                },
            };
            AutomationProperties.SetAutomationId(section, id);
            AutomationProperties.SetLabeledBy(section, heading);
            return section;
        }

        string TargetDescription()
        {
            if (conflict.Target is not int target)
                return text.Get(conflict.Native ? "savesCloudCnfBlocked" : "savesCloudNoTarget");
            if (conflict.Native)
                return string.Format(text.Get(conflict.Local is null ? "savesCloudCnfEmpty" : "savesCloudCnfOverwrite"),
                    target == LauncherSaves.ManualSlotCount ? text.Get("savesSlotAutosaveBadge") : ManualSlot(target));
            return string.Format(text.Get(target == conflict.Local?.SlotNumber ? "savesCloudOverwrite" : "savesCloudUseEmpty"),
                LauncherSaves.ManualSlotLabel(target));
        }

        var destination = LauncherDialog.Text(TargetDescription(), theme, fontSize: 14);
        AutomationProperties.SetAutomationId(destination, "SavesCloudTarget");
        FrameworkElement local;
        if (conflict.Local is { } slot && conflict.LocalHash is { } digest)
            local = Summary("SavesCloudLocal", text.Get("savesCloudLocal"), slot, digest);
        else
        {
            local = LauncherDialog.Text(text.Get("savesCloudCnfNoLocal"), theme, fontSize: 14);
            AutomationProperties.SetAutomationId(local, "SavesCloudLocal");
        }
        var remote = Summary("SavesCloudRemote", text.Get("savesCloudRemote"), conflict.Cloud, conflict.CloudHash);
        remote.Children.Add(LauncherDialog.Text(string.Format(text.Get("savesCloudBackupTime"),
            conflict.UploadedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")), theme, fontSize: 12));
        var body = new StackPanel
        {
            Spacing = 16,
            Children =
            {
                local,
                remote,
                destination,
            },
        };
        var dialog = LauncherDialog.Create(root, theme, text.Get("savesCloudConflict"), LauncherDialog.Scroll(body),
            primaryButtonText: conflict.Target.HasValue ? text.Get("savesCloudUseRemote") : null,
            closeButtonText: text.Get("savesCloudKeepLocal"), defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "SavesCloudConflict");
        return dialog;
    }
}
