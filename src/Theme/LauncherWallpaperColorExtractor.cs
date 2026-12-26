using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using LauncherVI.Engine;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace LauncherVI;

/// <summary>
/// Extracts a cohesive, vibrant accent color (<c>#RRGGBB</c>) from the active wallpaper
/// so "Follow wallpaper accent" can re-tint the entire launcher palette smoothly.
/// Priority: pixel-based vibrancy histogram from preview/image -> Wallpaper Engine
/// <c>project.json</c> <c>schemecolor</c> fallback.
/// </summary>
internal static class LauncherWallpaperColorExtractor
{
    private const int SampleDimension = 64;
    private const int HueBuckets = 24;
    private static readonly ConcurrentDictionary<string, string?> Cache = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<string?> ExtractAsync(ActiveWallpaper? wallpaper, CancellationToken cancellation = default)
    {
        if (wallpaper is null)
            return null;

        string key = BuildCacheKey(wallpaper);
        if (Cache.TryGetValue(key, out string? cached))
            return cached;

        string? result = await Task.Run(async () =>
        {
            string? imagePath = wallpaper.Kind == WallpaperMediaKind.Image
                ? wallpaper.MainPath
                : wallpaper.PreviewPath;

            if (!string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
            {
                string? fromPixels = await ExtractFromImageFileAsync(imagePath, cancellation).ConfigureAwait(false);
                if (fromPixels is not null)
                    return fromPixels;
            }

            if (!string.IsNullOrWhiteSpace(wallpaper.ProjectDir))
            {
                string? fromScheme = TryReadProjectSchemeColor(wallpaper.ProjectDir);
                if (fromScheme is not null)
                    return fromScheme;
            }

            return null;
        }, cancellation).ConfigureAwait(false);

        if (!cancellation.IsCancellationRequested && result is not null)
        {
            if (Cache.Count > 128)
                Cache.Clear();
            // Preserve any actual video frame received while the preview was being decoded.
            return Cache.GetOrAdd(key, result);
        }
        return result;
    }

    internal static void RememberColor(ActiveWallpaper? wallpaper, string hex)
    {
        if (wallpaper is null || !LauncherPalette.TryParseColor(hex, out _))
            return;
        string key = BuildCacheKey(wallpaper);
        Cache[key] = hex;
    }

    private static string BuildCacheKey(ActiveWallpaper wallpaper)
    {
        string target = wallpaper.PreviewPath.Length > 0 ? wallpaper.PreviewPath : wallpaper.MainPath;
        long ticks = 0;
        try
        {
            if (target.Length > 0 && File.Exists(target))
                ticks = File.GetLastWriteTimeUtc(target).Ticks;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return $"{wallpaper.Mode}|{wallpaper.ProjectDir}|{target}|{ticks}";
    }

    private static async Task<string?> ExtractFromImageFileAsync(string path, CancellationToken cancellation)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > 32L * 1024 * 1024)
                return null;

            byte[] fileBytes = await File.ReadAllBytesAsync(path, cancellation).ConfigureAwait(false);
            using var memory = new MemoryStream(fileBytes, writable: false);
            using IRandomAccessStream stream = memory.AsRandomAccessStream();

            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
            uint srcW = decoder.PixelWidth;
            uint srcH = decoder.PixelHeight;
            if (srcW == 0 || srcH == 0)
                return null;

            uint dstW = Math.Clamp(srcW, 1u, (uint)SampleDimension);
            uint dstH = Math.Clamp(srcH, 1u, (uint)SampleDimension);
            var transform = new BitmapTransform
            {
                ScaledWidth = dstW,
                ScaledHeight = dstH,
                InterpolationMode = BitmapInterpolationMode.Linear,
            };

            PixelDataProvider provider = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);

            byte[] bgra = provider.DetachPixelData();
            return QuantizeDominantAccent(bgra);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or ArgumentException or OperationCanceledException)
        {
            return null;
        }
    }

    internal static string? QuantizeDominantAccent(byte[] bgra)
    {
        if (bgra.Length < 4)
            return null;

        double[] weightSum = new double[HueBuckets];
        double[] rSum = new double[HueBuckets];
        double[] gSum = new double[HueBuckets];
        double[] bSum = new double[HueBuckets];

        double fallbackWeight = 0, fbR = 0, fbG = 0, fbB = 0;

        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            byte a = bgra[i + 3];
            if (a < 128)
                continue;
            byte b = bgra[i];
            byte g = bgra[i + 1];
            byte r = bgra[i + 2];

            RgbToHsl(r, g, b, out double h, out double s, out double l);
            if (l is < 0.08 or > 0.94)
                continue;

            if (s < 0.14)
            {
                if (l is >= 0.22 and <= 0.78)
                {
                    fallbackWeight += 1;
                    fbR += r;
                    fbG += g;
                    fbB += b;
                }
                continue;
            }

            // Favor vivid, mid-luminance colors over dark shadows and pale highlights.
            double lumWeight = Math.Max(0.15, 1.0 - Math.Abs(l - 0.52) * 1.45);
            double satWeight = 0.25 + s * s * 1.8;
            double w = lumWeight * satWeight;

            int bucket = (int)Math.Floor(((h % 360.0 + 360.0) % 360.0) / (360.0 / HueBuckets));
            if (bucket >= HueBuckets) bucket = HueBuckets - 1;
            weightSum[bucket] += w;
            rSum[bucket] += r * w;
            gSum[bucket] += g * w;
            bSum[bucket] += b * w;
        }

        int bestBucket = -1;
        double bestWeight = 0;
        for (int i = 0; i < HueBuckets; i++)
        {
            if (weightSum[i] > bestWeight)
            {
                bestWeight = weightSum[i];
                bestBucket = i;
            }
        }

        double avgR, avgG, avgB;
        if (bestBucket >= 0 && bestWeight > 0.5)
        {
            avgR = rSum[bestBucket] / bestWeight;
            avgG = gSum[bestBucket] / bestWeight;
            avgB = bSum[bestBucket] / bestWeight;
        }
        else if (fallbackWeight > 0)
        {
            avgR = fbR / fallbackWeight;
            avgG = fbG / fallbackWeight;
            avgB = fbB / fallbackWeight;
        }
        else
        {
            return null;
        }

        return NormalizeAccentHex(avgR, avgG, avgB);
    }

    private static string? TryReadProjectSchemeColor(string projectDir)
    {
        string projectFile = Path.Combine(projectDir, "project.json");
        if (!File.Exists(projectFile))
            return null;
        try
        {
            string raw = File.ReadAllText(projectFile);
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            if (!doc.RootElement.TryGetProperty("general", out var general) || general.ValueKind != JsonValueKind.Object ||
                !general.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object ||
                !props.TryGetProperty("schemecolor", out var scheme) || scheme.ValueKind != JsonValueKind.Object ||
                !scheme.TryGetProperty("value", out var valProp) || valProp.ValueKind != JsonValueKind.String)
                return null;

            string[] parts = (valProp.GetString() ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
                return null;
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double r) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double g) ||
                !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double b))
                return null;

            // Skip default black / near-black / pure white placeholders.
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            if (max < 0.08 || (min > 0.92 && max - min < 0.05))
                return null;

            return NormalizeAccentHex(Math.Clamp(r, 0, 1) * 255.0, Math.Clamp(g, 0, 1) * 255.0, Math.Clamp(b, 0, 1) * 255.0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string NormalizeAccentHex(double r, double g, double b)
    {
        RgbToHsl(r, g, b, out double h, out double s, out double l);
        // Ensure a pleasant, vivid UI accent without neon clipping or muddy dark brown.
        double normS = s < 0.08 ? s : Math.Clamp(s, 0.42, 0.84);
        double normL = Math.Clamp(l, 0.48, 0.64);
        HslToRgb(h, normS, normL, out byte nr, out byte ng, out byte nb);
        return $"#{nr:X2}{ng:X2}{nb:X2}";
    }

    private static void RgbToHsl(double r, double g, double b, out double h, out double s, out double l)
    {
        double rn = r / 255.0, gn = g / 255.0, bn = b / 255.0;
        double max = Math.Max(rn, Math.Max(gn, bn));
        double min = Math.Min(rn, Math.Min(gn, bn));
        l = (max + min) * 0.5;
        double d = max - min;
        if (d < 1e-6)
        {
            h = 0;
            s = 0;
            return;
        }
        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        if (Math.Abs(max - rn) < 1e-6)
            h = ((gn - bn) / d + (gn < bn ? 6.0 : 0.0)) * 60.0;
        else if (Math.Abs(max - gn) < 1e-6)
            h = ((bn - rn) / d + 2.0) * 60.0;
        else
            h = ((rn - gn) / d + 4.0) * 60.0;
    }

    private static void HslToRgb(double h, double s, double l, out byte r, out byte g, out byte b)
    {
        double hn = ((h % 360.0) + 360.0) % 360.0 / 360.0;
        if (s <= 1e-6)
        {
            byte v = (byte)Math.Clamp(Math.Round(l * 255.0), 0, 255);
            r = g = b = v;
            return;
        }
        double q = l < 0.5 ? l * (1.0 + s) : l + s - l * s;
        double p = 2.0 * l - q;
        static double Channel(double p, double q, double t)
        {
            if (t < 0) t += 1.0;
            if (t > 1) t -= 1.0;
            if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
            return p;
        }
        r = (byte)Math.Clamp(Math.Round(Channel(p, q, hn + 1.0 / 3.0) * 255.0), 0, 255);
        g = (byte)Math.Clamp(Math.Round(Channel(p, q, hn) * 255.0), 0, 255);
        b = (byte)Math.Clamp(Math.Round(Channel(p, q, hn - 1.0 / 3.0) * 255.0), 0, 255);
    }
}
