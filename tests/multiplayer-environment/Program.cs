using LauncherVI;
using Issue = LauncherVI.MultiplayerEnvironmentIssue;

int checks = 0;
void Check(bool success, string name)
{
    if (!success) throw new InvalidOperationException(name);
    checks++;
}

var files = new Dictionary<string, string>();
void SelectBuild(int build)
{
    files["mods/sixm.dll"] = MultiplayerComponentHashes.GetDll(build, false);
    files["mods/sixm_host.dll"] = MultiplayerComponentHashes.GetDll(build, true);
}
MultiplayerEnvironmentResult Inspect(bool official, bool conflict = false, bool menu = true, int[]? allowed = null,
    Func<bool>? extraMods = null) =>
    MultiplayerEnvironment.Evaluate(official, key => files.GetValueOrDefault(key),
        () => official ? conflict : throw new InvalidOperationException("Unexpected custom legacy scan"),
        () => official ? menu : throw new InvalidOperationException("Unexpected custom menu scan"), allowed, extraMods);

Check(Inspect(false).Issue == Issue.SixMMissing, "Both components missing");
SelectBuild(215);
Check(Inspect(false) is { IsReady: true, Build: 215 }, "Custom build 215");
Check(Inspect(true) is { Issue: Issue.BuildMismatch, Build: 215 }, "Official build mismatch");
Check(Inspect(false, allowed: [214]).Issue == Issue.BuildMismatch, "Directory restricts community server build");
Check(Inspect(false, allowed: [214, 215]).IsReady, "Directory accepts multiple builds");
Check(Inspect(true, allowed: [215]).Issue == Issue.UrsaMissing, "New build still requires the Ursa pack");
files["mods/sixm.dll"] = MultiplayerComponentHashes.GetDll(214, false);
Check(Inspect(false).Issue == Issue.SixMInvalid, "Mixed build pair");
SelectBuild(214);
Check(Inspect(false) is { IsReady: true, Build: 214 }, "Custom build 214");
Check(Inspect(true, conflict: true).Issue == Issue.LegacyConflict, "Legacy conflict");
Check(Inspect(true).Issue == Issue.UrsaMissing, "Missing core");
files["mods/UrsaBootstrap.dll"] = "bad";
Check(Inspect(true).Issue == Issue.UrsaInvalid, "Unrecognized bootstrap");
files["mods/UrsaBootstrap.dll"] = "2756754e12cdaa0eff4feb6fe28cb5766a886103256e4f364dcf5c38b14b96da";
files["winmm.dll"] = "2090f6c64b9bc77adce09cdda4184deb26314104c408ef2e20e5de840b491620";
files["ursa_data/ursa_engine_v061.dll"] = "cffdca857b64266e8df5e1debb4a646acd3a26ec54f93fe8417cef4a36dd800e";
Check(Inspect(true, menu: false).Issue == Issue.MenuInvalid, "Missing localized assets");
Check(Inspect(true).Issue == Issue.VehicleInvalid, "Missing vehicle assets");
files["ursa_data/vfs/platform/data/vehiclehandling.zmt"] = "d9072b1fc781ef412982158d37cf8954cff6b8e939e9726f0ea8a27bc51e2ca2";
const string su7 = "ursa_data/vfs/stream/vehicles/ursa_su7u/addon/ursa_su7u";
files[su7 + ".zft"] = "41766064ef0ef83695f890eb9fe7f2b376ca6431380ccea37530e346d1935b99";
files[su7 + "_mid.zft"] = "03b85c188a5edd3d6d9d5d733450ad8c1505aab117b7cc58104323d638a75582";
files[su7 + "_hi.zft"] = "51cbbe248efdbf92e8de46f64e47a22fff17a04004bc5ca0c3e3a1fee526434b";
files[su7 + "_vehicleinfostr.zmt"] = "d95bda05710c8032c7e00105172759b3f133e5172b5dfb36e3193f40267ea8e8";
Check(Inspect(true).Issue == Issue.VehicleInvalid, "Only one vehicle");
const string zeekr = "ursa_data/vfs/stream/vehicles/ursa_zeekr001_batman/addon/ursa_zeekr001_batman";
files[zeekr + ".zft"] = "292928d5b5ddcaa90b686a07fdaf1d0de7d8313a70c9878a51a95364e37ebc52";
files[zeekr + "_mid.zft"] = "490f8f4b4e06a2cf192438c5c83a4e4da2e9d98739e799d4264570da8d5b07d3";
files[zeekr + "_hi.zft"] = "af637e54730d11b810ece89a5297bf899769324e015974adf516245b93086775";
files[zeekr + "_vehicleinfostr.zmt"] = "5fa4544d9131eeeb7ced895dbc003f42fbc21147b5f6edac7bf97fd227119a99";
Check(Inspect(true) is { IsReady: true, Build: 214 }, "Official client, no activation or seat");
Check(Inspect(true, extraMods: () => true) is { Issue: Issue.ExtraMods, Build: 214 }, "Additional mods block opted-in Ursa");
Check(Inspect(true, extraMods: () => false).IsReady, "No extra mods");
Check(Inspect(false, extraMods: () => throw new Exception("Not Ursa")).IsReady, "Other servers never inspect mods");
Check(Inspect(true, conflict: true, extraMods: () => throw new Exception("Legacy conflict first")).Issue == Issue.LegacyConflict,
    "Preserve the actionable legacy diagnosis");
files[su7 + "_hi.zft"] = "damaged";
Check(Inspect(true).Issue == Issue.VehicleInvalid, "Damaged high model");
Check(Inspect(false).IsReady, "Custom client independent of Ursa");

string root = Directory.CreateTempSubdirectory("multiplayer-environment-").FullName;
try
{
    string exe = Path.Combine(root, "vodka.exe");
    Check(MultiplayerEnvironment.Inspect(exe, false).Issue == Issue.GameMissing, "Missing game");
    File.WriteAllText(exe, "fixture");
    Directory.CreateDirectory(Path.Combine(root, "mods"));
    string dll = Path.Combine(root, "mods", "sixm.dll");
    File.WriteAllText(dll, "fixture");
    Check(MultiplayerEnvironment.Inspect(exe, false).Issue == Issue.SixMMissing, "Missing host");
    File.WriteAllText(Path.Combine(root, "mods", "sixm_host.dll"), "fixture");
    Check(MultiplayerEnvironment.Inspect(exe, false).Issue == Issue.SixMInvalid, "Unknown binary pair");
    using (File.Open(dll, FileMode.Open, FileAccess.Read, FileShare.None))
        Check(MultiplayerEnvironment.Inspect(exe, true).Issue == Issue.Inaccessible, "File locked");
    try
    {
        MultiplayerEnvironment.Inspect(exe, false, new CancellationToken(true));
        throw new InvalidOperationException("Cancellation swallowed");
    }
    catch (OperationCanceledException) { checks++; }

    bool ExtraMods() => MultiplayerEnvironment.HasExtraMods(root, default);
    string mods = Path.Combine(root, "mods");
    File.WriteAllText(Path.Combine(mods, "UrsaBootstrap.DLL"), "fixture");
    File.WriteAllText(Path.Combine(mods, "other.dll.disabled"), "fixture");
    File.WriteAllText(Path.Combine(mods, "config.ini"), "fixture");
    var subdirectory = Directory.CreateDirectory(Path.Combine(mods, "assets")).FullName;
    File.WriteAllText(Path.Combine(subdirectory, "support.dll"), "fixture");
    Check(!ExtraMods(), "Only top-level, enabled DLL and ASI mods count; plugins may be absent");
    string extra = Path.Combine(mods, "addon.AsI");
    File.WriteAllText(extra, "original");
    Check(ExtraMods() && File.ReadAllText(extra) == "original", "An active ASI blocks without modification");
    File.Move(extra, extra + ".disabled");
    Check(!ExtraMods(), "Retry after disabling the add-on");
    var plugins = Directory.CreateDirectory(Path.Combine(root, "plugins")).FullName;
    File.WriteAllText(Path.Combine(plugins, "sixm.dll"), "fixture");
    Check(ExtraMods(), "Component names do not exempt a second DLL in plugins");
    try
    {
        MultiplayerEnvironment.HasExtraMods(root, new CancellationToken(true));
        throw new InvalidOperationException("Mod check ignored cancellation");
    }
    catch (OperationCanceledException) { checks++; }

    string menu = Directory.CreateDirectory(Path.Combine(root, "ursa_data", "f8_zh")).FullName;
    for (int i = 0; i < 5; ++i)
        File.WriteAllText(Path.Combine(menu, $"{i}.js"), "fixture");
    File.WriteAllText(Path.Combine(menu, "style.css"), "fixture");
    File.WriteAllText(Path.Combine(menu, "menu.html"), "");
    Check(!MultiplayerEnvironment.HasChineseMenu(root, default), "Truncated localized assets");
    File.WriteAllText(Path.Combine(menu, "menu.html"), "fixture");
    Check(MultiplayerEnvironment.HasChineseMenu(root, default), "Seven localized assets");
}
finally
{
    Directory.Delete(root, recursive: true);
}

Console.WriteLine($"Multiplayer environment checks passed: {checks}");
