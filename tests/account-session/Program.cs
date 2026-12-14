using System.Text.Json;
using LauncherVI;
using LauncherVI.Engine;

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

Check("Loopback authorization responds once with a close-only page and preserves refusal/invalid handling",
    () => SignInCallbackChecks.RunAsync().GetAwaiter().GetResult());
if (args.Contains("--callback-only"))
    return failed == 0 ? 0 : 1;

var sampleProfile = new LauncherAccount("ramito", "Love Eliene 4Ever", "", ["vice-city"]) { Uid = 5261314 };
string tempRoot = Path.Combine(Path.GetTempPath(), "lvi-account-session-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempRoot);

try
{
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
