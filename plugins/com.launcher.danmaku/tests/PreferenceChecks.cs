using LauncherVI.Plugins;

namespace LauncherV.Danmaku;

internal static class PreferenceChecks
{
    private sealed class Clock : TimeProvider
    {
        internal long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    internal static async Task RunAsync(IPluginLog log, Action<bool, string> check)
    {
        var clock = new Clock();
        var actions = new DanmakuActions();
        var hub = new DanmakuPreferenceHub(actions, log, clock);
        Task Tick(bool open = false) => hub.RefreshOnPresenceAsync(open, CancellationToken.None);
        await Tick();
        for (clock.Seconds = 20; clock.Seconds < 120; clock.Seconds += 20)
            await Tick();
        check(actions.Reads == 1, "idle presence does not poll preferences every 20s");
        await Tick();
        check(actions.Reads == 2, "idle checks after two minutes");
        clock.Seconds += 20;
        await Tick(open: true);
        check(actions.Reads == 3, "visible style panel keeps up with account edits");
        clock.Seconds += 14;
        await hub.RefreshBeforeSendAsync();
        check(actions.Reads == 3, "a fresh read is reused before sending");
        clock.Seconds++;
        await hub.RefreshBeforeSendAsync();
        check(actions.Reads == 4, "sending rechecks a 15s old preference");
        await hub.GetAsync(force: true);
        check(actions.Reads == 5, "opening the style panel forces a read");
        actions.Offline = true;
        check((await hub.SaveAsync("blue", null)).Queued, "offline save remains queued");
        clock.Seconds += 20;
        actions.Offline = false;
        await Tick();
        check(actions.Writes == 2 && actions.Reads == 5 && !hub.HasPendingWrite &&
            hub.Snapshot?.SelectedColor == "blue", "next heartbeat flushes without a redundant GET");
        hub.Invalidate("new user");
        await Tick();
        check(actions.Reads == 6 && hub.Snapshot?.SelectedColor == "mint", "cache does not cross logins");
        actions.IsSignedIn = false;
        clock.Seconds += 120;
        await Tick();
        check(actions.Reads == 6, "no anonymous preference requests");
    }
}

internal sealed class DanmakuActions
{
    internal bool IsSignedIn = true;
    internal bool Offline;
    internal int Reads, Writes;

    internal Task<DanmakuPreferencesResult> GetPreferencesAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Reads++;
        return Task.FromResult(new DanmakuPreferencesResult(true, [], [], [], "mint", null, ""));
    }

    internal Task<DanmakuPreferencesSaveResult> SavePreferencesAsync(
        string color, IReadOnlyList<string>? tags, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Writes++;
        return Task.FromResult(new DanmakuPreferencesSaveResult(!Offline, "")
            { Retryable = Offline, SavedColor = color, SavedRankTags = tags });
    }
}

internal sealed record DanmakuPreferencesResult(bool Ok, IReadOnlyList<string> Colors,
    IReadOnlyList<string> RankTags, IReadOnlyList<string> Bundles, string SelectedColor,
    IReadOnlyList<string>? SelectedRankTags, string Detail);
internal sealed record DanmakuPreferencesSaveResult(bool Ok, string Detail,
    bool Retryable = false, bool Queued = false, string SavedColor = "", IReadOnlyList<string>? SavedRankTags = null);
