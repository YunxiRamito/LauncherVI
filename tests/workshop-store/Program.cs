using System.IO.Compression;
using LauncherVI;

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
        Console.Error.WriteLine($"FAIL  {name}: {ex.Message}");
        failed++;
    }
}

void Assert(bool cond, string message)
{
    if (!cond)
        throw new InvalidOperationException(message);
}

Check("IsAllowedPackageUrl resolves relative R2 keys and blocks untrusted hosts", () =>
{
    Assert(LauncherWorkshopCatalogParser.IsAllowedPackageUrl("extensions/demo-1.0.0.zip", out var relUri), "relative key should pass");
    Assert(relUri!.AbsoluteUri == "https://dl.ramirinko.top/extensions/demo-1.0.0.zip", $"unexpected url {relUri}");
    Assert(LauncherWorkshopCatalogParser.IsAllowedPackageUrl("https://dl.ramirinko.top/extensions/a.zip", out _), "dl host should pass");
    Assert(!LauncherWorkshopCatalogParser.IsAllowedPackageUrl("https://evil.example.com/a.zip", out _), "untrusted host must fail");
    Assert(!LauncherWorkshopCatalogParser.IsAllowedPackageUrl("../escape.zip", out _), "traversal must fail");
    Assert(!LauncherWorkshopCatalogParser.IsAllowedPackageUrl("http://dl.ramirinko.top/a.zip", out _), "http must fail");
});

Check("ParseExtensionsJson parses items, relative URLs, localization, and themeDownloads", () =>
{
    const string json = """
    {
      "schemaVersion": 1,
      "updatedAt": "2026-12-11T00:00:00Z",
      "themeDownloads": { "vice-sunset": 42 },
      "items": [
        {
          "id": "community.trainer",
          "kind": "mod",
          "version": "1.2.0",
          "author": "Tester",
          "title": { "zh-CN": "罪城修改器", "en": "Vice Trainer", "ja": "バイス・トレーナー" },
          "description": { "zh-CN": "测试简介", "en": "Test desc" },
          "targetRepos": ["TrustNo1/Darner"],
          "package": { "url": "extensions/trainer-1.2.0.zip", "sizeBytes": 2048 },
          "downloads": 19,
          "featured": true
        }
      ]
    }
    """;
    var (items, themeDownloads, _) = LauncherWorkshopCatalogParser.ParseExtensionsJson(json);
    Assert(items.Count == 1, $"expected 1 item, got {items.Count}");
    var item = items[0];
    Assert(item.LocalizedTitle("en") == "Vice Trainer", "en localization failed");
    Assert(item.LocalizedTitle("ja") == "バイス・トレーナー", "ja localization failed");
    Assert(item.LocalizedTitle("zh-CN") == "罪城修改器", "zh-CN localization failed");
    Assert(item.PackageUrl == "https://dl.ramirinko.top/extensions/trainer-1.2.0.zip", "relative URL not resolved");
    Assert(item.Downloads == 19, "downloads count mismatch");
    Assert(themeDownloads["vice-sunset"] == 42, "themeDownloads mismatch");
});

Check("MergeWithThemes combines extensions with R2 themes.json packs and attaches download counts", () =>
{
    const string themesJson = """
    {
      "schemaVersion": 1,
      "packs": [
        {
          "id": "vice-sunset",
          "displayName": "Vice Sunset",
          "gameVariant": "vi",
          "version": "1.0.0",
          "sizeBytes": 1024,
          "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
          "url": "theme-packs/vice-sunset/1.0.0/vice-sunset.vitheme",
          "description": { "zh-CN": "日落主题", "en": "Sunset theme" }
        }
      ]
    }
    """;
    var themeCatalog = LauncherThemeCatalog.Parse(themesJson, new Uri("https://dl.ramirinko.top/theme-packs/themes.json"));
    var merged = LauncherWorkshopCatalogParser.MergeWithThemes(
        [],
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["vice-sunset"] = 77 },
        themeCatalog);
    Assert(merged.Count == 1, $"expected 1 merged theme, got {merged.Count}");
    Assert(merged[0].Kind == "theme", "kind should be theme");
    Assert(merged[0].Downloads == 77, "theme downloads should attach");
    Assert(merged[0].ThemeEntry is not null, "ThemeEntry must be preserved");
});

Console.WriteLine($"Summary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
