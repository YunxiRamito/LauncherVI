using System.Text.Json;
using LauncherVI;
using LauncherVI.Engine;

if (args.Contains("--cloud-saves-only"))
{
    CloudSaveChecks.RunAsync().GetAwaiter().GetResult();
    return 0;
}

AvatarChecks.RunAsync().GetAwaiter().GetResult();
SignInFlowChecks.RunAsync().GetAwaiter().GetResult();
PreferenceChecks.RunAsync().GetAwaiter().GetResult();
if (args.Contains("--preferences-only")) return 0;
CloudSaveChecks.RunAsync().GetAwaiter().GetResult();
RenewalChecks.RunAsync().GetAwaiter().GetResult();
int passed = 0;
int failed = 0;

void Check(string name, Action body)
{
    try
    {
        body();
        Console.WriteLine($"PASS  {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"FAIL  {name}: {ex.Message}");
        failed++;
    }
}

void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

Check("Window grants follow renewal but never cross login boundaries", () =>
{
    var profile = new LauncherAccount("name", "", "", []) { Uid = 11 };
    var current = new LauncherSessionState.Snapshot(11, "first", null);
    var first = current;
    bool disabled = false;
    var identity = new WindowAccount(() => current, _ => disabled ? null : current.Token, (_, _, _) => true,
        (_, _, _) => throw new Exception(), TimeSpan.FromHours(1));
    var guestDownload = identity.ForDownload();
    if (identity.CanEdit || !identity.Bind(profile, first) || !identity.NeedsRenewal) throw new Exception("binding");
    var download = identity.ForDownload();
    current = new(11, "renewed", DateTimeOffset.UtcNow.AddHours(4), first.Login);
    if (!identity.CanEdit || identity.NeedsRenewal || identity.TokenFor(first) != "renewed" ||
        identity.Expire(first, profile)) throw new Exception("renewal");
    if (!identity.ApplyPreferences(first.Login, new("style"), ["one"], ["one", "two"]) ||
        !identity.ApplyPreferences(first.Login, null, null) || identity.Profile?.DanmakuStyle?.Id != "style" ||
        identity.Profile.RankTags.Length != 2 || identity.WornRankTags != null) throw new Exception("renewed preferences");
    if (guestDownload() != null || download() != "renewed" || !identity.SignedIn) throw new Exception("download login");
    disabled = true;
    if (download() != null || identity.SignedIn) throw new Exception("disabled account");
    disabled = false;
    current = new(11, "second", null);
    if (identity.Active != null || identity.TokenFor(first) != null || identity.Bind(profile, first))
        throw new Exception("replacement");
    if (!identity.Bind(profile, current) || download() != null) throw new Exception("download crossed login");
    if (identity.ApplyPreferences(first.Login, null, ["late"]) || identity.Remember(profile) ||
        identity.Profile != profile || identity.WornRankTags != null) throw new Exception("late profile");
    var activeDownload = identity.ForDownload();
    identity.Clear();
    if (activeDownload() != null || identity.SignedIn) throw new Exception("late download after logout");
    current = new(22, "other", null);
    if (identity.Bind(profile, current)) throw new Exception("foreign account");
    current = new(11, null, null);
    if (!identity.Bind(profile, current) || identity.CanEdit || identity.NeedsRenewal) throw new Exception("read-only");
    identity.Clear();
    if (identity.Active != null || identity.Profile != null || identity.Remembered != null) throw new Exception("signed out");
    if (!identity.Remember(profile) || !identity.Bind(profile, current) || identity.Remembered != null ||
        !identity.Expire(current, profile) || identity.Profile != null || identity.Remembered != profile ||
        identity.Active != null) throw new Exception("profile expiration");
    identity.Clear();
});

Check("Window profile access is revoked on same-UID relogin without touching the new window", () =>
{
    var profile = new LauncherAccount("test", "", "", []) { Uid = 42 };
    var login = new LauncherSessionState.Snapshot(42, "old", null);
    WindowAccount Window() => new(() => login, _ => login.Token, (_, _, _) => false,
        (_, _, _) => throw new Exception(), TimeSpan.FromHours(1));
    var old = Window();
    var fresh = Window();
    if (!old.Bind(profile, login) || old.DisplayedUid(profile) != 42) throw new Exception("initial");
    login = new(42, "fresh", null);
    if (!fresh.Bind(profile, login) || old.DisplayedUid(profile) != null) throw new Exception("stale");
    old.Clear();
    if (fresh.DisplayedUid(profile) != 42 || fresh.DisplayedUid(null) != null ||
        fresh.DisplayedUid(profile with { Uid = 7 }) != null) throw new Exception("cross-window access");
});

Check("Loopback authorization responds once with a close-only page and preserves refusal/invalid handling",
    () => SignInCallbackChecks.RunAsync().GetAwaiter().GetResult());
var one = new LauncherAccount("one", "One", "", []) { Uid = 1 };
var two = new LauncherAccount("two", "Two", "", []) { Uid = 2 };
var expiry = DateTimeOffset.UtcNow.AddHours(1);
var first = new LauncherStoredSession("first", one, expiry);

Check("Sign-out rejects both successful and rejected renewals that arrive later", () =>
{
    LauncherStoredSession? disk = null;
    var state = new LauncherSessionState(value => disk = value);
    var pending = state.Activate(state.Current, first, restoring: false)!;
    Assert(state.SignOut(pending) == "first", "Explicit sign-out should revoke the captured credential");
    Assert(!state.TryRenew(pending, one, "late", expiry), "Late response restored a logged out session");
    Assert(!state.TryExpire(pending, one, "rejected"), "Late rejection restored the cleared profile");
    Assert(state.Activate(pending, first, restoring: false) is null, "Old login callback was accepted");
    Assert(disk is null && state.Current.Token is null, "Logged out session was rewritten");
});

Check("Switching accounts or signing back into the same UID invalidates all older requests", () =>
{
    foreach (var next in new[] { one, two })
    {
        LauncherStoredSession? disk = null;
        var state = new LauncherSessionState(value => disk = value);
        var pending = state.Activate(state.Current, first, restoring: false)!;
        var second = new LauncherStoredSession("second", next, expiry);
        var current = state.Activate(pending, second, restoring: false)!;
        Assert(!current.SameLogin(pending), "A new login reused the prior identity");
        Assert(state.TokenFor(pending) is null && state.TokenFor(current) == "second",
            "A retry from an old request could use the next account's credential");
        Assert(!state.TryRenew(pending, one, "late", expiry), "Old renewal replaced the current login");
        Assert(!state.TryExpire(pending, one, "rejected"), "Old rejection cleared the new login");
        Assert(state.SignOut(pending) is null, "Old sign-out revoked the new login");
        Assert(disk == second && state.Current == current, "Old request overwrote the new profile");
    }
});

Check("Only the first concurrent renewal commits and sign-out revokes that newest token", () =>
{
    var writes = new List<LauncherStoredSession?>();
    var state = new LauncherSessionState(writes.Add);
    var pending = state.Activate(state.Current, first, restoring: true)!;
    Assert(writes.Count == 0, "Restoring a saved login rewrote its file");
    Assert(!state.TryRenew(pending, two, "wrong", expiry), "Unexpected profile UID accepted");
    Assert(!state.TryExpire(pending, two, "rejected"), "Unexpected profile UID cleared a valid login");
    int committed = 0;
    Parallel.For(0, 12, i =>
    {
        if (state.TryRenew(pending, one, $"fresh-{i}", expiry.AddHours(1)))
            Interlocked.Increment(ref committed);
    });
    var fresh = state.Current;
    Assert(committed == 1 && fresh != pending && fresh.SameLogin(pending), "Wrong renewal winner count");
    Assert(writes.Count == 1 && writes[0]?.Token == fresh.Token && fresh.ExpiresAt == expiry.AddHours(1),
        "Memory and disk must have the same winning credential");
    Assert(!state.TryExpire(pending, one, "rejected"), "A stale 401 expired a renewed token");
    Assert(state.TokenFor(pending) == fresh.Token, "Request cannot follow a same-login renewal");
    Assert(state.SignOut(pending) == fresh.Token && writes is [_, null], "Sign-out failed to clear the winning token");
    Assert(state.TokenFor(pending) is null && state.TokenFor(fresh) is null, "Stale client still carries a credential");
});

Check("A current rejection clears the token and preserves only the remembered profile", () =>
{
    LauncherStoredSession? disk = null;
    var state = new LauncherSessionState(value => disk = value);
    var pending = state.Activate(state.Current, first, restoring: false)!;
    Assert(state.TryExpire(pending, one, "rejected"), "Current rejection was ignored");
    Assert(disk is { Token: null, ExpiresAt: null, TokenClearedReason: "rejected" } && disk.Profile == one,
        "Profile was discarded or token retained");
    Assert(!state.Current.SameLogin(pending) && state.Current.Token is null, "Expired login remained active");
    Assert(!state.TryRenew(pending, one, "late", expiry), "Late renewal revived an expired login");
});

if (args.Contains("--callback-only"))
    return failed == 0 ? 0 : 1;

var sampleProfile = new LauncherAccount("ramito", "Love Eliene 4Ever", "", ["vice-city"]) { Uid = 5261314 };
string tempRoot = Path.Combine(Path.GetTempPath(), "lvi-account-session-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempRoot);

try
{
    Check("Reopening local storage after sign-out cannot restore a stale renewal", () =>
    {
        string path = Path.Combine(tempRoot, "renewal-race.bin");
        var state = new LauncherSessionState(value =>
        {
            if (value is null) LauncherAccountSession.ClearAt(path);
            else LauncherAccountSession.SaveTo(path, value.Token, value.Profile, value.ExpiresAt, value.TokenClearedReason);
        });
        var pending = state.Activate(state.Current, first, restoring: false)!;
        Assert(LauncherAccountSession.LoadFrom(path)?.Token == "first", "Isolated credential not saved");
        state.SignOut(pending);
        Assert(!state.TryRenew(pending, one, "late", expiry), "Renewal raced past logout");
        Assert(LauncherAccountSession.LoadFrom(path) is null, "Primary or backup was recreated after logout");
    });

    Check("LauncherStoredSession JSON backward compatibility (missing TokenClearedReason -> null)", () =>
    {
        const string legacyJson = """{"token":"abc123","profile":{"username":"ramito","nickname":"Love Eliene 4Ever","avatar":"","rankTags":["vice-city"],"uid":5261314},"expiresAt":"2026-12-12T00:00:00Z"}""";
        var parsed = JsonSerializer.Deserialize<LauncherStoredSession>(legacyJson, LauncherData.Json);
        Assert(parsed is not null, "Legacy JSON failed to deserialize");
        Assert(parsed!.Token == "abc123", "Legacy token mismatch");
        Assert(parsed.Profile.Uid == 5261314, "Legacy profile UID mismatch");
        Assert(parsed.TokenClearedReason is null, "Legacy TokenClearedReason should default to null");
    });

    Check("LauncherAccountSession persists TokenClearedReason, writes .bak only for valid tokens, and recovers from .bak", () =>
    {
        string primary = Path.Combine(tempRoot, "account-session.bin");
        string backup = LauncherAccountSession.BackupPathFor(primary);
        var exp = DateTimeOffset.UtcNow.AddHours(10);

        LauncherAccountSession.SaveTo(primary, "valid-token-1234567890", sampleProfile, exp);
        Assert(File.Exists(primary), "Primary session file was not written");
        Assert(File.Exists(backup), "Backup .bak file was not written for valid token");

        var loaded = LauncherAccountSession.LoadFrom(primary);
        Assert(loaded?.Token == "valid-token-1234567890", "Loaded token mismatch");
        Assert(loaded!.TokenClearedReason is null, "Valid session should have null TokenClearedReason");

        // Corrupt primary file -> should recover from .bak
        File.WriteAllBytes(primary, [0x01, 0x02, 0x03, 0x04]);
        var recovered = LauncherAccountSession.LoadFrom(primary);
        Assert(recovered?.Token == "valid-token-1234567890", "Failed to recover valid session from .bak");

        // Save cleared token with reason -> primary stores reason, .bak is NOT overwritten with null token
        LauncherAccountSession.SaveTo(primary, null, sampleProfile, null, "rejected");
        var cleared = LauncherAccountSession.LoadFrom(primary);
        Assert(cleared is not null, "Cleared session failed to load");
        Assert(cleared!.Token is null, "Cleared session token should be null");
        Assert(cleared.TokenClearedReason == "rejected", $"Expected TokenClearedReason='rejected', got '{cleared.TokenClearedReason}'");

        // Corrupt primary again -> .bak still has the previous valid token
        File.WriteAllBytes(primary, [0xFF, 0xFE]);
        var backupStillValid = LauncherAccountSession.LoadFrom(primary);
        Assert(backupStillValid?.Token == "valid-token-1234567890", "Clearing token must not overwrite .bak");

        // Explicit ClearAt removes both primary and .bak
        LauncherAccountSession.ClearAt(primary);
        Assert(!File.Exists(primary) && !File.Exists(backup), "ClearAt should delete both primary and .bak");
    });

    Check("Restore policy keeps renewable token on TransientFailure within 7-day grace and clears on Rejected/past-grace", () =>
    {
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

        // Expired 18 hours ago (within 7-day grace) + TransientFailure -> KEEP!
        Assert(LauncherAccountSession.ShouldKeepSessionOnRestore(
            LauncherRenewalOutcome.TransientFailure, hasToken: true, expiresAt: now.AddHours(-18), nowUtc: now),
            "TransientFailure within 7-day grace must keep session");

        // Expired 6d 23h ago (still within 7-day grace) + TransientFailure -> KEEP!
        Assert(LauncherAccountSession.ShouldKeepSessionOnRestore(
            LauncherRenewalOutcome.TransientFailure, hasToken: true, expiresAt: now.AddDays(-7).AddHours(1), nowUtc: now),
            "TransientFailure just inside 7-day grace must keep session");

        // Expired 7d 1h ago (past 7-day grace) + TransientFailure -> DO NOT KEEP
        Assert(!LauncherAccountSession.ShouldKeepSessionOnRestore(
            LauncherRenewalOutcome.TransientFailure, hasToken: true, expiresAt: now.AddDays(-7).AddHours(-1), nowUtc: now),
            "TransientFailure past 7-day grace must not keep session");

        // Rejected -> ALWAYS clear (even if unexpired or within grace)
        Assert(!LauncherAccountSession.ShouldKeepSessionOnRestore(
            LauncherRenewalOutcome.Rejected, hasToken: true, expiresAt: now.AddHours(6), nowUtc: now),
            "Rejected must never keep session");

        // Renewed -> KEEP
        Assert(LauncherAccountSession.ShouldKeepSessionOnRestore(
            LauncherRenewalOutcome.Renewed, hasToken: true, expiresAt: now.AddHours(12), nowUtc: now),
            "Renewed must keep session");

        // Missing token + TransientFailure -> DO NOT KEEP
        Assert(!LauncherAccountSession.ShouldKeepSessionOnRestore(
            LauncherRenewalOutcome.TransientFailure, hasToken: false, expiresAt: null, nowUtc: now),
            "Missing token must not keep session");
    });

    Check("Missing-token log diagnostics distinguish rejected/expired from missing token", () =>
    {
        string rejectedMsg = LauncherAccountSession.DescribeMissingTokenLog("rejected");
        string expiredMsg = LauncherAccountSession.DescribeMissingTokenLog("expired");
        string legacyMsg = LauncherAccountSession.DescribeMissingTokenLog(null);

        Assert(rejectedMsg.Contains("上次登录令牌已失效", StringComparison.Ordinal), "Rejected log mismatch");
        Assert(expiredMsg.Contains("上次登录令牌已失效", StringComparison.Ordinal), "Expired log mismatch");
        Assert(legacyMsg.Contains("账号会话里没有令牌", StringComparison.Ordinal) && !legacyMsg.Contains("站点没有签发", StringComparison.Ordinal),
            "Legacy missing-token log should not falsely blame site");
    });

    Check("LauncherUninstallRegistry.ShouldUpdateDisplayVersion guards InstallLocation and version equality", () =>
    {
        string appDir = Path.Combine(tempRoot, "LauncherVI", "app");

        Assert(LauncherUninstallRegistry.ShouldUpdateDisplayVersion(
            appDir + Path.DirectorySeparatorChar, appDir, "0.2.6.5", "0.3.0.1"),
            "Should update when InstallLocation matches and version differs");

        Assert(LauncherUninstallRegistry.ShouldUpdateDisplayVersion(
            appDir.ToUpperInvariant(), appDir.ToLowerInvariant(), "0.3.0", "0.3.0.1"),
            "Should match Windows paths case-insensitively");

        Assert(!LauncherUninstallRegistry.ShouldUpdateDisplayVersion(
            appDir, appDir, "0.3.0.1", "0.3.0.1"),
            "Should not update when DisplayVersion already matches");

        Assert(!LauncherUninstallRegistry.ShouldUpdateDisplayVersion(
            Path.Combine(tempRoot, "OtherInstall", "app"), appDir, "0.2.6.5", "0.3.0.1"),
            "Should not update when InstallLocation points to a different directory");

        Assert(!LauncherUninstallRegistry.ShouldUpdateDisplayVersion(
            null, appDir, "0.2.6.5", "0.3.0.1"),
            "Should not update when InstallLocation is missing");

        Assert(!LauncherUninstallRegistry.ShouldUpdateDisplayVersion(
            appDir, appDir, "0.2.6.5", ""),
            "Should not update when target DisplayVersion is empty");
    });
}
finally
{
    try { Directory.Delete(tempRoot, recursive: true); } catch { }
}

Console.WriteLine($"Summary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
