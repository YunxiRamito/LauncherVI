using System.Text.Json.Nodes;
using LauncherVI;
using LauncherVI.Ai;
using LauncherVI.Engine;

var scratch = Environment.GetEnvironmentVariable("GTAVI_TMP");
if (string.IsNullOrWhiteSpace(scratch) || !Path.IsPathFullyQualified(scratch) || !Directory.Exists(scratch))
    throw new InvalidOperationException("Run with workspace.ps1.");

var settingsDir = Directory.CreateDirectory(Path.Combine(scratch, "launcher-settings")).FullName;
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", settingsDir);
if (LauncherPaths.SettingsFile != Path.Combine(settingsDir, "settings.json"))
    throw new InvalidOperationException("Launcher settings must stay within the managed test directory.");

int checks = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    checks++;
}

PortWatchChecks.RunAsync(Check).GetAwaiter().GetResult();

// Real INI parsing, token normalization and localization. No user settings.
var labels = new Dictionary<string, string>
{
    ["zh-CN"] = "跳跃", ["zh-Hant"] = "跳躍", ["en"] = "Jump", ["ja"] = "ジャンプ"
};
var schema = new PortKeybindSchema
{
    DualSlot = true,
    Groups = [
        new() { Actions = [
            new() { Key = "JumpKey", Labels = labels, DefaultBinding = "Space", DefaultSecondary = "Mouse4" },
            new() { Key = "Brake", Section = "Car", DefaultBinding = "B" }] },
        new() { Actions = [new() { Key = "Sprint", DefaultBinding = "Shift" },
            new() { Key = "Zoom", DefaultBinding = "Q" }, new() { Key = "Look" }] }
    ]
};
var ini = PortIniDocument.Parse("""
    [Keys]
    JumpKey = J, Mouse1
    Brake = Wrong
    Zoom = unbound, none
    Look = C:\Private\secret.txt, SuperLongUnknownButton
    Private = SECRET_VALUE
    [Car]
    Brake = K
    """);
static JsonObject Bind(PortKeybindSchema schema, PortIniDocument? ini, string query = "", int offset = 0, string locale = "en")
{
    var (ok, json, _) = AiKeyBindings.Project(schema, ini, "Keys", locale, query, offset);
    if (!ok) throw new InvalidOperationException("Key binding projection failed");
    return JsonNode.Parse(json)!.AsObject();
}
foreach (var (locale, action) in labels)
{
    var result = Bind(schema, ini, action.ToLowerInvariant(), locale: locale);
    Check(result["bindings"]!.AsArray().Count == 1 && result["bindings"]![0]!["action"]!.ToString() == action,
        "Localized action search " + locale);
}
var all = Bind(schema, ini);
var rows = all["bindings"]!.AsArray();
Check(rows.Count == 5 && all["nextOffset"] is null && all["page"]!.ToString() == "settings/launch-params",
    "Only schema-declared actions are disclosed");
Check(rows[0]!["primary"]!.ToString() == "J" && rows[0]!["secondary"]!.ToString() == "Mouse1" &&
    rows[0]!["source"]!.ToString() == "controls_ini", "User binding wins over the profile default");
Check(rows[1]!["primary"]!.ToString() == "K" && rows[1]!["secondary"]!.ToString() == "", "Section overrides inherited keys");
Check(rows[2]!["primary"]!.ToString() == "Shift" && rows[2]!["source"]!.ToString() == "profile_default",
    "Missing key uses a labeled profile default");
Check(rows[3]!["primary"]!.ToString() == "" && rows[3]!["secondary"]!.ToString() == "", "Explicit unbinding stays empty");
Check(rows[4]!["primary"]!.ToString() == "[unknown]" && rows[4]!["secondary"]!.ToString() == "[unknown]" &&
    !all.ToJsonString().Contains("Private") && !all.ToJsonString().Contains("SECRET_VALUE"), "Unsafe values and unrelated entries stay private");
var defaults = Bind(schema, null, "jUmPkEy")["bindings"]![0]!;
Check(defaults["primary"]!.ToString() == "Space" && defaults["secondary"]!.ToString() == "Mouse4" &&
    defaults["source"]!.ToString() == "profile_default", "Case-insensitive internal key search without INI");
var actions = Enumerable.Range(0, 31).Select(i => new PortKeybindAction { Key = $"action{i:D2}" }).ToArray();
var many = new PortKeybindSchema { Groups = [new() { Actions = actions[..7] }, new() { Actions = actions[7..] }] };
var page = Bind(many, ini);
Check(page["bindings"]!.AsArray().Count == 15 && page["nextOffset"]!.GetValue<int>() == 15 &&
    page["bindings"]![0]!["secondary"] is null, "Single-slot schema spans groups without inventing secondary values");
Check(Bind(many, ini, offset: 15)["nextOffset"]!.GetValue<int>() == 30, "Second page retains exact offset");
Check(Bind(many, ini, offset: 30)["bindings"]![0]!["action"]!.ToString() == "action30" &&
    Bind(many, ini, offset: 30)["nextOffset"] is null, "Last page has no continuation");
Check(Bind(many, ini, "action2", 8)["bindings"]!.AsArray().Count == 2, "Offset applies after filtering");
Check(Bind(many, ini, offset: int.MaxValue)["bindings"]!.AsArray().Count == 0, "Out-of-range offset returns no rows");
Check(Bind(new() { Groups = [new() { Actions = actions[..15] }] }, null)["nextOffset"] is null,
    "Exactly fifteen actions need no additional request");

// Use the same parser and ordering as the home widget. No fetch, poller or cache.
const string rank = "get_playability_ranking";
var stamp = DateTimeOffset.Parse("2026-12-17T02:03:04+08:00");
var snapshot = new PortWatchSnapshot { UpdatedAt = stamp, FromCache = true, LastError = "SECRET_ERROR" };
Check(AiV2Actions.ProjectRanking(rank, new(), null).Item2.Contains("snapshot_unavailable"), "Missing snapshot needs the website fallback");
Check(!AiV2Actions.ProjectRanking(rank, new(), snapshot).Item1, "Empty snapshot is not a successful ranking");
Check(AiV2Actions.ProjectRanking(rank, new() { ["repo"] = "x" }, snapshot).Item2.Contains("invalid_arguments") &&
    !AiV2Actions.ProjectRanking("other", new(), snapshot).Item1, "Ranking rejects other commands and arguments");
PortWatchParser.ParseCommunity("""
    {"builds":{
      "retired":{"name":"retired","status":"retired","siteScore":99,"testers":99},
      "low":{"name":"Low","siteScore":40,"testers":2},
      "winner":{"name":"第一","repo":"demo/repo","status":"active","lab":{"score":73.5,"reached":"Intro"},"testers":8},
      "tie":{"name":"Second","siteScore":73.5,"testers":3,"gta":{"fps":41.25}},
      "empty":{"name":"No evidence","siteScore":0,"testers":0}
    }}
    """, snapshot);
var (valid, payload, _) = AiV2Actions.ProjectRanking(rank, new(), snapshot);
var data = JsonNode.Parse(payload)!;
var top = data["topBuilds"]!.AsArray();
Check(valid && data["source"]!.ToString() == "PortWatch VI" && data["updatedAt"]!.GetValue<DateTimeOffset>() == stamp &&
    data["fromCache"]!.GetValue<bool>() && data["buildsCount"]!.GetValue<int>() == 4, "Ranking preserves age, source and full count");
Check(top.Select(t => t!["name"]!.ToString()).SequenceEqual(["第一", "Second", "Low"]) &&
    top.Select(t => t!["rank"]!.GetValue<int>()).SequenceEqual([1,2,3]), "Preserve retirement policy and ties");
Check(top[0]!["score"]!.GetValue<double>() == 73.5 && top[0]!["fps"] is null &&
    top[1]!["fps"]!.GetValue<double>() == 41.25 && top[0]!["reached"]!.ToString() == "Intro", "Missing FPS stays unknown");
Check(!payload.Contains("SECRET_ERROR") && !payload.Contains("retired") && payload.Contains("第一"),
    "No raw client error, hidden rows or escaped Chinese");
snapshot.TopBuilds.Add(new() { Name = "EXTRA_ROW" });
Check(!AiV2Actions.Serialize(snapshot).Contains("EXTRA_ROW"), "Cap the result even if a future widget supplies more rows");
string longName = new('x', 110);
snapshot.TopBuilds = [new() { Name = longName, Repo = longName, Reached = longName, Status = longName }];
var single = JsonNode.Parse(AiV2Actions.Serialize(snapshot))!["topBuilds"]!.AsArray();
Check(single.Count == 1 && new[] { "name", "repo", "reached", "status" }.All(k => single[0]![k]!.ToString().Length == 100),
    "No padding for sparse rankings and no unbounded display fields");
DeepSettingsChecks.Run(Check);
Console.WriteLine($"AI V2 context checks: {checks} passed.");
