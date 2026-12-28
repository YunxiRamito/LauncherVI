using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace LauncherVI.Ai;

/// <summary>
/// Produces a stable, privacy-safe one-way SHA-256 hex machine identifier (64 lowercase hex chars)
/// for Official AI anti-abuse enforcement (<c>X-Launcher-Machine-Id</c>).
/// Never transmits raw <c>MachineGuid</c> or hardware serials.
/// </summary>
internal static class LauncherAiMachineId
{
    private const string DomainSalt = "launcher-vi-ai-machine-v1:";
    private static readonly object Gate = new();
    private static string? _cached;

    internal static string GetMachineId()
    {
        if (_cached is { Length: 64 } cached)
            return cached;

        lock (Gate)
        {
            if (_cached is { Length: 64 } again)
                return again;

            string raw = TryReadRegistryMachineGuid() ?? GetOrCreateFallbackSeed();
            _cached = ComputeHash(raw);
            return _cached;
        }
    }

    internal static string ComputeHash(string rawSeed)
    {
        string normalized = (rawSeed ?? string.Empty).Trim().ToLowerInvariant();
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(DomainSalt + normalized));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string? TryReadRegistryMachineGuid()
    {
        try
        {
            using RegistryKey? baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? cryptoKey = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography", writable: false);
            string? guid = cryptoKey?.GetValue("MachineGuid") as string;
            if (!string.IsNullOrWhiteSpace(guid))
                return guid.Trim();
        }
        catch
        {
            // Fall through to persisted fallback seed.
        }
        return null;
    }

    private static string GetOrCreateFallbackSeed()
    {
        try
        {
#if LAUNCHER_PREVIEW
            string baseDir = global::LauncherVI.Engine.LauncherPaths.DataDir;
#else
            string baseDir = Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LauncherVI");
#endif
            Directory.CreateDirectory(baseDir);
            string path = Path.Combine(baseDir, "ai-machine-seed.dat");
            if (File.Exists(path))
            {
                string existing = File.ReadAllText(path, Encoding.UTF8).Trim();
                if (existing.Length >= 16)
                    return existing;
            }
            string created = Guid.NewGuid().ToString("D");
            File.WriteAllText(path, created, new UTF8Encoding(false));
            return created;
        }
        catch
        {
            return Environment.MachineName + "|" + Environment.UserName;
        }
    }
}
