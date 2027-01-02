using System.IO.Compression;
using LauncherVI.Updates;

// The runner owns cleanup. No ZIP or patch used by this test is a signed release.
if (args.Length != 1 || !Directory.Exists(args[0])) throw new ArgumentException("Supply a scratch directory.");
string root = Directory.CreateDirectory(Path.Combine(args[0], "delta-" + Guid.NewGuid().ToString("N"))).FullName;
string install = Directory.CreateDirectory(Path.Combine(root, "installed")).FullName;
string baseline = Path.Combine(root, "old.zip"), input = Path.Combine(root, "raw.zip");
string full = Path.Combine(root, "full.zip"), binary = Path.Combine(root, "binary.delta");
string files = Path.Combine(root, "files.delta"), output = Path.Combine(root, "output.zip");
string shared = Path.Combine(install, "font.ttf"), changed = Path.Combine(install, "app.dll");
var original = new byte[200_000];
new Random(10).NextBytes(original);
byte[] updated = [..original.AsSpan(0, 17), 42, ..original.AsSpan(17)];
WriteZip(baseline, ("font.ttf", "shared"u8.ToArray()), ("app.dll", original), ("obsolete", [7]));
WriteZip(input, ("目录/新文件", [9, 8]), ("font.ttf", "shared"u8.ToArray()), ("app.dll", updated), ("empty", []));
ZipFile.ExtractToDirectory(baseline, install);
DeltaBuilder.Canonicalize(input, full);
DeltaBuilder.Build(baseline, full, binary);
DeltaBuilder.Build(baseline, full, files, filesOnly: true);
Check(new FileInfo(binary).Length < new FileInfo(files).Length / 10, "unaligned binary insertion");
CheckRebuild(binary);
CheckRebuild(files);
Check(File.Exists(Path.Combine(install, "obsolete")) && !Directory.Exists(Path.Combine(install, "目录")),
    "staging never modifies the old installation");

File.WriteAllBytes(changed, new byte[original.Length]);
Reject<InvalidDataException>(() => Rebuild(binary), "wrong binary base");
CheckRebuild(files);
File.WriteAllText(shared, "SHARED");
Reject<DeltaBaseMismatchException>(() => Rebuild(files), "wrong unchanged file hash");
File.WriteAllText(shared, "short");
Reject<DeltaBaseMismatchException>(() => Rebuild(files), "wrong unchanged file length");
File.Delete(shared);
Reject<DeltaBaseMismatchException>(() => Rebuild(files), "missing shared file");
File.WriteAllText(shared, "shared");
Reject<OperationCanceledException>(() => DeltaArchive.Rebuild(files, install, output, new CancellationToken(true)), "cancel");
Reject<InvalidDataException>(() => DeltaArchive.Rebuild(files, install, Path.Combine(install, "tmp.zip"), default),
    "no output inside installation");
Reject<InvalidDataException>(() => DeltaBuilder.Build(baseline, input, output), "noncanonical target");
File.WriteAllBytes(output, [1]);
try { Rebuild(files); throw new Exception("Overwrote existing file."); }
catch (IOException) { Check(File.ReadAllBytes(output).SequenceEqual(new byte[] { 1 }), "output collision"); }
File.Delete(output);

string corrupt = Path.Combine(root, "corrupt.delta");
File.WriteAllBytes(corrupt, [0, 1, 2, 3]);
Reject<InvalidDataException>(() => Rebuild(corrupt), "unknown delta format");
using (var bad = File.Create(corrupt))
{
    bad.Write(BitConverter.GetBytes(DeltaArchive.Magic));
    using var compressed = new BrotliStream(bad, CompressionLevel.Optimal);
    compressed.Write(BitConverter.GetBytes(DeltaArchive.MaxFiles + 1));
}
Reject<InvalidDataException>(() => Rebuild(corrupt), "entry count limit");
long total = 0;
Reject<InvalidDataException>(() => DeltaArchive.ValidateEntry("large", DeltaArchive.MaxFileBytes + 1, [], ref total),
    "per-file limit");
total = DeltaArchive.MaxExpandedBytes;
Reject<InvalidDataException>(() => DeltaArchive.ValidateEntry("large", 1, [], ref total), "expanded size limit");
total = 0;
foreach (string badName in new[] { "../outside", "/abs", "a\\name", "C:/device", "name:stream", "a//b", "con.exe", "a. " })
    Reject<InvalidDataException>(() => DeltaArchive.ValidateEntry(badName, 1, [], ref total), "reject " + badName);
string duplicates = Path.Combine(root, "duplicates.zip");
WriteZip(duplicates, ("file", [1]), ("FILE", [2]));
Reject<InvalidDataException>(() => DeltaBuilder.Canonicalize(duplicates, output), "case collision");

foreach (int count in new[] { 0, int.MinValue, int.MaxValue, -1 })
{
    using var data = new MemoryStream([..BitConverter.GetBytes(count), ..BitConverter.GetBytes(42)]);
    using var reader = new BinaryReader(data);
    Reject<InvalidDataException>(() => DeltaBinary.Apply(reader, [0], 1, default), "invalid copy/literal bounds");
}

void Rebuild(string patch) => DeltaArchive.Rebuild(patch, install, output, default);

void CheckRebuild(string patch)
{
    Rebuild(patch);
    Check(File.ReadAllBytes(output).AsSpan().SequenceEqual(File.ReadAllBytes(full)),
        Path.GetFileName(patch) + " reproduces exact ZIP");
    File.Delete(output);
}

void Reject<T>(Action action, string name) where T : Exception
{
    try { action(); }
    catch (T) { Check(!File.Exists(output), name + " leaves no partial output"); return; }
    throw new Exception("Expected rejection: " + name);
}

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

static void WriteZip(string path, params (string Name, byte[] Data)[] files)
{
    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
    foreach (var file in files)
    {
        using var entry = zip.CreateEntry(file.Name).Open();
        entry.Write(file.Data);
    }
}
