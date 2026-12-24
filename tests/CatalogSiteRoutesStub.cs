using System;
using System.Collections.Generic;

namespace LauncherVI;

// Engine and theme tests omit the live connection settings and probe service.
internal static class LauncherSiteRoutes
{
    internal static IReadOnlyList<Uri> OrderedWorkshopOrigins(Uri primary, bool anonymousCatalog = false)
        => anonymousCatalog ? [primary] : [];
}
