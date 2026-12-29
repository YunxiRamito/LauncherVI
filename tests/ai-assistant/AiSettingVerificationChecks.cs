using System.Text.Json;
using System.Text.Json.Nodes;
using static LauncherVI.Ai.AiSettingVerification;

internal static class AiSettingVerificationChecks
{
    internal static void Run()
    {
        static void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException("Setting verification: " + name);
        }

        var tools = new JsonArray();
        Advertise(tools);
        Check(tools.Count == 2 && tools.All(t => t!["inputSchema"]!["additionalProperties"]!.GetValue<bool>() == false), "schemas");
        Check(ValidArgs(new()) && ValidArgs(new() { ["repo"] = "demo/project", ["version"] = "2" }), "filters");
        Check(!ValidArgs(new() { ["path"] = "file" }) && !ValidArgs(new() { ["value"] = "yes" }) &&
            !ValidArgs(new() { ["version"] = 1 }), "no write or path input");
        Check(!ReadBackMatches("on", null) && !ReadBackMatches("on", "off") &&
            ReadBackMatches("F", "f"), "missing or different readback cannot succeed");

        var at = DateTimeOffset.Parse("2026-01-10T12:00:00Z");
        var receipt = new Receipt("private-scope", Guid.NewGuid(), "demo/project", "2", "profile", "graphics", "resolution",
            "1280x720", "1920x1080", at);
        string file = Path.Combine(Path.GetTempPath(), $"ai-setting-{Guid.NewGuid():N}.bin");
        var store = new ReceiptStore(file, receipt.Scope);
        var fresh = receipt with { SavedAt = DateTimeOffset.UtcNow };
        try
        {
            store.Save(fresh, File.WriteAllText);
            var other = Guid.NewGuid();
            store.Clean(other);
            Check(store.Read(fresh.ConversationId) == fresh && store.Read(other) == null &&
                new ReceiptStore(file, "different").Read(fresh.ConversationId) == null, "conversation and provider isolation");
            store.Clean(fresh.ConversationId);
            Check(!File.Exists(file), "deleting the originating conversation removes its receipt");
            store.Save(fresh with { SavedAt = DateTimeOffset.UtcNow.AddDays(-8) }, File.WriteAllText);
            Check(store.Read(fresh.ConversationId) == null && File.Exists(file), "expired read is non-mutating");
            store.Clean();
            Check(!File.Exists(file), "expired receipt removed on activation");
            store.Save(fresh, File.WriteAllText);
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                store.Invalidate();
                try { store.Save(fresh, (_, _) => throw new IOException("simulated failure")); }
                catch (IOException) { }
            }
            Check(new ReceiptStore(file, fresh.Scope).Read(fresh.ConversationId) == null, "no stale result after failed overwrite");
            store.Clean();
        }
        finally { File.Delete(file); File.Delete(file + ".invalid"); }
        var prior = new LauncherVI.Ai.AiSettingVerification.Run(Guid.NewGuid(), receipt.Repo, receipt.Version,
            at.AddMinutes(-5), 30, -1, false, false, "1280x720");
        var next = prior with { Id = Guid.NewGuid(), Ended = at.AddMinutes(2), Resolution = receipt.After };
        JsonObject Project(LauncherVI.Ai.AiSettingVerification.Run[] runs, Guid? id = null,
            string? value = "1920x1080", Receipt? other = null) =>
            JsonSerializer.SerializeToNode(Compare(other ?? receipt, value, runs, id, at.AddHours(1)))!.AsObject();

        var none = Project([prior, next with { Version = "3" }, next with { Repo = "other" },
            next with { Seconds = 120 }, next with { Seconds = null }, next with { Ended = at.AddDays(1) }]);
        Check(none["retest"] == null && none["observed"] == null, "exclude wrong build, repo, overlapping, undated and future runs");
        var normal = next with { Id = Guid.NewGuid(), Ended = at.AddMinutes(9), ExitCode = 0 };
        var result = Project([prior, next, normal], next.Id);
        Check(result["runtimeEffect"]!.ToString() == "output_matches" &&
            result["faultVerification"]!.ToString() == "same_exit_code" && !result["fixConfirmed"]!.GetValue<bool>(),
            "specific failed retest despite matching output");
        Check(Project([prior, normal], prior.Id)["faultVerification"]!.ToString() == "normal_exit_only", "baseline filter");
        Check(Project([prior, normal], Guid.NewGuid())["retest"] == null, "never substitute latest on selector miss");
        Check(Project([next with { Forced = true }])["faultVerification"]!.ToString() == "forced_stop", "forced stop");
        Check(Project([normal with { BeforeWindow = true }])["faultVerification"]!.ToString() == "exited_before_window",
            "zero before window does not count as normal");
        Check(Project([next], value: "1280x720")["runtimeEffect"]!.ToString() == "setting_changed", "drift");
        Check(Project([next], value: null)["runtimeEffect"]!.ToString() == "readback_unavailable", "missing");
        Check(Project([next with { Resolution = "1280x720" }])["runtimeEffect"]!.ToString() == "output_differs", "mismatch");
        Check(Project([next], other: receipt with { Key = "frame_generation" })["observed"] == null, "no inferred observation");
        string json = Project([next with { Resolution = "secret/path" }]).ToJsonString();
        Check(!json.Contains("secret") && !json.Contains(receipt.Scope), "omit arbitrary metrics and account scope");
    }
}
