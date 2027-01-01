using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LauncherVI;

internal sealed partial class LauncherSkin
{
    // Derived only from validated package XML. Reuse the accepted snapshot when applying
    // a page or changing width, so later disk edits cannot change an active layout.
    [JsonIgnore] internal Dictionary<string, SkinLayoutNode[]> ParsedLayouts { get; } = new(StringComparer.Ordinal);
    [JsonIgnore] internal Dictionary<string, SkinNavigationBar> NavigationBars { get; } = new(StringComparer.Ordinal);
    [JsonIgnore] internal List<SkinLayoutStyle> ParsedStyles { get; } = new();
    [JsonIgnore] internal HashSet<string> AnimatedWebP { get; } = new(StringComparer.Ordinal);
    [JsonIgnore] internal Dictionary<string, string> SlotIcons { get; } = new(StringComparer.Ordinal);
    [JsonIgnore] internal bool AlbumOverview { get; set; }
}

/// <summary>Pure managed validation shared by local import, updates and every installed-pack reload.</summary>
internal static class LauncherSkinValidation
{
    private const int MaxXmlBytes = SkinLayoutXml.MaxBytes;
    private const int MaxXmlFiles = 48;
    private const int MaxXmlTotalBytes = 4 * 1024 * 1024;
    internal const int MaxHtmlBytes = 4 * 1024 * 1024;
    internal const int MaxIconBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void Validate(LauncherSkin skin, string rootPath, IReadOnlySet<string> inventory,
        HashSet<string> referencedFiles, IReadOnlyList<string> optionalFiles, bool hasLegacyContent)
    {
        if (skin.LayoutVersion <= 0 || skin.Layouts is null || skin.Styles is null ||
            skin.Assets is null || skin.Backgrounds is null || skin.Sounds is null ||
            skin.Animations is null || skin.Appearance is null)
            throw Invalid("A skin needs a positive layoutVersion and non-null collections.", rootPath);

        skin.ParsedLayouts.Clear();
        skin.NavigationBars.Clear();
        skin.ParsedStyles.Clear();
        skin.AnimatedWebP.Clear();
        skin.SlotIcons.Clear();
        skin.AlbumOverview = false;
        ValidateAppearance(skin.Appearance, rootPath);
        if (skin.Layouts.Count + skin.Styles.Count > MaxXmlFiles)
            throw Invalid($"A skin may reference up to {MaxXmlFiles} XML files.", rootPath);
        if (skin.Assets.Count > inventory.Count || skin.Backgrounds.Count > 256)
            throw Invalid("Too many skin resource references.", rootPath);

        // Legacy scene inputs are not automatically exposed to web backgrounds.
        foreach (var path in referencedFiles)
        {
            if (path.Contains('%') || path.Contains('#'))
                throw Invalid("Skin paths cannot contain URL escapes or fragments.", path);
        }
        foreach (var path in optionalFiles)
        {
            if (!IsAsset(Extension(path)) && Extension(path) is not (".opus" or ".woff"))
                throw Invalid("Unsupported optional resource type.", path);
        }

        foreach (var (kind, preset) in skin.Animations)
        {
            if (kind is not ("intro" or "loading" or "page" or "dialog" or "control") ||
                preset is not ("native" or "none" or "fade" or "slide" or "classic" or "layers" or "coast" or "blocks"))
                throw Invalid("Unknown animation channel or preset.", kind);
        }

        var checkedFiles = new HashSet<string>(StringComparer.Ordinal);
        var assets = new HashSet<string>(StringComparer.Ordinal);
        var xmlFiles = new HashSet<string>(StringComparer.Ordinal);
        int xmlBytes = 0;

        void Register(string path, bool allowed)
        {
            ValidateResourceName(path, rootPath);
            if (!allowed || !inventory.Contains(path))
                throw Invalid("A skin resource is missing, mis-cased or has an unsupported extension.", path);
            referencedFiles.Add(path);
            if (checkedFiles.Add(path))
                CheckHeader(rootPath, path, skin.AnimatedWebP);
        }

        string Xml(string path)
        {
            Register(path, Extension(path) == ".xml");
            if (!xmlFiles.Add(path))
                throw Invalid("Duplicate XML resource.", path);
            var text = ReadXml(rootPath, path, out int byteCount);
            xmlBytes += byteCount;
            if (xmlBytes > MaxXmlTotalBytes)
                throw Invalid($"Combined skin XML exceeds {MaxXmlTotalBytes} bytes.", path);
            return text;
        }

        foreach (var path in skin.Assets)
        {
            Register(path, IsAsset(Extension(path)));
            if (!assets.Add(path)) throw Invalid("Duplicate asset path.", path);
        }
        // An optional asset index keeps the v2 manifest readable by older clients.
        if (assets.Contains("icons/slots.json")) ReadSlotIcons(skin, rootPath, assets);
        if (skin.LauncherIcon is { } icon)
        {
            Register(icon, Extension(icon) == ".png");
            using var stream = OpenResource(rootPath, icon);
            ValidateIconHeader(stream, icon);
        }
        foreach (var (page, path) in skin.Backgrounds)
        {
            bool poster = page is "default.light" or "default.dark";
            if (!poster && page != "default" && !IsPage(page))
                throw Invalid("Unknown background page.", page);
            Register(path, poster ? Extension(path) is ".png" or ".jpg" or ".jpeg" : IsBackground(Extension(path)));
        }
        if (skin.ImageAspectRatio is { } aspect && (!double.IsFinite(aspect) || aspect is < 0.25 or > 4 ||
            !skin.Backgrounds.Values.Any(path => Extension(path) is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp")))
            throw Invalid("Invalid image aspect ratio or no image to scale.", rootPath);
        foreach (var (kind, path) in skin.Sounds)
        {
            if (kind is not ("click" or "back" or "select" or "toggleOn" or "toggleOff" or "sliderDrag"
                or "sliderRelease" or "expand" or "collapse" or "success" or "error"))
                throw Invalid("Unknown sound event.", kind);
            Register(path, Extension(path) is ".mp3" or ".wav" or ".m4a");
        }

        try
        {
            foreach (var (page, path) in skin.Layouts)
            {
                if (!IsPage(page) && !IsSubpageNavigation(page)) throw Invalid("Unknown layout page.", page);
                skin.ParsedLayouts.Add(page, SkinLayoutXml.ParseLayout(Xml(path), page, out var bar));
                if (bar is not null) skin.NavigationBars.Add(page, bar);
            }
            foreach (var path in skin.Styles)
            {
                foreach (var style in SkinLayoutXml.ParseStyles(Xml(path)))
                {
                    if (style.FontAsset is { } font &&
                        (!assets.Contains(font) || Extension(font) is not (".ttf" or ".otf")))
                        throw Invalid("A style font must be a TTF or OTF declared in skin.assets.", path);
                    skin.ParsedStyles.Add(style);
                }
            }
        }
        catch (InvalidDataException error)
        {
            throw new LauncherThemePackValidationException("Invalid skin XML.", rootPath, error);
        }

        if (!hasLegacyContent && skin.LauncherIcon is null && skin.SlotIcons.Count == 0 && skin.Layouts.Count == 0 && skin.Styles.Count == 0 &&
            skin.Backgrounds.Count == 0 && skin.Animations.Count == 0 && skin.Sounds.Count == 0 &&
            skin.Appearance is { WindowStyle: "user", Mode: "user", CornerRadius: null, Light: null, Dark: null,
                HomeLayout: "native", SettingsLayout: "native", WidgetStyle: "native", Material: "native" })
            throw Invalid("A theme must provide at least one usable feature.", rootPath);
    }

    private static void ReadSlotIcons(LauncherSkin skin, string root, HashSet<string> assets)
    {
        const string index = "icons/slots.json";
        using var source = OpenResource(root, index);
        if (source.Length > 16384) throw Invalid("Icon index exceeds 16 KiB.", index);
        try
        {
            using var doc = JsonDocument.Parse(source, new JsonDocumentOptions { MaxDepth = 2 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Invalid("Expected an icon map.", index);
            var checkedIcons = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in doc.RootElement.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.String)
                    throw Invalid("Expected an icon path.", index);
                string value = field.Value.GetString()!;
                if (field.Name == "overview" && value == "album" && !skin.AlbumOverview)
                {
                    skin.AlbumOverview = true;
                    continue;
                }
                if (field.Name is not ("navigation.home" or "navigation.database" or "navigation.workshop" or
                    "navigation.settings" or "settings.personalization" or "settings.account" or "settings.general" or
                    "settings.gamedirectory" or "settings.widgets" or "settings.repositorysection" or "settings.savessection" or
                    "settings.connection" or "settings.notifications" or "settings.launchparams" or "settings.precompile" or
                    "settings.updates" or "settings.aiintegration" or "settings.about") ||
                    !assets.Contains(value) || Extension(value) != ".png" || !skin.SlotIcons.TryAdd(field.Name, value))
                    throw Invalid("Unknown or duplicate icon target, or undeclared PNG.", index);
                if (!checkedIcons.Add(value)) continue;
                using var icon = OpenResource(root, value);
                ValidateIconHeader(icon, value);
            }
            if (skin.AlbumOverview && !skin.SlotIcons.Keys.Any(k => k.StartsWith("settings.", StringComparison.Ordinal)))
                throw Invalid("Album overview needs a settings icon.", index);
        }
        catch (JsonException ex) { throw new LauncherThemePackValidationException("Invalid icon map.", index, ex); }
    }

    private static void ValidateAppearance(LauncherSkinAppearance appearance, string rootPath)
    {
        if (appearance.WindowStyle is not ("user" or "windows10" or "windows11" or "custom") ||
            appearance.Mode is not ("user" or "light" or "dark") ||
            appearance.HomeLayout is not ("native" or "centered" or "left") ||
            appearance.SettingsLayout is not ("native" or "tiles" or "list" or "sidebar" or "tabs") ||
            appearance.WidgetStyle is not ("native" or "bevel" or "flat") ||
            appearance.Material is not ("native" or "glass") ||
            (appearance.WindowStyle == "custom") != appearance.CornerRadius.HasValue ||
            appearance.CornerRadius is double radius && (!double.IsFinite(radius) || radius < 0 || radius > 48))
            throw Invalid("Unsupported window style, appearance mode or corner radius.", rootPath);

        if (appearance.Light is { IsValid: false } || appearance.Dark is { IsValid: false })
            throw Invalid("A palette must specify at least one #RRGGBB color.", rootPath);
    }

    // Also check the bytes which will be decoded, in case a file changed after import.
    internal static Task<byte[]> ReadIconAsync(string root, string path, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var source = OpenResource(root, path);
            ValidateIconHeader(source, path);
            var data = new byte[checked((int)source.Length)];
            await source.ReadExactlyAsync(data, token).ConfigureAwait(false);
            return data;
        }, token);

    internal static void ValidateIconHeader(Stream source, string path)
    {
        Span<byte> header = stackalloc byte[24];
        if (source.Length > MaxIconBytes || source.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length ||
            header[..12] is not [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13] ||
            !header[12..16].SequenceEqual("IHDR"u8) || !header[16..20].SequenceEqual(header[20..24]) ||
            BinaryPrimitives.ReadUInt32BigEndian(header[16..]) is < 16 or > 1024)
            throw Invalid("Launcher icon must be a square PNG (16 to 1024 px, up to 4 MiB).", path);
        source.Position = 0;
    }

    private static bool IsSubpageNavigation(string value)
    {
        if (!value.StartsWith("navigation.", StringComparison.Ordinal)) return false;
        var page = value["navigation.".Length..];
        return page.Contains('.') && !page.StartsWith("navigation.", StringComparison.Ordinal) && IsPage(page);
    }

    private static bool IsPage(string value)
    {
        int dot = value.IndexOf('.');
        string root = dot < 0 ? value : value[..dot];
        return root is "home" or "database" or "workshop" or "settings" or "navigation" &&
            (dot < 0 || value.Length - dot - 1 is >= 1 and <= 64 &&
             value[(dot + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'));
    }

    private static string Extension(string? path) => Path.GetExtension(path)?.ToLowerInvariant() ?? string.Empty;

    private static bool IsBackground(string extension) => extension is
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".mp4" or ".webm" or ".html" or ".htm";

    private static bool IsAsset(string extension) => IsBackground(extension) || extension is
        ".js" or ".css" or ".json" or ".woff2" or ".ttf" or ".otf" or ".wav" or ".mp3" or ".m4a";

    private static void ValidateResourceName(string path, string rootPath)
    {
        LauncherThemePackStore.ValidateRelativePath(path, rootPath);
        if (path.Contains('%') || path.Contains('#') || path.Equals("theme.json", StringComparison.OrdinalIgnoreCase))
            throw Invalid("Skin resources cannot reference theme.json or contain URL escapes or fragments.", path);
    }

    // This is a path boundary, not an access grant. Runtimes only request files on their own
    // manifest-derived allowlist, then recheck each directory in case it changed after install.
    internal static string ResolveResourcePath(string rootPath, string relativePath)
    {
        ValidateResourceName(relativePath, rootPath);
        string full = LauncherThemePackStore.GetContainedPath(rootPath, relativePath);
        string parent = Path.GetFullPath(rootPath);
        foreach (var segment in relativePath.Split('/'))
        {
            var attributes = File.GetAttributes(parent);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw Invalid("A skin resource directory must be a normal directory.", relativePath);
            parent = Path.Combine(parent, segment);
        }
        var info = new FileInfo(full);
        if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            info.Length is <= 0 or > LauncherThemePackStore.MaxSingleFileBytes)
            throw Invalid("Invalid skin resource file.", relativePath);
        return full;
    }

    internal static FileStream OpenResource(string rootPath, string relativePath)
    {
        var stream = File.Open(ResolveResourcePath(rootPath, relativePath), FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (stream.Length is <= 0 or > LauncherThemePackStore.MaxSingleFileBytes)
                throw Invalid("Invalid skin resource size.", relativePath);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static string ReadXml(string rootPath, string relativePath) => ReadXml(rootPath, relativePath, out _);

    private static string ReadXml(string rootPath, string relativePath, out int byteCount)
    {
        if (Extension(relativePath) != ".xml")
            throw Invalid("Expected a skin XML file.", relativePath);
        using var stream = OpenResource(rootPath, relativePath);
        if (stream.Length > MaxXmlBytes)
            throw Invalid($"Skin XML exceeds {MaxXmlBytes} bytes.", relativePath);
        byteCount = checked((int)stream.Length);
        byte[] data = new byte[byteCount];
        stream.ReadExactly(data);
        ReadOnlySpan<byte> span = data;
        if (span.StartsWith(Encoding.UTF8.Preamble)) span = span[Encoding.UTF8.Preamble.Length..];
        try { return Utf8.GetString(span); }
        catch (DecoderFallbackException error)
        {
            throw new LauncherThemePackValidationException("Skin XML must use UTF-8.", relativePath, error);
        }
    }

    private static void CheckHeader(string rootPath, string relativePath, HashSet<string> animatedWebP)
    {
        string extension = Extension(relativePath);
        if (extension is ".xml" or ".js" or ".css" or ".json") return;
        using var stream = OpenResource(rootPath, relativePath);
        if (extension is ".html" or ".htm")
        {
            if (stream.Length > MaxHtmlBytes)
                throw Invalid($"Skin HTML exceeds {MaxHtmlBytes} bytes.", relativePath);
            using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false);
            Span<char> chars = stackalloc char[1024];
            try
            {
                int count;
                while ((count = reader.Read(chars)) > 0)
                    if (chars[..count].Contains('\0')) throw Invalid("Invalid HTML text.", relativePath);
            }
            catch (DecoderFallbackException error)
            {
                throw new LauncherThemePackValidationException("Skin HTML must use UTF-8.", relativePath, error);
            }
            return;
        }
        Span<byte> buffer = stackalloc byte[extension == ".webp" ? 30 : 12];
        ReadOnlySpan<byte> header = buffer[..stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)];
        bool valid = extension switch
        {
            ".png" => header is [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..],
            ".jpg" or ".jpeg" => header is [0xff, 0xd8, 0xff, ..],
            ".gif" => header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8),
            ".webp" => header.StartsWith("RIFF"u8) && header.Length >= 12 && header[8..12].SequenceEqual("WEBP"u8),
            ".mp4" or ".m4a" => header.Length >= 12 && header[4..8].SequenceEqual("ftyp"u8),
            ".webm" => header is [0x1a, 0x45, 0xdf, 0xa3, ..],
            ".ttf" => header is [0, 1, 0, 0, ..] || header.StartsWith("true"u8),
            ".otf" => header.StartsWith("OTTO"u8),
            ".woff2" => header.StartsWith("wOF2"u8),
            ".wav" => (header.StartsWith("RIFF"u8) || header.StartsWith("RF64"u8)) &&
                header.Length >= 12 && header[8..].SequenceEqual("WAVE"u8),
            ".mp3" => header.StartsWith("ID3"u8) || header.Length >= 2 && header[0] == 0xff && (header[1] & 0xe0) == 0xe0,
            _ => false
        };
        if (!valid) throw Invalid("Skin resource header does not match its file type.", relativePath);
        // WebP extended file header, VP8X Animation flag. A still WebP is not a motion feature.
        if (extension == ".webp" && header.Length >= 30 && header[12..16].SequenceEqual("VP8X"u8) &&
            header[16..20] is [10, 0, 0, 0] && (header[20] & 2) != 0)
            animatedWebP.Add(relativePath);
    }

    private static LauncherThemePackValidationException Invalid(string message, string path) => new(message, path);
}
