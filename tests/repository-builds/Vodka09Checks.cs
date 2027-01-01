using LauncherVI.Engine;

internal static class Vodka09Checks
{
    internal static void Run(string root, Action<bool, string> check)
    {
        const string repo = "skuza-oss/vodka";
        var v09 = new RepositoryVersion { Name = "0.9.0-rc.4", Label = "v0.9.0-rc.4", LaunchProfileJson = "\"vodka-08\"" };
        var v08 = new RepositoryVersion { Name = "0.8.1.1", Label = "v0.8.1.1", LaunchProfileJson = "\"vodka-08\"" };
        var profile = LauncherPortProfiles.ResolveForRepo(repo, v09)!;
        var old = LauncherPortProfiles.ResolveForRepo(repo, v08)!;
        check(profile.Id == "vodka-09" && old.Id == "vodka-08"
            && LauncherPortProfiles.ResolveForRepo("other/random", new RepositoryVersion
            { Name = "0.9.0-rc.4" }) is null,
            "select the 0.9 menu for the original repository only");
        check(LauncherPortProfiles.ResolveForRepo(repo, new RepositoryVersion
        { Name = "0.9.0", LaunchProfileJson = "false" }) is null,
            "an explicit no-profile version contract is preserved");
        check(LauncherPortProfiles.ResolveForRepo(repo, new RepositoryVersion
        { Name = "0.9.0", LaunchProfileJson = "\"vodka\"" }) is { Id: "vodka" },
            "an explicit different profile remains respected");

        var options = profile.AllOptions().ToDictionary(o => o.Key, StringComparer.OrdinalIgnoreCase);
        string[] sizes = "5120x2160 5120x1440 3840x2400 3840x2160 3840x1600 3840x1080 3440x1440 2880x1920 2880x1800 2560x1600 2560x1440 2560x1080 2160x1440 1920x1200 1920x1080 1680x1050 1664x936 1600x1200 1600x900 1440x1080 1440x900 1280x960 1280x800 1280x720".Split(' ');
        check(sizes.All(s => options["resolution"].Choices.Any(c => c.Value == s))
            && options["resolution"].Choices.Count == 25, "resolution includes Auto and all 24 upstream sizes");
        check(new[] { "16:9", "16:10", "21:9", "32:9", "3:2", "4:3" }
            .All(r => VodkaAspectRatio.Groups.Contains(r))
            && VodkaAspectRatio.Group("5120x2160") == "21:9"
            && VodkaAspectRatio.Group("3840x2400") == "16:10",
            "ratio groups match upstream for ultrawide and tall modes");

        string[] locales = ["zh-CN", "zh-Hant", "en", "ja"];
        string[] addedIni = ["frame_pacing", "color_filter", "panel_key", "neural_rendering_passes",
            "neural_rendering_style", "neural_rendering_strength", "neural_rendering_detail",
            "neural_rendering_local_tone", "neural_rendering_skin_detail", "neural_rendering_auto_mask",
            "neural_rendering_preset"];
        check(addedIni.All(k => options.ContainsKey(k) && options[k].Target == "ini"
                && options[k].Section == "picture" && locales.All(l => options[k].Labels.ContainsKey(l))
                && options[k].Choices.Count >= 2)
            && options["neural_rendering_scale"].DependsOn?.Key == "neural_rendering",
            "new picture controls have four locales and preserve the neural-rendering dependency");
        check(options["noLetterbox"].TargetKey == "LARP_NO_LETTERBOX"
            && options["noLetterbox"].DefaultValue == "false"
            && options["ultrawide"].DependsOn?.Key == "resolution"
            && options["rain_fix"].DefaultValue == "true"
            && options["streamBudget"].Min == 512 && options["cardBudget"].Min == 512,
            "0.9 launch controls use upstream defaults and minimum memory budgets");
        check(old.FindOption("frame_pacing") is null && old.FindOption("noLetterbox") is null,
            "0.9-only options do not alter the 0.8 menu");

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["resolution"] = "3440x1440", ["ultrawide"] = "true", ["noLetterbox"] = "true",
            ["rain_fix"] = "true", ["streamBudget"] = "256", ["cardBudget"] = "8192",
        };
        var plan = LauncherPortProfiles.ApplyToLaunchPlan(profile, new LaunchPlan
        { Args = ["run", "vodka.exe"], Env = { ["LARP_GAME_DIR"] = root } }, values,
            root, root, root, applySidecars: false);
        check(plan.Env["LARP_RESOLUTION"] == "3440x1440" && plan.Env["LARP_ULTRAWIDE"] == "0"
            && plan.Env["LARP_NO_LETTERBOX"] == "1" && plan.Env["LARP_RAIN_FIX"] == "1",
            "fixed resolution, letterbox and Rain Fix emit the expected launch environment");
        check(!plan.Args.Contains("--stream-budget") && plan.Args.Contains("--card-budget")
            && plan.Args[plan.Args.IndexOf("--card-budget") + 1] == "8192",
            "memory limits below 512 MiB are ignored and valid budgets pass through");

        string staleCloud = """{"profiles":[{"id":"vodka-08","matchRepos":["skuza-oss/vodka"],"pages":[]}]}""";
        var refreshed = LauncherPortProfiles.ParseCloudCatalog(staleCloud);
        check(LauncherPortProfiles.FindById("vodka-09", refreshed) is { Id: "vodka-09" }
            && LauncherPortProfiles.FindById("vodka-continued", refreshed) is { Id: "vodka-continued" }
            && LauncherPortProfiles.FindById("victory-bogdy", refreshed) is not null
            && LauncherPortProfiles.FindById("vodka-rdna", refreshed) is { Id: "vodka-rdna" }
            && LauncherPortProfiles.FindById("beer", refreshed) is { Id: "beer" }
            && LauncherPortProfiles.FindById("clancy", refreshed) is { Id: "clancy" }
            && LauncherPortProfiles.FindById("coroq", refreshed) is { Id: "coroq" },
            "an older cloud catalog retains vodka-09, vodka-continued, Bogdy, Vodka-RDNA, and newly bundled profiles");
        CheckPartialCatalogs(check);

        var vc = LauncherPortProfiles.ResolveForRepo("ClemEsBot1/vodka-continued",
            new RepositoryVersion { Name = "1.1.5.1", Label = "v1.1.5.1", LaunchProfileJson = "\"vodka-08\"" })!;
        var legacy010 = LauncherPortProfiles.ResolveForRepo("cgz12345/larp-nomesh-patch",
            new RepositoryVersion { Name = "0.10.1", Label = "v0.10.1", LaunchProfileJson = "\"vodka\"" })!;
        check(vc.Id == "vodka-continued" && legacy010.Id == "vodka-continued"
            && vc.FindOption("vodka_pt_full")?.TargetKey == "VODKA_PT_FULL"
            && vc.FindOption("raw_reflections")?.Target == "ini"
            && vc.FindOption("rain_fix")?.DefaultValue == "true"
            && vc.FindOption("streamBudget")?.Min == 512,
            "vodka-continued upgrades legacy vodka-08/vodka snapshots and extends vodka-09 cleanly");

        Vodka09BindingChecks.Run(profile, check);
        CheckCatalogCache(root, check);
    }

    private static void CheckPartialCatalogs(Action<bool, string> check)
    {
        var partial = LauncherPortProfiles.ParseCloudCatalog("""
            {"profiles":[
              {"id":"vodka-09","storage":{"titleId":"1234ABCD"},"pages":[]},
              {"id":"BEER","matchRepos":["custom/beer"],"pages":[]}
            ]}
            """);
        check(LauncherPortProfiles.ResolveForRepo("ka1qux/clancy-larp", partial) is { Id: "clancy" }
            && LauncherPortProfiles.FindById("vodka-08", partial) is null
            && LauncherPortProfiles.FindById("vodka-continued", partial)?.Storage.TitleId == "1234ABCD",
            "independent profiles and children of an explicit 0.9 profile do not require 0.8");
        check(partial.Count(p => p.Id.Equals("beer", StringComparison.OrdinalIgnoreCase)) == 1
            && LauncherPortProfiles.ResolveForRepo("custom/beer", partial) is { Id: "BEER" }
            && LauncherPortProfiles.ResolveForRepo("Beer-XOF/Beer", partial) is null,
            "a case-insensitive explicit profile keeps its custom repository mapping");

        var standalone = LauncherPortProfiles.ParseCloudCatalog("""{"profiles":[{"id":"larp-upstream","pages":[]}]}""");
        check(LauncherPortProfiles.FindById("beer", standalone) is not null
            && LauncherPortProfiles.FindById("vodka-09", standalone) is null
            && LauncherPortProfiles.FindById("vodka-continued", standalone) is null,
            "missing variant parents never prevent independent profile supplements");
        check(LauncherPortProfiles.ParseCloudCatalog("""{"profiles":[]}""").Count == 0
            && LauncherPortProfiles.ParseCloudCatalog("""{"profiles":[{"id":"custom","extends":"missing"}]}""").Count == 0,
            "empty or unusable cloud responses cannot become successful refreshes from supplements alone");
        check(LauncherPortProfiles.ResolveForRepo("ClemEsBot1/vodka-continued", partial,
                new RepositoryVersion { Name = "1.1.5.1", LaunchProfileJson = "false" }) is null
            && LauncherPortProfiles.ResolveForRepo("cgz12345/larp-nomesh-patch", partial,
                new RepositoryVersion { Name = "0.10.1", LaunchProfileJson = "\"none\"" }) is null,
            "a supplemented profile cannot re-enable a disabled version contract");
    }

    private static void CheckCatalogCache(string root, Action<bool, string> check)
    {
        // Verify that the byte-based loader still recognizes caches created by
        // the previous StreamReader-based loader, even when search runs first.
        string cache = Directory.CreateDirectory(Path.Combine(root, "profiles")).FullName;
        using var resource = typeof(LauncherPortProfiles).Assembly
            .GetManifestResourceStream(LauncherPortProfiles.ResourceName)!;
        using var gzip = new System.IO.Compression.GZipStream(resource, System.IO.Compression.CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        string json = reader.ReadToEnd();
        string oldHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(json)));
        File.WriteAllText(Path.Combine(cache, "launch-profiles-cache.json"),
            """{"profiles":[{"id":"cached-profile","pages":[]}]}""");
        string meta = Path.Combine(cache, "launch-profiles-cache.meta.json");
        File.WriteAllText(meta, System.Text.Json.JsonSerializer.Serialize(new { bundledHash = oldHash }));
        LauncherPortProfiles.ResetCatalogStateForTesting(cache);
        try
        {
            var search = LauncherPortProfiles.ProfilesForSearch;
            var expected = LauncherPortProfiles.ParseCatalog(json);
            check(search.Count > 0 && search.Select(p => p.Id).SequenceEqual(expected.Select(p => p.Id))
                && search.SelectMany(p => p.AllOptions()).Select(o => (o.Key, o.Kind, o.DefaultValue))
                    .SequenceEqual(expected.SelectMany(p => p.AllOptions()).Select(o => (o.Key, o.Kind, o.DefaultValue))),
                "embedded UTF-8 and text parsing agree on all profile IDs, option kinds and defaults");
            check(LauncherPortProfiles.BuiltInProfiles is [{ Id: "cached-profile" }],
                "search leaves a matching previous-version cache available for launch");

            File.WriteAllText(meta, System.Text.Json.JsonSerializer.Serialize(new
            {
                bundledHash = oldHash,
                contentHash = "666C6877E658D16B736DF86C9E1EC4E93740294D72F69C3DB6F6B02DDA778D9D"
            }));
            LauncherPortProfiles.ResetCatalogStateForTesting(cache);
            check(LauncherPortProfiles.BuiltInProfiles is [{ Id: "cached-profile" }],
                "a stale official snapshot hash in cache metadata cannot discard a custom catalog");

            File.WriteAllText(meta, """{"bundledHash":"stale"}""");
            LauncherPortProfiles.ResetCatalogStateForTesting(cache);
            var bundled = LauncherPortProfiles.ProfilesForSearch;
            check(!ReferenceEquals(search, bundled) && ReferenceEquals(bundled, LauncherPortProfiles.BuiltInProfiles),
                "stale cache is ignored and search results are reused without parsing twice");
        }
        finally { LauncherPortProfiles.ResetCatalogStateForTesting(root); }
    }
}
