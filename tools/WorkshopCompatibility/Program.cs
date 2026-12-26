using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI;

try
{
    if (args is ["sign", var payloadPath, var keyPath, var outputPath, .. var packages])
    {
        var payload = ReadSmall(payloadPath);
        var manifest = WorkshopCompatibilityManifest.ParsePayload(payload, DateTimeOffset.UtcNow);
        CheckPackages(manifest, packages);
        var envelope = Sign(payload, keyPath);
        var verified = Verify(envelope);
        using (var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(envelope);
            output.Flush(flushToDisk: true);
        }
        Report(verified, envelope, "Signed and verified");
    }
    else if (args is ["verify", var inputPath, .. var archives])
    {
        var envelope = ReadSmall(inputPath);
        var verified = Verify(envelope);
        if (archives.Length > 0)
            CheckPackages(verified, archives);
        Report(verified, envelope, archives.Length > 0 ? "Verified signature and ZIPs" : "Verified signature only");
    }
    else
    {
        Console.Error.WriteLine("Usage: sign <payload.json> <private.pem> <output.json> [entry1.zip ...]");
        Console.Error.WriteLine("       verify <envelope.json> [entry1.zip ...]");
        return 2;
    }
    return 0;
}
catch (Exception error)
{
    // Native and cryptographic exceptions may include local paths or key details.
    Console.Error.WriteLine(error is ReviewException ? error.Message :
        $"Operation failed ({error.GetType().Name}). Check the manifest, files, signing key and output location.");
    return 1;
}

static byte[] ReadSmall(string path)
{
    using var file = File.OpenRead(path);
    if (file.Length is <= 0 or > 256 * 1024)
        throw new ReviewException("Invalid manifest or key file size.");
    var bytes = new byte[checked((int)file.Length)];
    file.ReadExactly(bytes);
    return bytes;
}

static byte[] Sign(byte[] payload, string keyPath)
{
    using var key = RSA.Create();
    byte[] bytes = ReadSmall(keyPath);
    char[] pem = new char[bytes.Length];
    try
    {
        int count = Encoding.UTF8.GetChars(bytes, pem);
        key.ImportFromPem(pem.AsSpan(0, count));
    }
    finally
    {
        CryptographicOperations.ZeroMemory(bytes);
        Array.Clear(pem);
    }

    using var trusted = RSA.Create();
    trusted.ImportFromPem(WorkshopCompatibilityManifest.PublicKeyPem);
    if (key.KeySize != 3072 || !key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(trusted.ExportSubjectPublicKeyInfo()))
        throw new ReviewException("The supplied key does not match the launcher's workshop key.");
    byte[] signature = key.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    return JsonSerializer.SerializeToUtf8Bytes(new { payload, signature });
}

static WorkshopCompatibilityManifest Verify(byte[] envelope) =>
    WorkshopCompatibilityManifest.Verify(envelope, WorkshopCompatibilityManifest.PublicKeyPem, DateTimeOffset.UtcNow);

static void CheckPackages(WorkshopCompatibilityManifest manifest, string[] packages)
{
    if (packages.Length != manifest.Entries.Count)
        throw new ReviewException("Supply exactly one final ZIP per entry, in manifest order.");
    for (int i = 0; i < packages.Length; i++)
        PackageReview.Check(manifest.Entries[i], packages[i]);
}

static void Report(WorkshopCompatibilityManifest manifest, byte[] envelope, string operation) =>
    Console.WriteLine($"{operation}. Revision {manifest.Revision}, entries {manifest.Entries.Count}, " +
        $"expires {manifest.ExpiresAt:O}, envelope SHA-256 {Convert.ToHexString(SHA256.HashData(envelope)).ToLowerInvariant()}.");

internal sealed class ReviewException(string message) : Exception(message);
