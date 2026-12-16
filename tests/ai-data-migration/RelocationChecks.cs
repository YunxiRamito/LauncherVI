using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Ai;

internal static class RelocationChecks
{
    internal static void Run(Action<bool, string> check)
    {
        const string settings = "settings.json", workshop = "workshop-installed.json";
        static byte[]? Rewrite(string name, string json) =>
            AiMigrationPaths.Rewrite(name, Encoding.UTF8.GetBytes(json), @"Q:\Old", @"R:\New");

        static JsonNode Read(string name, string json) =>
            JsonNode.Parse(Rewrite(name, json) ?? throw new InvalidOperationException("Expected relocation"),
                new JsonNodeOptions { PropertyNameCaseInsensitive = true })!;

        var config = Read(settings, "\uFEFF" + """
            {
              "GameDir":"Q:/Old/game","deployRoot":"Q:/Old","shaderRoot":"Q:/Old2",
              "installed":{"demo":{"PortDir":"q:/old/port/","exe":"run.exe","buildTargetDir":"Q:/Old/output"}},
              "clones":{"demo":{"dir":"Q:/Old/repo"}},"build":{"targetDir":"Q:/Old/build"},
              "saves":{"dir":"Q:/Old/存档","backupDir":"S:/Backups"},
              "precompile":{"cacheDir":"Q:/Old/cache"},"future":{"dir":"Q:/Old/keep"},
              "ui":{"customRepositoryExecutable":"Q:/Old/demo.exe","customRepositoryArguments":["Q:/Old/keep"]},
              "launch":{"silentOverrides":{"demo":{"exe":"Q:/Old/run.exe"}}}
            }
            """);
        check((string?)config["gameDir"] == @"R:\New\game" && (string?)config["deployRoot"] == @"R:\New" &&
              (string?)config["shaderRoot"] == "Q:/Old2", "exact data root and sibling boundary");
        var port = config["installed"]!["demo"]!;
        check((string?)port["portDir"] == @"R:\New\port" && (string?)port["exe"] == "run.exe" &&
              (string?)port["buildTargetDir"] == @"R:\New\output", "installed paths and relative executable");
        check((string?)config["saves"]!["dir"] == @"R:\New\存档" &&
              (string?)config["saves"]!["backupDir"] == "S:/Backups" &&
              (string?)config["future"]!["dir"] == "Q:/Old/keep", "save location and untouched external or unknown fields");
        check((string?)config["clones"]!["demo"]!["dir"] == @"R:\New\repo" &&
              (string?)config["build"]!["targetDir"] == @"R:\New\build" &&
              (string?)config["precompile"]!["cacheDir"] == @"R:\New\cache", "clone, build and legacy cache");
        check((string?)config["ui"]!["customRepositoryExecutable"] == @"R:\New\demo.exe" &&
              (string?)config["ui"]!["customRepositoryArguments"]![0] == "Q:/Old/keep" &&
              (string?)config["launch"]!["silentOverrides"]!["demo"]!["exe"] == @"R:\New\run.exe", "executable paths only");
        check(Rewrite(settings, config.ToJsonString()) is null, "unchanged settings need no rewrite");

        const string records = """
            [{"installedPath":"Q:/Old/mod","configPath":"Q:/Old/config","files":["Q:/Old/a","b"],
              "disabledFiles":["Q:/Old/c"],"proxyFiles":["Q:/Old/d"],"proxyMarker":"Q:/Old/keep",
              "fileHashes":{"Q:/Old/a":"abc","b":"def"}}]
            """;
        foreach (bool v2 in new[] { false, true })
        {
            var root = Read(workshop, v2 ? "{\"schemaVersion\":2,\"records\":" + records + "}" : records);
            var mod = (v2 ? root["records"]! : root)[0]!;
            check((string?)mod["installedPath"] == @"R:\New\mod" && (string?)mod["configPath"] == @"R:\New\config" &&
                  (string?)mod["files"]![0] == @"R:\New\a" && (string?)mod["files"]![1] == "b" &&
                  (string?)mod["disabledFiles"]![0] == @"R:\New\c" && (string?)mod["proxyFiles"]![0] == @"R:\New\d" &&
                  (string?)mod["proxyMarker"] == "Q:/Old/keep" && (string?)mod["fileHashes"]![@"R:\New\a"] == "abc" &&
                  (string?)mod["fileHashes"]!["b"] == "def", v2 ? "workshop envelope" : "legacy workshop array");
        }

        void Reject(string name, string json)
        {
            try { Rewrite(name, json); }
            catch (AiDataMigration.Refused e) when (e.Reason == "invalid_migration_config") { check(true, "rejected " + json); return; }
            check(false, "expected config refusal " + json);
        }

        Reject(settings, "{");
        Reject(settings, """{"installed":[]}""");
        Reject(settings, """{"saves":{"dir":"Q:/Old/../outside"}}""");
        Reject(settings, """{"gameDir":"Q:/Old/game","GameDir":"Q:/Old/other"}""");
        Reject(workshop, """{"records":{}}""");
        Reject(workshop, """[{"fileHashes":{"Q:/Old/a":"1","r:\\new\\A":"2"}}]""");

        string app = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        string parent = Path.GetDirectoryName(app)!;
        check(AiMigrationPaths.Rewrite(settings, JsonSerializer.SerializeToUtf8Bytes(new { gameDir = app }),
            parent, @"R:\New") is null, "excluded running app keeps original path");
    }
}
