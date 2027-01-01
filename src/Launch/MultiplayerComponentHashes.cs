namespace LauncherVI;

// Each approved FasterMP protocol 11 archive and its two binaries form an indivisible set.
internal static class MultiplayerComponentHashes
{
    internal static int Identify(string dllSha256, string hostSha256)
    {
        foreach (var build in new[] { 214, 215 })
            if (GetDll(build, false).Equals(dllSha256, StringComparison.OrdinalIgnoreCase) &&
                GetDll(build, true).Equals(hostSha256, StringComparison.OrdinalIgnoreCase))
                return build;
        return 0;
    }

    internal static string GetDll(int build, bool host) => (build, host) switch
    {
        (214, false) => "c10d36f76b7bd0e8ff12d1824d28e95e455a114b80836b188f3ba3ffaba64061",
        (214, true) => "e0425a709b9c8a524e3d43d4de42dd99fd14444c03f85a271afe26273ae18d41",
        (215, false) => "c537232436688c358c5d05531b36d20e302765654b63ce9a02f4a53b6cd3f7fd",
        (215, true) => "430a51f463d30af66ffbeed43a80d21a75ca9cd9dd93e0b9a642973ef47cd188",
        _ => throw new ArgumentOutOfRangeException(nameof(build))
    };

    internal static int IdentifyArchive(string sha256) => sha256.ToLowerInvariant() switch
    {
        "19d5a60d0a9e429ffdfd07fe85c3b164a494a75477b99c1bd8edd14c48db0b9d" => 214,
        "022404afe5e40f6d772d8fde51262dd84f267c559ed7a7ffe51bf03e9db663d6" => 215,
        _ => 0
    };
}
