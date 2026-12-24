using System;
using System.Collections.Generic;

namespace LauncherVI;

/// <summary>Only the two public catalogs can use anonymous website mirrors.</summary>
internal static class LauncherCatalogRoutes
{
    internal const string RepositoryUrl = "https://api.ramirinko.top/repos";
    internal const string ThemeUrl = "https://dl.ramirinko.top/theme-packs/themes.json";

    internal static IReadOnlyList<Uri> Repositories(string url) =>
        Resolve(new Uri(url), RepositoryUrl, "/api/launcher/catalog/repos");

    internal static IReadOnlyList<Uri> Themes(Uri url) =>
        Resolve(url, ThemeUrl, "/api/launcher/catalog/themes.json");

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
