using LauncherVI;
using LauncherVI.Engine;

internal static class PreflightChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        string root = Path.Combine(LauncherPaths.DataDir, "preflight-" + Guid.NewGuid().ToString("N"));
        string nested = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        string executable = Path.Combine(nested, LauncherGameAssets.ScarlettExecutable);
        File.WriteAllText(executable, "");
        foreach (var name in LauncherGameAssets.Archives) File.WriteAllText(Path.Combine(nested, name), "");
        var settings = new LauncherSettings { GameDir = root };
        string? selected = null;
        int reads = 0;
        var stale = new GamePreflight(() => ++reads == 1 ? settings : new LauncherSettings(),
            () => executable, value => { selected = value; return true; }, key => key);
        await stale.ResolveNestedGameDirectoryAsync(default);
        check(selected is null && reads == 2, "discard stale nested directory");
        var probe = new GamePreflight(() => settings, () => executable, value => { selected = value; return true; }, key => key);
        try { await probe.ResolveNestedGameDirectoryAsync(new CancellationToken(true)); }
        catch (OperationCanceledException) { }
        check(selected is null, "cancelled nested probe cannot publish");
        var denied = new GamePreflight(() => settings, () => executable, _ => false, key => key);
        try
        {
            await denied.ResolveNestedGameDirectoryAsync(default);
            check(false, "nested path requires persistence");
        }
        catch (IOException error) { check(error.Message == "updatePreferenceSaveFailed", "nested write failure reported"); }
        await probe.ResolveNestedGameDirectoryAsync(default, current: () => { settings.GameDir = nested; return true; });
        check(selected == null, "reentrant path change must invalidate nested result");
        settings.GameDir = root;
        var original = settings;
        await probe.ResolveNestedGameDirectoryAsync(default, current: () => { settings = new() { GameDir = root }; return true; });
        check(selected == null, "replacement during current check cannot receive stale directory");
        settings = original;
        int checks = 0;
        var obsolete = await probe.ResolveNestedGameDirectoryAsync(default, current: () => { checks++; return false; });
        check(checks == 1 && obsolete is null && selected is null, "repository changed before nested path write");
        try
        {
            await probe.CheckAsync(new LauncherJob(), true, default, () => false);
            check(false, "obsolete game preflight must stop");
        }
        catch (OperationCanceledException) { check(selected is null, "obsolete launch never writes game directory"); }
        await probe.ResolveNestedGameDirectoryAsync(default);
        check(selected == nested, "complete nested game detected");
        settings.GameDir = nested;
        foreach (var name in LauncherGameAssets.Archives) File.Delete(Path.Combine(nested, name));
        var job = new LauncherJob();
        check(await probe.CheckAsync(job, false, default) is null, "contract without external game skips archives");
        settings.Params.ExtraSets.Add(new() { Name = "DARNER_ARCHIVE_CHECK", Value = "0", Enabled = false });
        check(await probe.CheckAsync(job, true, default) is { Operation: "ArchivesEmpty" }, "disabled override does not skip missing archives");
        int validations = 0;
        try
        {
            await probe.CheckAsync(job, true, default, () => ++validations == 1);
            check(false, "withdrawn archive request returned stale result");
        }
        catch (OperationCanceledException) { check(true, "withdrawn archive result rejected"); }
        settings.Params.ExtraSets[0].Enabled = true;
        foreach (var required in new[] { true, false })
        {
            try
            {
                await probe.CheckAsync(job, required, new CancellationToken(true));
                check(false, "cancelled exemption accepted");
            }
            catch (OperationCanceledException) { check(true, "cancelled exemption rejected"); }
        }
        check(await probe.CheckAsync(job, true, default) is null, "explicit archive exemption preserved");
    }
}
