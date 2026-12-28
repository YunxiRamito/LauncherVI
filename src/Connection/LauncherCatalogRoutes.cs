using System;
using System.Collections.Generic;

namespace LauncherVI;

/// <summary>Only public catalogs can use anonymous website mirrors.</summary>
internal static class LauncherCatalogRoutes
{
    internal const string RepositoryUrl = "https://api.ramirinko.top/repos";
    internal const string ThemeUrl = "https://dl.ramirinko.top/theme-packs/themes.json";
    internal const string ThemeV2Url = "https://dl.ramirinko.top/theme-packs/themes-v2.json";

    internal const string RepositoryV2Path = "/api/launcher/catalog/repos-v2";

    internal static IReadOnlyList<Uri> Repositories(string url)
    {
        if (url != RepositoryUrl) return [new Uri(url)];
        // Only the website assembles a complete v2 listing. The storage object is
        // a delta, never a standalone catalog. Fall back to the old listing last.
        var origins = LauncherSiteRoutes.OrderedWorkshopOrigins(
            new Uri("https://vi.ramirinko.top"), anonymousCatalog: true);
        var routes = new List<Uri>(2 * origins.Count + 1);
        foreach (var origin in origins) routes.Add(new Uri(origin, RepositoryV2Path));
        routes.Add(new Uri(RepositoryUrl));
        foreach (var origin in origins) routes.Add(new Uri(origin, "/api/launcher/catalog/repos"));
        return routes;
    }

    internal static IReadOnlyList<Uri> Themes(Uri url) =>
        url.OriginalString == ThemeV2Url
            ? Resolve(url, ThemeV2Url, "/api/launcher/catalog/themes-v2.json")
            : Resolve(url, ThemeUrl, "/api/launcher/catalog/themes.json");

    private static IReadOnlyList<Uri> Resolve(Uri url, string official, string mirrorPath)
    {
        // Never copy a custom host, query, or credentials into a mirror request.
        if (!string.Equals(url.OriginalString, official, StringComparison.Ordinal))
            return [url];

        var origins = LauncherSiteRoutes.OrderedWorkshopOrigins(
            new Uri("https://vi.ramirinko.top"), anonymousCatalog: true);
        var routes = new List<Uri>(origins.Count + 1);
        foreach (var origin in origins)
            routes.Add(new Uri(origin, mirrorPath));

        // An already selected direct-IP route must work before the dead domain
        // consumes the request budget. The site selector owns IP eligibility.
        int primaryIndex = origins.Count > 0 && origins[0].HostNameType == UriHostNameType.IPv4 ? 1 : 0;
        routes.Insert(primaryIndex, url);
        return routes;
    }
}
