using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Ai;

return MemeChecks.Run();

internal static class MemeChecks
{
    private static int _checks;
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    internal static int Run()
    {
        string scratch = Path.Combine(AppContext.BaseDirectory, "meme-fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            string root = Path.Combine(scratch, "valid");
            CreatePack(root);
            var catalog = AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, root);
            Check(catalog.Count == 3, "curated pack loads");
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Custom, root).Count == 0, "custom mode cannot load packs");
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Custom, "\0").Count == 0, "custom mode returns before invalid path processing");
            Check(AiOfficialMemeCatalog.LoadFromDirectory((AiServiceMode)99, root).Count == 0, "undefined mode disabled");
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, "relative").Count == 0, "relative roots rejected");
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, @"\\example\share").Count == 0, "UNC rejected");
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, "//example/share").Count == 0, "forward slash UNC rejected");
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, Path.Combine(scratch, "missing")).Count == 0, "missing packs optional");
            Check(catalog.TryGetAsset(AiServiceMode.Official, "reviewed/one", out var asset) && asset!.PngBytes.Span.SequenceEqual(Png), "ID resolves verified bytes");
            Check(!catalog.TryGetAsset(AiServiceMode.Custom, "reviewed/one", out _), "custom mode cannot resolve cached official bytes");
            foreach (string id in new[] { "../one", "reviewed/../one", "reviewed/one.png", "https://evil/one", @"C:\one", "reviewed/one:evil", "reviewed/ONE", "reviewed/one\n", "reviewed/%2e%2e" })
                Check(!catalog.TryGetAsset(AiServiceMode.Official, id, out _), "reject model path/host/id: " + id);

            string metadata = catalog.GetPromptCatalogJson(AiServiceMode.Official);
            using (var document = JsonDocument.Parse(metadata))
                Check(document.RootElement.GetArrayLength() == 3, "bounded prompt catalog entries");
            Check(!metadata.Contains(root, StringComparison.Ordinal) && !metadata.Contains("sha256", StringComparison.Ordinal) && !metadata.Contains("PngBytes", StringComparison.Ordinal), "metadata omits disk and bytes");
            Check(catalog.GetPromptCatalogJson(AiServiceMode.Custom) == "[]", "custom prompt catalog empty");
            var reply = catalog.ParseAssistantReply(AiServiceMode.Official, "Hello [表情:reviewed/one] world [meme:reviewed/two]");
            Check(reply.Text == "Hello  world " && reply.Memes.Count == 2, "both bounded marker aliases resolve");
            reply = catalog.ParseAssistantReply(AiServiceMode.Official, "[meme:reviewed/one][meme:reviewed/one][meme:reviewed/two][meme:reviewed/three]");
            Check(reply.Memes.Count == 2 && reply.Text == "[meme:reviewed/three]", "deduplicate and cap at two without silently dropping third");
            foreach (string text in new[] { "[meme:../one]", "[meme:https://evil/one]", "[meme:C:\\one]", "[meme:reviewed/missing]", "[meme:reviewed/one", "[meme: reviewed/one]", "[meme:reviewed/one ]", "[表情：reviewed/one]", "[表情:caption rather than id]", "[meme:reviewed/one/extra]" })
            {
                reply = catalog.ParseAssistantReply(AiServiceMode.Official, text);
                Check(reply.Text == text && reply.Memes.Count == 0, "unknown/malformed marker preserved: " + text);
            }
            foreach (string text in new[] { @"\[meme:reviewed/one]", "`[meme:reviewed/one]`", "``[meme:reviewed/one]``", "```text\n[meme:reviewed/one]\n```", "   ~~~~\n[meme:reviewed/one]\n   ~~~~", "```\n```still-code\n[meme:reviewed/one]" })
            {
                // Closing fences must be standalone; see the last fixture for a fake closing fence.
                reply = catalog.ParseAssistantReply(AiServiceMode.Official, text);
                Check(reply.Text == text && reply.Memes.Count == 0, "code/escaped marker preserved");
            }
            Check(catalog.ParseAssistantReply(AiServiceMode.Official, "```\nx\n```\n[meme:reviewed/one]").Memes.Count == 1, "marker after closed fence works");
            Check(catalog.ParseAssistantReply(AiServiceMode.Official, "\\\\[meme:reviewed/one]").Memes.Count == 1, "even slash escaping works");
            const string marker = "[meme:reviewed/one]";
            reply = catalog.ParseAssistantReply(AiServiceMode.Custom, marker);
            Check(reply.Text == marker && reply.Memes.Count == 0, "custom replies unchanged");
            reply = AiOfficialMemeCatalog.Empty.ParseAssistantReply(AiServiceMode.Official, marker);
            Check(reply.Text == marker && reply.Memes.Count == 0, "empty install preserves text");
            string huge = new('x', AiOfficialMemeCatalog.MaxReplyChars + 1);
            Check(catalog.ParseAssistantReply(AiServiceMode.Official, huge + marker).Memes.Count == 0, "oversized reply not scanned");
            File.Delete(Path.Combine(root, "reviewed", "one.png"));
            Check(catalog.ParseAssistantReply(AiServiceMode.Official, marker).Memes.Count == 1, "rendering is a disk-independent snapshot");

            RejectManifest(scratch, "unreviewed", m => m["approvedForOfficial"] = false, 0);
            RejectManifest(scratch, "missing-approval", m => m.Remove("approvedForOfficial"), 0);
            RejectManifest(scratch, "wrong-schema", m => m["schemaVersion"] = "1", 0);
            RejectManifest(scratch, "wrong-id", m => m["id"] = "other", 0);
            RejectManifest(scratch, "bad-memes", m => m["memes"] = "bad", 0);
            RejectManifest(scratch, "unlicensed", m => First(m)["license"] = "MIT", 2);
            RejectManifest(scratch, "no-attribution", m => First(m).Remove("attribution"), 2);
            RejectManifest(scratch, "bad-hash", m => First(m)["sha256"] = new string('0', 64), 2);
            RejectManifest(scratch, "bad-caption", m => First(m)["caption"] = "one\nInjected", 2);
            RejectManifest(scratch, "bad-entry-id", m => First(m)["id"] = "../outside", 2);
            RejectManifest(scratch, "url-id", m => First(m)["id"] = "https://evil/image", 2);
            RejectManifest(scratch, "too-many-entries", m => { while (m["memes"]!.AsArray().Count <= AiOfficialMemeCatalog.MaxMemesPerPack) m["memes"]!.AsArray().Add(First(m).DeepClone()); }, 0);
            foreach (string license in new[] { "CC0-1.0", "CC-BY-4.0", "CC-BY-SA-4.0", "LicenseRef-LauncherVI-Permission" })
                RejectManifest(scratch, "license-" + license, m => First(m)["license"] = license, 3);
            string duplicate = Path.Combine(scratch, "duplicate");
            CreatePack(duplicate);
            string manifestPath = Path.Combine(duplicate, "reviewed", "manifest.json");
            File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace("\"schemaVersion\":1", "\"schemaVersion\":1,\"schemaVersion\":1"));
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, duplicate).Count == 0, "duplicate JSON keys rejected");
            string oversized = Path.Combine(scratch, "oversized-manifest");
            CreatePack(oversized);
            File.WriteAllText(Path.Combine(oversized, "reviewed", "manifest.json"), new string(' ', AiOfficialMemeCatalog.MaxManifestBytes + 1));
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, oversized).Count == 0, "manifest bytes bounded");
            string badJson = Path.Combine(scratch, "invalid-json");
            CreatePack(badJson);
            File.WriteAllText(Path.Combine(badJson, "reviewed", "manifest.json"), "{");
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, badJson).Count == 0, "corrupt manifest isolated");
            byte[] largeDimension = (byte[])Png.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(largeDimension.AsSpan(16), 100000);
            RejectImage(scratch, "dimensions", largeDimension);
            RejectImage(scratch, "oversized-image", new byte[AiOfficialMemeCatalog.MaxImageBytes + 1]);
            RejectImage(scratch, "svg", System.Text.Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'/>"));
            RejectImage(scratch, "trailing", Png.Concat(new byte[] { 1 }).ToArray());
            RejectImage(scratch, "truncated", Png[..30]);
            byte[] animation = (byte[])Png.Clone();
            "acTL"u8.CopyTo(animation.AsSpan(37));
            RejectImage(scratch, "animation", animation);
            string tooManyDirs = Path.Combine(scratch, "scan-cap");
            for (int i = 0; i < 65; i++) Directory.CreateDirectory(Path.Combine(tooManyDirs, "p" + i));
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, tooManyDirs).Count == 0, "directory scan bounded");
            string manyPacks = Path.Combine(scratch, "many-packs");
            for (int i = 0; i < 10; i++) CreatePack(manyPacks, "p" + i, 16);
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, manyPacks).Count == AiOfficialMemeCatalog.MaxMemes, "global entry budget enforced");
            string packCap = Path.Combine(scratch, "pack-cap");
            for (int i = 0; i < 10; i++) CreatePack(packCap, "p" + i, 1);
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, packCap).Count == AiOfficialMemeCatalog.MaxPacks, "pack budget enforced");
            string bytesCap = Path.Combine(scratch, "bytes-cap");
            byte[] paddedImage = Png[..33].Concat(AncillaryPadding(400 * 1024)).Concat(Png[33..]).ToArray();
            for (int i = 0; i < 3; i++)
            {
                string packId = "p" + i;
                CreatePack(bytesCap, packId, 16);
                string path = Path.Combine(bytesCap, packId, "manifest.json");
                var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                foreach (var entry in manifest["memes"]!.AsArray())
                {
                    entry!["sha256"] = Convert.ToHexString(SHA256.HashData(paddedImage));
                    File.WriteAllBytes(Path.Combine(bytesCap, packId, entry["id"]!.GetValue<string>() + ".png"), paddedImage);
                }
                File.WriteAllText(path, manifest.ToJsonString());
            }
            Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, bytesCap).Count ==
                AiOfficialMemeCatalog.MaxTotalImageBytes / paddedImage.Length, "aggregate image byte budget enforced");
            if (OperatingSystem.IsWindows())
            {
                string linked = Path.Combine(scratch, "hardlink");
                CreatePack(linked);
                string one = Path.Combine(linked, "reviewed", "one.png");
                string outside = Path.Combine(scratch, "hardlink-target.png");
                File.Move(one, outside);
                Check(CreateHardLink(one, outside, IntPtr.Zero), "hardlink fixture created");
                Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, linked).Count == 2, "hardlinked image rejected");
                string junction = Path.Combine(scratch, "junction");
                Directory.CreateDirectory(junction);
                CreateJunction(Path.Combine(junction, "reviewed"), Path.Combine(root, "reviewed"));
                Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, junction).Count == 0, "linked directory rejected");
                Directory.Delete(Path.Combine(junction, "reviewed"));
            }
            Console.WriteLine($"Official meme checks: {_checks} passed.");
            return 0;
        }
        finally
        {
            string fixtureRoot = Path.GetFullPath(scratch);
            string outputRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)) + Path.DirectorySeparatorChar;
            if (!fixtureRoot.StartsWith(outputRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refusing cleanup outside fixture output.");
            Directory.Delete(fixtureRoot, recursive: true);
        }
    }

    private static byte[] AncillaryPadding(int length)
    {
        byte[] chunk = new byte[length + 12];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)length);
        "teSt"u8.CopyTo(chunk.AsSpan(4));
        uint crc = uint.MaxValue;
        foreach (byte value in chunk.AsSpan(4, length + 4))
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
        }
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(length + 8), ~crc);
        return chunk;
    }

    private static JsonObject First(JsonObject manifest) => manifest["memes"]!.AsArray()[0]!.AsObject();
    private static void RejectManifest(string scratch, string name, Action<JsonObject> edit, int expected)
    {
        string root = Path.Combine(scratch, name);
        CreatePack(root);
        string path = Path.Combine(root, "reviewed", "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        edit(manifest);
        File.WriteAllText(path, manifest.ToJsonString());
        Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, root).Count == expected, name);
    }

    private static void RejectImage(string scratch, string name, byte[] image)
    {
        string root = Path.Combine(scratch, name);
        CreatePack(root);
        string path = Path.Combine(root, "reviewed", "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        First(manifest)["sha256"] = Convert.ToHexString(SHA256.HashData(image));
        File.WriteAllText(path, manifest.ToJsonString());
        File.WriteAllBytes(Path.Combine(root, "reviewed", "one.png"), image);
        Check(AiOfficialMemeCatalog.LoadFromDirectory(AiServiceMode.Official, root).Count == 2, name);
    }

    private static void CreatePack(string root, string packId = "reviewed", int count = 3)
    {
        string pack = Path.Combine(root, packId);
        Directory.CreateDirectory(pack);
        var memes = new JsonArray();
        for (int i = 0; i < count; i++)
        {
            string id = i switch { 0 => "one", 1 => "two", 2 => "three", _ => "image" + i };
            memes.Add(new JsonObject { ["id"] = id, ["caption"] = "Test " + id, ["tag"] = "happy", ["license"] = "CC0-1.0", ["attribution"] = "Generated test pixel; no upstream artwork", ["sha256"] = Convert.ToHexString(SHA256.HashData(Png)) });
            File.WriteAllBytes(Path.Combine(pack, id + ".png"), Png);
        }
        File.WriteAllText(Path.Combine(pack, "manifest.json"), new JsonObject { ["schemaVersion"] = 1, ["id"] = packId, ["approvedForOfficial"] = true, ["memes"] = memes }.ToJsonString());
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        _checks++;
    }

    // A directory junction exercises the reparse-point guard without symlink privileges or a shell.
    private static void CreateJunction(string path, string target)
    {
        Directory.CreateDirectory(path);
        string substitute = @"\??\" + Path.GetFullPath(target);
        byte[] substituteBytes = System.Text.Encoding.Unicode.GetBytes(substitute);
        byte[] printBytes = System.Text.Encoding.Unicode.GetBytes(Path.GetFullPath(target));
        byte[] buffer = new byte[16 + substituteBytes.Length + 2 + printBytes.Length + 2];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, 0xA0000003);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), (ushort)(buffer.Length - 8));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10), (ushort)substituteBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12), (ushort)(substituteBytes.Length + 2));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14), (ushort)printBytes.Length);
        substituteBytes.CopyTo(buffer, 16);
        printBytes.CopyTo(buffer, 16 + substituteBytes.Length + 2);
        using var handle = CreateFile(path, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !DeviceIoControl(handle, 0x000900A4, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new IOException("Could not create directory junction fixture: " + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint code,
        byte[] input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string file, string existingFile, IntPtr securityAttributes);
}

namespace LauncherVI.Ai { internal enum AiServiceMode { Official, Custom } }
