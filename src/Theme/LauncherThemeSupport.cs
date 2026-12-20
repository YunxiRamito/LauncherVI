using System.Runtime.InteropServices;

namespace LauncherVI;

internal static class LauncherThemeSupport
{
    // The player maps each pack's assets through ICoreWebView2_3.
    private static readonly Version Minimum = new(89, 0, 774, 44);
    internal static string? RuntimeVersion { get; } = DetectRuntime();
    internal static bool IsSupported { get; } = SupportsVersion(RuntimeVersion);

    internal static bool SupportsVersion(string? value)
    {
        // The loader can append a channel name, e.g. "123.0.2420.65 beta".
        if (string.IsNullOrWhiteSpace(value)) return false;
        string number = value.Trim().Split(' ', 2)[0];
        return Version.TryParse(number, out var version) && version.Revision >= 0 && version >= Minimum;
    }

    private static string? DetectRuntime()
    {
        try
        {
            // Use the same default browser folder as WinUI, without creating a browser or a profile.
            return GetAvailableCoreWebView2BrowserVersionString(null, out string? value) >= 0 ? value : null;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException or COMException)
        {
            return null;
        }
    }

    [DllImport("WebView2Loader.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32)]
    private static extern int GetAvailableCoreWebView2BrowserVersionString(
        string? browserExecutableFolder, [MarshalAs(UnmanagedType.LPWStr)] out string? versionInfo);
}
