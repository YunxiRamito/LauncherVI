using System.IO;
using System.Runtime.CompilerServices;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

// Share the decoded PNG across the overview, category rail and navigation links.
// The visual receiving the result belongs only to this mount, even after a theme change.
internal static class SkinSlotArt
{
    private static readonly ConditionalWeakTable<LauncherThemePack, Dictionary<string, Task<BitmapImage?>>> Cache = new();

    internal static Grid? Create(LauncherThemePack? pack, string key, string glyph, double size)
    {
        if (pack?.Skin is not { } skin || !skin.SlotIcons.TryGetValue(key, out var path)) return null;
        var fallback = new FontIcon
        {
            Glyph = glyph, FontSize = Math.Min(24, size * .8),
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets")
        };
        var holder = new Grid
        {
            Width = size, Height = size, IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { fallback }
        };
        AutomationProperties.SetAccessibilityView(holder, AccessibilityView.Raw);
        var tasks = Cache.GetOrCreateValue(pack);
        int pixels = size >= 40 ? 160 : 96;
        string cacheKey = pixels + ":" + path;
        if (!tasks.TryGetValue(cacheKey, out var task)) tasks[cacheKey] = task = DecodeAsync(pack.RootPath, path, pixels);
        _ = MountAsync(holder, task);
        return holder;
    }

    private static async Task MountAsync(Grid holder, Task<BitmapImage?> task)
    {
        if (await task is not { } bitmap) return;
        var image = new Image { Source = bitmap, Stretch = Stretch.Uniform };
        AutomationProperties.SetAccessibilityView(image, AccessibilityView.Raw);
        holder.Children.Clear();
        holder.Children.Add(image);
    }

    private static async Task<BitmapImage?> DecodeAsync(string root, string path, int pixels)
    {
        try
        {
            using var file = await Task.Run(() => LauncherSkinValidation.OpenResource(root, path));
            LauncherSkinValidation.ValidateIconHeader(file, path);
            using var stream = file.AsRandomAccessStream();
            var image = new BitmapImage { AutoPlay = false, DecodePixelWidth = pixels };
            await image.SetSourceAsync(stream);
            return image.PixelWidth > 0 && image.PixelHeight > 0 ? image : null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            LauncherLog.Write("theme", $"Using system glyph ({error.GetType().Name}).");
            return null;
        }
    }
}
