using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI;

// A connection grant is short-lived and never belongs to the saved server catalog.
internal sealed class MultiplayerTicket(string value, long expiresAt)
{
    internal long ExpiresAt => expiresAt;
    internal bool Fresh => Valid(value, expiresAt);
    public override string ToString() => nameof(MultiplayerTicket);

    internal static bool Valid(string? value, long? expiresAt)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return expiresAt > now && expiresAt <= now + 60_000 && value is { Length: 43 } &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }
}

internal sealed record MultiplayerServer(string Name, string Address, bool IsOfficial)
{
    internal static readonly MultiplayerServer Empty = new("", "", false);
    internal MultiplayerListing? Listing { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal MultiplayerTicket? Ticket { get; init; }
    public override string ToString() => nameof(MultiplayerServer);
    internal string Key => Listing is null ? Address : "@" + Listing.Id;
    internal bool RequiresUrsa => Listing?.RequiresUrsa == true;
    internal bool Compatible(string? repo) => SupportsRepository(repo) &&
        (Listing is null || Listing.Repos.Contains(repo, StringComparer.OrdinalIgnoreCase));

    private static readonly string[] SupportedRepositories = ["skuza-oss/vodka", "recompdev/tequila", "TrustNo1/Darner"];
    private static string? CanonicalRepository(string? repo) =>
        Array.Find(SupportedRepositories, known => known.Equals(repo, StringComparison.OrdinalIgnoreCase));
    internal static bool SupportsRepository(string? repo) => CanonicalRepository(repo) is not null;

    // A directory entry controls both priority and eligibility. Only a saved direct address
    // lacks that contract and may reuse the player's already-installed local selection.
    internal string? ResolveRepository(Func<string, bool> installed, string? localPreference)
    {
        if (this == Empty) return null;
        if (Listing is null && CanonicalRepository(localPreference) is { } preferred && installed(preferred))
            return preferred;
        string? download = null;
        foreach (var name in Listing?.Repos ?? SupportedRepositories)
        {
            if (CanonicalRepository(name) is not { } repo) continue;
            download ??= repo;
            if (installed(repo)) return repo;
        }
        return download;
    }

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

    internal static bool PlainName(string? name) => name is { Length: > 0 and <= 48 } && !string.IsNullOrWhiteSpace(name) &&
        !name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format);

    internal static bool ValidName(string? name)
    {
        if (!PlainName(name)) return false;
        string label = name!.Trim().Normalize(NormalizationForm.FormKC);
        return !Regex.IsMatch(label, @"(?:\d{1,3}\.){3}\d{1,3}|:\d|::") &&
            !(label.Contains(':') && IPAddress.TryParse(label, out _));
    }
}

// Only the HTTPS directory supplies listings. The local file owns custom addresses and opaque selection keys.
internal sealed record MultiplayerCatalog(MultiplayerServer[] Servers, string Selected, string? LastLaunch)
{
    internal static MultiplayerCatalog Default => new([], "", null);
    [System.Text.Json.Serialization.JsonIgnore]
    internal MultiplayerServer Current => Servers.FirstOrDefault(s => Same(s.Key, Selected)) ??
        Servers.FirstOrDefault() ?? MultiplayerServer.Empty;
    internal MultiplayerCatalog LocalOnly() => this with { Servers = Servers.Where(s => s.Listing is null).ToArray() };
    internal MultiplayerCatalog WithDirectory(MultiplayerListing[] listings, string language)
    {
        var locals = LocalOnly().Servers;
        var servers = listings.Select(s => s.Server(language)).ToArray();
        var names = new HashSet<string>(locals.Select(s => s.Name.Trim().Normalize(NormalizationForm.FormKC)),
            StringComparer.OrdinalIgnoreCase);
        foreach (var group in servers.GroupBy(s => s.Name.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            foreach (var server in group)
            {
                if (group.Count() == 1 && names.Add(group.Key)) continue;
                string label = $"{server.Name} · {server.Listing!.Id}";
                while (!names.Add(label)) label += " ·";
                servers[Array.IndexOf(servers, server)] = server with { Name = label };
            }
        }
        return this with { Servers = [.. servers, .. locals] };
    }
    private static bool Same(string a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal bool CanName(string name, string address)
    {
        if (!MultiplayerServer.ValidName(name)) return false;
        string label = name.Trim().Normalize(NormalizationForm.FormKC);
        if (Same(label, "Ursa")) return false;
        string host = address.Split(':', 2)[0];
        if (host.Contains('.') && label.Contains(host, StringComparison.OrdinalIgnoreCase)) return false;
        return !Servers.Any(s => !Same(s.Address, address) &&
            Same(s.Name.Trim().Normalize(NormalizationForm.FormKC), label));
    }

    internal MultiplayerCatalog Add(string name, string address)
    {
        if (!MultiplayerServer.IsValidAddress(address) || !CanName(name, address))
            throw new ArgumentException();
        if (Servers.FirstOrDefault(s => Same(s.Address, address)) is { } existing) return this with { Selected = existing.Key };
        if (Servers.Count(s => s.Listing is null) >= 50) throw new InvalidOperationException();
        return this with { Servers = [.. Servers, new(name, address, false)], Selected = address };
    }

    internal MultiplayerCatalog RemoveCurrent() => Current.Listing is not null || Current == MultiplayerServer.Empty ? this : this with
    {
        Servers = Servers.Where(s => s != Current).ToArray(),
        Selected = Servers.FirstOrDefault(s => s != Current)?.Key ?? "",
        LastLaunch = LastLaunch is not null && Same(LastLaunch, Current.Key) ? null : LastLaunch
    };

    internal static MultiplayerCatalog Read(string path)
    {
        if (!File.Exists(path)) return Default;
        if (new FileInfo(path).Length > 65536) throw new InvalidDataException();
        var saved = JsonSerializer.Deserialize<MultiplayerCatalog>(File.ReadAllText(path));
        if (saved?.Servers is not { Length: <= 51 }) throw new InvalidDataException();
        var trusted = Default;
        foreach (var item in saved.Servers)
            if (item is not null && !item.IsOfficial && MultiplayerServer.PlainName(item.Name) && MultiplayerServer.IsValidAddress(item.Address))
            {
                if (trusted.Servers.Any(s => Same(s.Address, item.Address))) continue;
                if (trusted.Servers.Length >= 50)
                    throw new InvalidDataException();
                // Old clients accepted IP addresses and duplicates as names. Keep their selections
                // and connections, but assign distinct safe labels before exposing them to the UI.
                string label = item.Name.Trim();
                for (int suffix = 1; !trusted.CanName(label, item.Address); suffix++)
                    label = $"FasterMP #{suffix}";
                trusted = trusted.Add(label, item.Address);
            }
        string? Restore(string? key) => key?.StartsWith('@') == true && MultiplayerListing.ValidId(key[1..]) ? key :
            trusted.Servers.FirstOrDefault(s => Same(s.Address, key))?.Address;
        return trusted with
        {
            Selected = Restore(saved.Selected) ?? "",
            LastLaunch = Restore(saved.LastLaunch)
        };
    }
}
