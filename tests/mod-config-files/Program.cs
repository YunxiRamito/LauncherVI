using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LauncherVI;

string temp = Environment.GetEnvironmentVariable("GTAVI_TMP") ?? Path.GetTempPath();
string root = Directory.CreateDirectory(Path.Combine(temp, "modconfig-" + Guid.NewGuid().ToString("N"))).FullName;
string second = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
int checks = 0;
void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
    checks++;
}
void Reject(Action act, string message)
{
    try { act(); }
    catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or
        ArgumentException or JsonException) { checks++; return; }
    throw new Exception("Expected rejection: " + message);
}
string At(ModConfigEdit e) => Path.Combine(e.Root, e.File);
string Text(ModConfigEdit e) => File.ReadAllText(At(e));
void Put(ModConfigEdit e, string text) => File.WriteAllText(At(e), text);
void Apply(params ModConfigEdit[] edits) => ModConfigFiles.Apply(edits, () => { });
try
{
    var ini = new ModConfigEdit(root, "native-input.ini", "ini", "", "MenuKey", "F24", "string");
    // A path short enough to read can exceed MAX_PATH when the transaction appends its backup suffix.
    foreach (int length in new[] { 235, 300 })
    {
        string parent = root;
        while (Path.Combine(parent, "settings.ini").Length < length)
            parent = Path.Combine(parent, new string('x', Math.Min(64, length - Path.Combine(parent, "settings.ini").Length)));
        var deep = ini with { Root = Directory.CreateDirectory(parent).FullName, File = "settings.ini" };
        Put(deep, "MenuKey=F3\ncustom=keep\n");
        Apply(deep);
        Check(Text(deep) == "MenuKey=F24\ncustom=keep\n" && Directory.GetFiles(parent).Length == 1,
            $"long config transaction ({At(deep).Length} chars)");
    }
    var phone = ini with { Key = "PhoneOnly", Value = "1", ValueType = "boolean" };
    var sale = new ModConfigEdit(second, "pandamart.ini", "ini", "empire", "sale_at_operation_percent", "81", "number");
    var json = new ModConfigEdit(root, "vi_emotes.json", "json", "settings", "wheel_key", "F9", "string");
    var auto = json with { Key = "party_auto", Value = "true", ValueType = "boolean" };
    var volume = json with { Key = "music_volume", Value = "0.55", ValueType = "number" };
    var toml = new ModConfigEdit(root, "LeonidaSub.toml", "toml", "general", "ui_language", "zh-Hans", "string");
    var scale = toml with { Section = "render", Key = "ui_scale", Value = "2", ValueType = "number" };
    var txt = new ModConfigEdit(second, "settings.txt", "txt", "", "key_open", "7b", "string");
    const string original = "# Key\r\n  menukey  =  F2 \t# mine\r\nPhoneOnly=0";
    File.WriteAllText(At(ini), original, new UTF8Encoding(true));
    Put(sale, "[other]\nsale_at_operation_percent=78\n[empire] ;comment\nsale_at_operation_percent = 60  ;old\n");
    const string emotes = """{ "标题": [1, {"extra":null}], "settings": { "wheel_key": "\u0042", "party_auto":false, "music_volume": 1.0, "version": 5 } }""";
    Put(json, emotes);
    const string leonida = "[general]\nui_language = \"auto\" # ui\n[render]\nhdr_white_level = { mode = \"auto\" }\nui_scale = 1.0   # size\n[hotkeys]\npanel_vk = 0xDC";
    Put(toml, leonida);
    const string trainer = "# credit\nkey_open=77\nvalue.old=42\ntemper_orig=2,1;3,4\n";
    File.WriteAllText(At(txt), trainer, Encoding.Unicode);
    Check(ModConfigFiles.Read(ini) == "F2" && ModConfigFiles.Read(phone) == "0", "JF");
    Check(ModConfigFiles.Read(json) == "B" && ModConfigFiles.Read(auto) == "false", "JSON decode");
    Check(ModConfigFiles.Read(sale) == "60" && ModConfigFiles.Read(toml) == "auto", "sections");
    Check(ModConfigFiles.Read(txt) == "77", "WorldSmith");
    int commits = 0;
    ModConfigFiles.Apply([ini, phone, sale, json, auto, volume, toml, scale, txt], () =>
    {
        Check(ModConfigFiles.Read(txt) == "7b" && ModConfigFiles.Read(phone) == "1", "commit order");
        Reject(() => Put(ini, "raced"), "external writer during commit");
        commits++;
    });
    Check(commits == 1, "one commit");
    Check(Text(ini) == original.Replace("F2", "F24").Replace("=0", "=1") &&
        File.ReadAllBytes(At(ini)).AsSpan().StartsWith(Encoding.UTF8.Preamble), "whitespace and BOM");
    Check(Text(sale) == "[other]\nsale_at_operation_percent=78\n[empire] ;comment\nsale_at_operation_percent = 81  ;old\n", "INI section");
    Check(Text(json) == emotes.Replace("\\u0042", "F9").Replace("false", "true").Replace("1.0", "0.55"), "JSON slice");
    Check(Text(toml) == leonida.Replace("auto\" #", "zh-Hans\" #").Replace("1.0", "2.0"), "TOML slice");
    Check(Text(txt) == trainer.Replace("77", "7b") &&
        File.ReadAllBytes(At(txt)).AsSpan().StartsWith(Encoding.Unicode.Preamble), "UTF16 text");
    var editor = ini with { File = "modmee.ini", Key = "editor_key", Value = "F11" };
    Put(editor, "; controls\npad=1\n[other]\neditor_key=HOME");
    Check(ModConfigFiles.Read(editor) == null, "missing key");
    Apply(editor);
    Check(Text(editor) == "; controls\npad=1\neditor_key=F11\n[other]\neditor_key=HOME", "add key");
    var nested = json with { Section = "settings.sub", Value = "引号\"和\\斜杠" };
    Apply(nested);
    Check(ModConfigFiles.Read(nested) == nested.Value && ModConfigFiles.Read(json) == "F9", "nested insert");
    var addTable = toml with { Section = "new.sub", Value = "a # title" };
    Apply(addTable);
    Check(ModConfigFiles.Read(addTable) == addTable.Value, "toml section insert");
    foreach (var edit in new[] { toml, json })
    {
        var deep = edit with { Section = string.Join('.', Enumerable.Repeat(new string('_', 64), 8)), Key = "-lang" };
        Apply(deep);
        Check(ModConfigFiles.Read(deep) == deep.Value, "maximum depth and segment length");
        Reject(() => Apply(deep with { Section = deep.Section + ".too_deep" }), "section too deep");
    }
    var rollback = ini with { Value = "F3" };
    var other = sale with { Value = "1" };
    string saved = Text(ini), saved2 = Text(sale);
    Reject(() => ModConfigFiles.Apply([rollback, other], () =>
    {
        Check(ModConfigFiles.Read(ini) == "F3" && ModConfigFiles.Read(sale) == "1", "rollback after replacement");
        throw new IOException();
    }), "commit failure");
    Check(Text(ini) == saved && Text(sale) == saved2, "rollback all");
    var expected = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(At(sale)))).ToLowerInvariant();
    Check(ModConfigFiles.Read(sale with { ExpectedSha256 = expected }) == "81", "matching snapshot");
    Put(sale, saved2 + "# external");
    Reject(() => Apply(rollback, other with { ExpectedSha256 = expected }), "stale snapshot");
    Check(Text(ini) == saved && Text(sale) == saved2 + "# external", "preflight all");
    using (File.Open(At(sale), FileMode.Open, FileAccess.Read, FileShare.Read))
        Reject(() => Apply(rollback, other), "locked second file");
    Check(Text(ini) == saved, "locked file rollback");
    Reject(() => Apply(ini, ini with { Key = "menukey" }), "duplicate binding");
    foreach (string file in new[] { "/file.ini", "../file.ini", "..\\file.ini", "a//file.ini", "a:stream.ini", "NUL.ini",
        "COM2.ini", "x./x.ini", "setup.cmd", At(ini), "\\\\?\\G:\\foo.ini", "missing.ini" })
        Reject(() => Apply(ini with { File = file }), "path " + file);
    Check(!File.Exists(Path.Combine(root, "missing.ini")), "never create");
    Reject(() => Apply(txt with { Section = "s" }), "TXT section");
    Reject(() => Apply(ini with { Value = "F1\nOther=1" }), "line injection");
    Reject(() => Apply(phone with { Value = "2" }), "bad boolean");
    Reject(() => Apply(volume with { Value = "1e999" }), "non-finite");
    foreach (string bad in new[] { """{"a":[{"x":1,"x":1}]}""", """{"settings":[] }""", """{"settings":{"wheel_key":1}}""",
        """{"settings":{},"\u0073ettings":{}}""", "[]", "null", "{bad" })
    {
        Put(json, bad);
        Reject(() => Apply(json), "JSON " + bad);
    }
    foreach (string bad in new[] { "[a]\nx=1\nx=2", "[a]\n[a]", "[[a]]", "x='''bad'''", "x=[1,2]",
        "x=abc", "x=1\n[x.a]", "x={a=1,a=2}", "x=\"missing", "[general]\nui_language=false", "wrong line" })
    {
        Put(toml, bad);
        Reject(() => Apply(toml), "TOML " + bad);
    }
    Put(ini, "MenuKey=F1\nmenuKey=F2");
    Reject(() => ModConfigFiles.Read(ini), "duplicate key");
    File.WriteAllBytes(At(ini), [0xfe, 0xca]);
    Reject(() => Apply(ini), "invalid UTF8");
    File.WriteAllBytes(At(ini), new byte[1024 * 1024 + 1]);
    Reject(() => Apply(ini), "too large");
    var alias = sale with { Root = root, File = "alias.ini" };
    Check(CreateHardLinkW(At(alias), At(sale), IntPtr.Zero), "hard link fixture");
    Reject(() => Apply(alias), "hard-linked file");
    File.Delete(At(alias));
    string link = Path.Combine(root, "linked");
    try
    {
        Directory.CreateSymbolicLink(link, second);
        Reject(() => ModConfigFiles.Read(sale with { Root = link }), "linked root");
        Reject(() => Apply(sale with { Root = root, File = "linked/pandamart.ini" }), "linked parent");
        File.CreateSymbolicLink(At(alias), At(sale));
        Reject(() => Apply(alias), "linked file");
    }
    catch (Exception e) when (e is UnauthorizedAccessException || e is IOException && (e.HResult & 0xffff) == 1314)
    {
        Console.WriteLine("SKIP symbolic links: privilege unavailable");
    }
    finally
    {
        if (Directory.Exists(link)) Directory.Delete(link);
        if (File.Exists(At(alias))) File.Delete(At(alias));
    }
    if (args is [string panda, string leonidaSource, string nativeInput])
    {
        foreach (var (source, edit, before) in new[] { (panda, sale, "60"), (leonidaSource, toml, "auto"), (nativeInput, ini, "F2") })
        {
            File.WriteAllBytes(At(edit), File.ReadAllBytes(source));
            Check(ModConfigFiles.Read(edit) == before, edit.File + " upstream default");
            Apply(edit);
            Check(ModConfigFiles.Read(edit) == edit.Value, edit.File + " upstream update");
        }
    }
    if (Environment.GetEnvironmentVariable("GTAVI_CONFIG_TEST_JUNCTION") is { } junction)
    {
        RequireLinkedRoot(junction);
        void RequireLinkedRoot(string path)
        {
            Check(File.Exists(Path.Combine(path, "p.ini")), "junction fixture");
            Reject(() => ModConfigFiles.Read(sale with { Root = path, File = "p.ini" }), "junction root");
            Reject(() => ModConfigFiles.Read(sale with { Root = Path.GetDirectoryName(path)!,
                File = Path.GetFileName(path) + "/p.ini" }), "junction parent");
        }
    }
    Check(!Directory.EnumerateFiles(root, "*.tmp*", SearchOption.AllDirectories).Any(), "no temp files");
    Console.WriteLine($"PASS {checks} checks");
}
finally { Directory.Delete(root, true); }

[DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
static extern bool CreateHardLinkW(string name, string existing, IntPtr security);
