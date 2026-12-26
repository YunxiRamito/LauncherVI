using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI;

internal sealed record WorkshopCompatibilityEntry(string Id, string Version, string PackageSha256,
    long AsiBytes = 0, string AsiSha256 = "", string ExampleSha256 = "", string SubtitleManifestSha256 = "");

// Shared by the offline signer and the launcher. No URLs, scripts, permissions or install paths
// come from this document. Signatures cover the original bytes, not a JSON re-serialization.
internal sealed record WorkshopCompatibilityManifest(long Revision, DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt, IReadOnlyList<WorkshopCompatibilityEntry> Entries, string PayloadDigest)
{
    internal const string PublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAvAHrKAq6LI15Wo8Igqrn
        R08PqjTBwg5KJ5rUcy87xFGkhB01Yxn79ghV6RQbFyP3253YGJmq1Zozzpy734TP
        vXyQelbvCgIhwZX0BSovIO9H4dpHiwy6rSlPjKGeB9Y1QjJ7K5xEJ28rg/fUTc9A
        AJdexxPLMcibtXtm9HRfK5ar0mqsI1y4gS/QiFfpahrDXgBZ6reCBEn9OZrAxZG3
        ewvgZjlJKAhSQNDGL/7mvf9apzG0WBvUMEBlIjK4V0LdGV8EN2zvZ3TyHFlnBNPr
        40ApNyU88g00Wr+ZcSAkEvQy3b6MjoiAOKy2Du688Ymrm4CVVW8RLrqpRDtFK+aF
        vroQqI22RapsfHQzC2iyPmavMBJwjh/RE0Ajr5zpJ0Spnl0ISbbsdpBXrsrMSq7P
        p2yJ4YCQRwNcn6isM4sAkRfgJgpKECZkB1sihSbiD9X2RGDma77IknHh26YWNnlt
        cO7J7SZnBIf27xuGa67EIc3XO0Psqnn1todNyTNJUnLlAgMBAAE=
        -----END PUBLIC KEY-----
        """;
    internal const int MaxEnvelopeBytes = 65_536;
    internal const int MaxPayloadBytes = 45_056;
    internal const string SubtitleDigest = "5ab2373fb6c3eeaf8c44610e0f5ae1d67e7e4be94d22f7753eb8b5b3197417f5";
    private const string VersionPattern = @"\A(?:0|[1-9][0-9]{0,5})(?:\.(?:0|[1-9][0-9]{0,5})){2}";
    private static readonly JsonDocumentOptions Options = new() { MaxDepth = 5 };

    internal bool IsCurrent(DateTimeOffset now) => IssuedAt <= now && now < ExpiresAt;

    internal static bool SupportsVersion(string id, string version) =>
        version.Length <= 26 && id is "community.kerosene" or "community.leonidasub" &&
        Regex.IsMatch(version, VersionPattern + (id == "community.leonidasub" ? @"\z" : @"(?:-alpha)?\z"));

    internal static WorkshopCompatibilityManifest Verify(byte[] envelope, string publicKeyPem, DateTimeOffset now)
    {
        var result = VerifyStored(envelope, publicKeyPem);
        Require(result.IsCurrent(now));
        return result;
    }

    // An expired, correctly signed snapshot is still a revision floor, never an active grant.
    internal static WorkshopCompatibilityManifest VerifyStored(byte[] envelope, string publicKeyPem)
    {
        Require(envelope.Length is > 0 and <= MaxEnvelopeBytes);
        using var document = JsonDocument.Parse(envelope, Options);
        var root = document.RootElement;
        Fields(root, "payload", "signature");
        byte[] payload = Decode(root, "payload");
        byte[] signature = Decode(root, "signature");
        Require(payload.Length is > 0 and <= MaxPayloadBytes);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(publicKeyPem);
        if (rsa.KeySize != 3072 || !rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new CryptographicException("Invalid workshop compatibility signature.");
        return ReadPayload(payload);
    }

    internal static WorkshopCompatibilityManifest ParsePayload(byte[] payload, DateTimeOffset now)
    {
        var result = ReadPayload(payload);
        Require(result.IsCurrent(now));
        return result;
    }

    private static WorkshopCompatibilityManifest ReadPayload(byte[] payload)
    {
        Require(payload.Length is > 0 and <= MaxPayloadBytes);
        using var document = JsonDocument.Parse(payload, Options);
        var root = document.RootElement;
        Fields(root, "schema", "revision", "issuedAt", "expiresAt", "entries");
        Require(Text(root, "schema") == "launcher-vi.workshop-compatibility.v1");
        long revision = Integer(root, "revision", 9_007_199_254_740_991);
        var issued = DateTimeOffset.FromUnixTimeSeconds(Integer(root, "issuedAt", 253_402_300_799));
        var expires = DateTimeOffset.FromUnixTimeSeconds(Integer(root, "expiresAt", 253_402_300_799));
        Require(expires > issued && expires - issued <= TimeSpan.FromDays(90));
        var entries = root.GetProperty("entries");
        Require(entries.ValueKind == JsonValueKind.Array && entries.GetArrayLength() <= 64);
        var results = new List<WorkshopCompatibilityEntry>();
        var versions = new HashSet<(string, string)>();
        var packages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries.EnumerateArray())
        {
            string id = Text(entry, "id");
            bool subtitle = id == "community.leonidasub";
            if (subtitle)
                Fields(entry, "id", "version", "packageSha256", "asiBytes", "asiSha256", "exampleSha256", "subtitleManifestSha256");
            else
            {
                Require(id == "community.kerosene");
                Fields(entry, "id", "version", "packageSha256");
            }

            string version = Text(entry, "version");
            string sha = Digest(entry, "packageSha256");
            Require(SupportsVersion(id, version)
                && versions.Add((id, version)) && packages.Add(sha));
            if (subtitle)
            {
                Require(Digest(entry, "subtitleManifestSha256") == SubtitleDigest);
                results.Add(new(id, version, sha, Integer(entry, "asiBytes", 16 * 1024 * 1024),
                    Digest(entry, "asiSha256"), Digest(entry, "exampleSha256"), SubtitleDigest));
            }
            else results.Add(new(id, version, sha));
        }
        return new(revision, issued, expires, results.AsReadOnly(), Convert.ToHexString(SHA256.HashData(payload)));
    }

    private static void Fields(JsonElement obj, params string[] names)
    {
        Require(obj.ValueKind == JsonValueKind.Object);
        var remaining = new HashSet<string>(names, StringComparer.Ordinal);
        foreach (var field in obj.EnumerateObject()) Require(remaining.Remove(field.Name));
        Require(remaining.Count == 0);
    }

    private static string Text(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var item)
            || item.ValueKind != JsonValueKind.String) throw new InvalidDataException("Missing compatibility string.");
        return item.GetString()!;
    }

    private static long Integer(JsonElement obj, string key, long max)
    {
        var item = obj.GetProperty(key);
        if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out long value) || value < 1 || value > max)
            throw new InvalidDataException("Invalid compatibility integer.");
        return value;
    }

    private static string Digest(JsonElement obj, string key)
    {
        string digest = Text(obj, key);
        Require(digest.Length == 64 && Regex.IsMatch(digest, @"\A[0-9a-f]{64}\z"));
        return digest;
    }

    private static byte[] Decode(JsonElement obj, string key)
    {
        string text = Text(obj, key);
        byte[] bytes = Convert.FromBase64String(text);
        Require(Convert.ToBase64String(bytes) == text);
        return bytes;
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException("Invalid workshop compatibility document.");
    }
}
