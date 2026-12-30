using System.Globalization;
using System.IO;
using System.Net;
using System.Text.Json;

namespace LauncherVI;

internal sealed record MultiplayerServer(string Name, string Address, bool IsOfficial)
{
    internal static readonly MultiplayerServer Ursa = new("Ursa", "1.12.245.181:30120", true);

    internal static bool SupportsRepository(string? repo) => repo is not null &&
        (repo.Equals("skuza-oss/vodka", StringComparison.OrdinalIgnoreCase) ||
         repo.Equals("recompdev/tequila", StringComparison.OrdinalIgnoreCase) ||
         repo.Equals("TrustNo1/Darner", StringComparison.OrdinalIgnoreCase));

    internal static bool IsValidAddress(string? value)
    {
        if (value is not { Length: >= 3 and <= 259 } || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not (':' or '-' or '.')))
            return false;
        int split = value.IndexOf(':');
        if (split is < 1 or > 253 || value.Length - split is < 2 or > 6 || value[split + 1] == '0' ||
            !ushort.TryParse(value.AsSpan(split + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
            return false;
        string host = value[..split];
        if (IPAddress.TryParse(host, out var ip)) return ip.ToString() == host;
        return host.Split('.').All(label => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-')
            && host.Any(char.IsAsciiLetter);
    }

    internal static bool ValidName(string? name) => name is { Length: > 0 and <= 48 } && !string.IsNullOrWhiteSpace(name) &&
        !name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format);
}

// Only the built-in endpoint gets Ursa privileges. A local file can never assert a trusted identity.
internal sealed record MultiplayerCatalog(MultiplayerServer[] Servers, string Selected, string? LastLaunch)
{
    internal static MultiplayerCatalog Default => new([MultiplayerServer.Ursa], MultiplayerServer.Ursa.Address, null);
    [System.Text.Json.Serialization.JsonIgnore]
    internal MultiplayerServer Current => Servers.FirstOrDefault(s => Same(s.Address, Selected)) ?? MultiplayerServer.Ursa;
    private static bool Same(string a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal MultiplayerCatalog Add(string name, string address)
    {
        if (!MultiplayerServer.IsValidAddress(address) || !MultiplayerServer.ValidName(name))
            throw new ArgumentException();
        if (Servers.Any(s => Same(s.Address, address))) return this with { Selected = address };
        if (Servers.Length >= 51) throw new InvalidOperationException();
        return this with { Servers = [.. Servers, new(name, address, false)], Selected = address };
    }

    internal MultiplayerCatalog RemoveCurrent() => Current.IsOfficial ? this : this with
    {
        Servers = Servers.Where(s => !Same(s.Address, Selected)).ToArray(),
        Selected = MultiplayerServer.Ursa.Address,
        LastLaunch = LastLaunch is not null && Same(LastLaunch, Selected) ? null : LastLaunch
    };

    internal static MultiplayerCatalog Read(string path)
    {
        if (!File.Exists(path)) return Default;
        if (new FileInfo(path).Length > 65536) throw new InvalidDataException();
        var saved = JsonSerializer.Deserialize<MultiplayerCatalog>(File.ReadAllText(path));
        if (saved?.Servers is not { Length: <= 51 }) throw new InvalidDataException();
        var trusted = Default;
        foreach (var item in saved.Servers)
            if (item is not null && MultiplayerServer.ValidName(item.Name) && MultiplayerServer.IsValidAddress(item.Address))
            {
                if (trusted.Servers.Length >= 51 && !trusted.Servers.Any(s => Same(s.Address, item.Address)))
                    throw new InvalidDataException();
                trusted = trusted.Add(item.Name, item.Address);
            }
        return trusted with
        {
            Selected = trusted.Servers.FirstOrDefault(s => Same(s.Address, saved.Selected))?.Address ?? MultiplayerServer.Ursa.Address,
            LastLaunch = trusted.Servers.FirstOrDefault(s => Same(s.Address, saved.LastLaunch))?.Address
        };
    }
}
