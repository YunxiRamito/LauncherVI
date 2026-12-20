using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LauncherVI;

internal sealed partial class BetterRadioBridge
{
    // Protocol 1, integration package revision 2. Never extend this list using child output.
    private const string ToolVersion = "0.1.0-preview.3";
    private const long ToolBytes = 2425344;
    private const string ToolHash = "5413AAB0CB4EA4B8596E404950A0C3735592439EE49E2A160110571FA92605F1";
    private const string PayloadHash = "DDABAD249DD09DFA70D2040303214D39B8E75839B0AA180DBE5F00B9FD58501B";
    private const long MusicBytes = 158448164;
    private const long FontsBytes = 14617982;
    private const string MusicHash = "0AA6BF239DEC143CFF672FF7E86FF8C1D4FF27B6539F604758D0607403905290";
    private const string FontsHash = "84C0B5F07B0A1F84CDB47524750C619BF044F7367AC7DC0FD103BE6DB2FCE6DC";

    private sealed record BuildInfo(string Repo, string Version, string BuildId, string FileName,
        string Edition, long Bytes, string Hash)
    {
        public string Suffix => Repo.Replace('/', '_') + "\\" + Version + "\\" + BuildId;
    }

    private static readonly BuildInfo[] Builds =
    [
        new("gamingwithhomie/larp", "20261217_3", "arc", "larp.exe", "vi-larp-1.4-Arc-rc.2",
            32440320, "91AF2ADC98063129546BB9212B7E3F93941BB06A3DF34CE29268DEE5CE649FB1"),
        new("gamingwithhomie/larp", "20261217_2", "amd", "larp.exe", "vi-larp-1.4-AMD-rc.2",
            32441856, "490F6707DBDA926EFC8C4BCF45C3C96EC4D68E4EDC057D02CA96E2DAA4550167"),
        new("gamingwithhomie/larp", "20261217_1", "nvidia", "larp.exe", "vi-larp-1.4-NVIDIA-rc.2",
            32440320, "37D4ADB13E9627A1068AED18F49B8676E58EC50B3152228C308A92DE8FA897D2"),
        new("skuza-oss/vodka", "0.8.1", "universal", "vodka.exe", "vi-vodka-0.8.1",
            37704704, "F48D913F99A127C7F398F8F8F375A77FC6ED1D9192754C05B188052CDEFDA0A5"),
        new("skuza-oss/vodka", "0.8.0", "universal", "vodka.exe", "vi-vodka-0.8.0",
            37704704, "833DF1D51AF9DB949B906F35FCC8F1EF8FB3BC53429C75BC137A3B8993B09BE9"),
        new("skuza-oss/vodka", "0.7.7", "universal", "vodka.exe", "vi-vodka-0.7.7",
            36607488, "185F9C0A669D08FD0C0A15D0C1CEE5BC3661D1EEAE5AAADB870FB01C43A14185"),
        new("skuza-oss/vodka", "0.7.6", "universal", "vodka.exe", "vi-vodka-0.7.6",
            30581760, "A9E9DE63B5BA54604B1FAD86ADB5F776DAC4CED64834AC7D458F73F0EDE126BE"),
        new("skuza-oss/vodka", "0.7.5", "universal", "vodka.exe", "vi-vodka-0.7.5",
            30445568, "515E2AF1BBC04FD883DA3E09D1CADDBEEA08D98D00512F2847443D778A55262D"),
        new("larp-more-better/larp-more-better", "0.6.3", "universal", "larp.exe", "vi-lmb-0.6.3",
            27229696, "516AB4598A7FFEC2CD3BE7A88606A6DC07D7FD79845CC230AFEF5A9852207405"),
    ];

    private static BuildInfo? Match(Target build) => Array.Find(Builds, b =>
        b.Repo == build.Repo && b.Version == build.Version && b.BuildId == build.BuildId &&
        b.FileName == build.FileName);

    internal static bool Supports(Target build) => Match(build) != null;

    // An installed card identifies exactly one build. If it vanished, do not
    // fall back to a different build, even when there is just one left.
    internal static Target[] SelectTargets(IEnumerable<Target> installed, Target? pinned) =>
        installed.Where(b => (pinned is null || b == pinned) && ValidDirectory(b)).Distinct().ToArray();

    internal static bool ValidToolDigest(long length, string sha256) =>
        length == ToolBytes && sha256 == ToolHash;

    private const int LineLimit = 65536;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // JsonElement.GetProperty otherwise accepts the last of several identical keys.
    private static bool UniqueKeys(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in node.EnumerateObject())
                if (!keys.Add(field.Name) || !UniqueKeys(field.Value)) return false;
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
                if (!UniqueKeys(item)) return false;
        }
        return true;
    }

    private static bool CheckJson(string json, Func<JsonElement, bool> check)
    {
        try
        {
            if (json.Length > LineLimit || Utf8.GetByteCount(json) > LineLimit) return false;
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            return root.GetProperty("protocol").GetInt32() == 1 && UniqueKeys(root) && check(root);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or ArgumentException)
        {
            return false;
        }
    }

    private static string Text(JsonElement node, string key) =>
        node.GetProperty(key).GetString() ?? throw new JsonException();

    internal static bool ValidCapabilities(string json) => CheckJson(json, root =>
    {
        var music = root.GetProperty("music");
        var fonts = root.GetProperty("fonts");
        var operations = root.GetProperty("operations").EnumerateArray().Select(v => v.GetString()).ToArray();
        string[] expected = ["capabilities", "targets", "status", "probe", "install", "repair",
            "disable", "enable", "uninstall", "recover"];
        return Text(root, "version") == ToolVersion && Text(root, "tool") == "BetterRadio.VI" &&
            Text(root, "tier") == "integration" && Text(root, "payloadSha256") == PayloadHash &&
            !root.GetProperty("downloadDefault").GetBoolean() && !root.GetProperty("runtimeVerified").GetBoolean() &&
            operations.Length == expected.Length && expected.All(op => operations.Contains(op)) &&
            Text(music, "file") == "electron-v45.6.2-win32-x64.zip" && Text(music, "sha256") == MusicHash &&
            music.GetProperty("bytes").GetInt64() == MusicBytes &&
            Text(fonts, "file") == "Better-Radio-Fonts-v1.zip" && Text(fonts, "sha256") == FontsHash &&
            fonts.GetProperty("bytes").GetInt64() == FontsBytes;
    });

    internal static bool ValidTargets(string json) => CheckJson(json, root =>
    {
        if (Text(root, "version") != ToolVersion || Text(root, "operation") != "targets") return false;
        var remaining = new HashSet<BuildInfo>(Builds);
        foreach (var row in root.GetProperty("targets").EnumerateArray())
        {
            var info = new BuildInfo(Text(row, "repo"), Text(row, "version"), Text(row, "buildId"),
                Text(row, "fileName"), Text(row, "edition"), row.GetProperty("sizeBytes").GetInt64(),
                Text(row, "sha256"));
            if (!remaining.Remove(info) || Text(row, "suffix") != info.Suffix ||
                row.GetProperty("runtimeVerified").GetBoolean()) return false;
        }
        return remaining.Count == 0;
    });
}
