using System.Text.Json.Nodes;
using LauncherVI.Ai;

internal static class AiSettingsUndoChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        static JsonObject Data(string json) => JsonNode.Parse(json)!.AsObject();
        const string session = "first";
        const string original = """{"params":{"fps":60},"repoParams":{"a/b":{"fps":90,"extraArgs":["unchanged"]}},"ui":{"launchProfiles":{"a/b":{"fps":"90"}}}}""";
        const string updated = """{"params":{"fps":60},"repoParams":{"a/b":{"fps":120,"extraArgs":["unchanged"]}},"ui":{"launchProfiles":{"a/b":{"fps":"120"}}}}""";
        var live = Data(original);
        var backup = Data(original);
        var args = Data("""{"launchParams":{"fps":120},"repoId":"a/b"}""");
        var receipt = Data("""{"persistedVerified":true,"targetRepoId":"a/b","usingRepoOverride":true}""");
        int prompts = 0;
        bool approved = false;
        var undo = new AiSettingsUndo { Read = (_, saved) => saved ? backup : live };
        undo.Confirm = (plan, _) =>
        {
            prompts++;
            if (!approved) return Task.FromResult("cancelled");
            if (plan.Restore(live) is not { } restored) return Task.FromResult("target_changed");
            live = restored;
            return Task.FromResult("completed");
        };
        void Record(string after = updated)
        {
            live = Data(original);
            var token = undo.Begin(session, "update_repo_config", args);
            live = Data(after);
            undo.Complete(token, true, receipt);
        }
        Record();
        check(undo.Available(session) && !undo.Available("second"), "Undo is scoped to the originating session");
        check(!(await undo.ExecuteAsync("second", new(), default)).Ok &&
              !(await undo.ExecuteAsync(session, args, default)).Ok && prompts == 0,
              "Forged session or replacement arguments cannot open an undo dialog");
        check(!(await undo.ExecuteAsync(session, new(), default)).Ok && prompts == 1 && undo.Available(session) &&
              JsonNode.DeepEquals(live, Data(updated)), "Declining undo leaves the settings untouched");
        approved = true;
        var done = await undo.ExecuteAsync(session, new(), default);
        check(done.Ok && JsonNode.DeepEquals(live, Data(original)) && !undo.Available(session) &&
              !done.ResultJson.Contains("a/b") && !done.ResultJson.Contains("fps"),
              "Undo restores only the repository and its mirrored profile once, without reporting values");
        Record();
        live["params"]!["fps"] = 75;
        check(!(await undo.ExecuteAsync(session, new(), default)).Ok && !undo.Available(session) &&
              live["params"]!["fps"]!.GetValue<int>() == 75, "An intervening player edit blocks the entire undo");
        Record(updated.Replace("unchanged", "changed"));
        check(!undo.Available(session), "An unexpected command-line change invalidates the receipt");
        backup = Data(updated);
        Record();
        check(!undo.Available(session), "Unrelated rolling backups cannot be claimed by this conversation");
        backup = Data(original);
        Record();
        undo.Clear();
        check(!undo.Available(session), "Reset discards the receipt");
        live = Data(original);
        var late = undo.Begin(session, "update_repo_config", args);
        undo.Clear();
        live = Data(updated);
        undo.Complete(late, true, receipt);
        check(!undo.Available(session), "A late callback cannot republish a receipt after session reset");
        live = Data(original);
        var previousSession = undo.Begin(session, "update_repo_config", args);
        undo.Clear();
        var newSession = undo.Begin("second", "update_repo_config", args);
        live = Data(updated);
        undo.Complete(newSession, true, receipt);
        undo.Complete(previousSession, true, receipt);
        check(undo.Available("second") && !undo.Available(session), "Old callbacks cannot replace a new conversation's receipt");
        Record();
        undo.Complete(undo.Begin(session, "update_settings", Data("""{"connection":{"automaticSource":true}}""")), true, receipt);
        check(!undo.Available(session), "A later unsupported write clears stale undo and cannot undo network settings");
        live = backup = Data("""{"theme":"Dark","windowStyle":"Windows11"}""");
        var appearance = undo.Begin(session, "update_settings", Data("""{"appearance":{"theme":"light"}}"""));
        live = Data("""{"theme":"Light","windowStyle":"Windows11"}""");
        undo.Complete(appearance, true, receipt);
        check((await undo.ExecuteAsync(session, new(), default)).Ok && JsonNode.DeepEquals(live, backup),
              "Canonicalized appearance values are reversible");
        live = backup = Data("""{"params":{"vSync":"off"}}""");
        var graphics = undo.Begin(session, "update_repo_config", Data("""{"launchParams":{"vsync":"on"}}"""));
        live = Data("""{"params":{"vSync":"on"}}""");
        receipt["usingRepoOverride"] = false;
        undo.Complete(graphics, true, receipt);
        check((await undo.ExecuteAsync(session, new(), default)).Ok && JsonNode.DeepEquals(live, backup),
              "Global parameters support the MCP vsync alias");
    }
}
