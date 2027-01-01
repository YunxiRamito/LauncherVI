using System.Text.Json;
using LauncherVI;

internal static class MultiplayerNoticeChecks
{
    internal static void Run(MultiplayerListing listing, Action<bool, string> check)
    {
        var legacy = listing with { Announcement = new() { ["zh-CN"] = "旧版\n第二行" } };
        MultiplayerListing With(object? notices) => legacy with { Notices = JsonSerializer.SerializeToElement(notices) };
        MultiplayerNotice Single(string text) => MultiplayerNotices.Read(With(new[] { new { text = new { en = text } } }), "en").Single();

        check(MultiplayerNotices.Summary(legacy, "ja") == "旧版" &&
            MultiplayerNotices.Read(legacy, "en").Single().PlainText == "旧版\n第二行", "Legacy announcement");
        check(MultiplayerNotices.Read(With(Array.Empty<object>()), "en").Count == 0 &&
            MultiplayerNotices.Read(With(null), "en").Count == 0 && MultiplayerNotices.Summary(null, "en") == "",
            "Explicitly cleared notices do not revive the legacy announcement");
        var translations = new Dictionary<string, string>
        {
            ["zh-CN"] = "城市竞速", ["zh-Hant"] = "城市競速", ["en"] = "City race", ["ja"] = "レース"
        };
        var translated = With(new[] { new { text = translations } });
        var roundTrip = MultiplayerListing.Read(JsonSerializer.SerializeToUtf8Bytes(
            new { schemaVersion = 1, servers = new[] { legacy, translated with { Id = "translated" } } }, MultiplayerListing.Json));
        check(MultiplayerNotices.Summary(roundTrip[0], "zh-CN") == "旧版" &&
            MultiplayerNotices.Summary(roundTrip[1], "en") == "City race", "Mixed old and new directory payloads");
        foreach (var (language, expected) in translations)
            check(MultiplayerNotices.Summary(translated, language) == expected, "Notice language " + language);
        var mixed = With(new object[]
        {
            new { text = new Dictionary<string, string> { ["zh-CN"] = "[规则](https://example.org/rules)\r\n活动", ["ja"] = " " },
                image = "https://picui.ogmua.cn/car.webp" },
            new { text = new { en = "Next" }, image = "https://example.org/blocked.png" },
            new { text = new { ja = new string('あ', 2000) } },
            new { text = new { en = new string('a', 2001) } }, new { text = "bad" }, new { text = new { en = 1 } }
        });
        var items = MultiplayerNotices.Read(mixed, "ja");
        check(items.Count == 3 && MultiplayerNotices.Summary(mixed, "ja") == "规则" &&
            items[0].PlainText == "规则\r\n活动" && items[0].Image?.Host == "picui.ogmua.cn" &&
            items[1].PlainText == "Next" && items[1].Image is null && items[2].PlainText.Length == 2000,
            "Order, fallback, trusted artwork, text limits and malformed entries");
        var many = With(Enumerable.Range(1, 9).Select(i => new { text = new { en = i.ToString() } }));
        check(MultiplayerNotices.Read(many, "en").Select(n => n.PlainText).SequenceEqual(["1", "2", "3", "4", "5", "6", "7", "8"]),
            "Bound the number of displayed notices");
        var inline = Single("Before [one](https://example.org/a?b=２)\n[two](https://go.example.org:443/x#map) after");
        check(inline.PlainText == "Before one\ntwo after" && inline.Parts.Count == 5 &&
            inline.Parts[1].Href?.OriginalString == "https://example.org/a?b=２" &&
            inline.Parts[3].Href?.Fragment == "#map", "Inline links preserve labels, line breaks and original URLs");
        check(Single("192.0.[2](https://example.org).1").PlainText == "•••", "Redact addresses split across inline labels");
        foreach (var target in new[] { "javascript:alert", "file:///c/test", "http://example.org", "https://a.local",
            "https://a.internal", "https://a.localhost", "https://localhost", "https://127.0.0.1", "https://[::1]",
            "https://a.example.org:444/", "https://user@a.example.org/", "https://example.org/a b",
            "https://example.org/a\\b", "https://example.org/a\u202eb", "https://example.org/" + new string('a', 1024) })
        {
            var invalid = Single("[valid](https://example.org) [bad](" + target + ")");
            check(invalid.Parts is [{ Href: null }], "One invalid target disables every link in the notice");
        }
        foreach (var text in new[] { "[ ](https://example.org)", "[x](https://example.org", "<script>test</script>" })
            check(Single(text).Parts is [{ Href: null }] && Single(text).PlainText == text, "Unsupported markup stays plain");
    }
}
