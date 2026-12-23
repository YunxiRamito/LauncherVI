using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// Isolates a plugin's dependencies. The contract assembly and the framework come from
/// the launcher so interface identity matches; everything else resolves from the
/// plugin's own folder first.
/// </summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;
    private readonly Func<string, bool>? _canStream;

    internal PluginLoadContext(string pluginAssemblyPath, Func<string, bool>? canStream)
        : base($"plugin:{Path.GetFileNameWithoutExtension(pluginAssemblyPath)}", isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(pluginAssemblyPath);
        _canStream = canStream;
    }

    // A retired card or pending callback can still hold the old assembly after Unload().
    // A stream load releases the managed DLL immediately and never needs forced GC.
    internal Assembly LoadManaged(string path)
    {
        if (_canStream is null)
            return LoadFromAssemblyPath(path);
        if (!_canStream(path))
            throw new FileLoadException("插件托管依赖不在插件目录内。");
        using var stream = File.OpenRead(path);
        return LoadFromStream(stream);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // Share the contract, and share every WinUI / Windows SDK assembly with the host.
        //
        // WinUI cannot be loaded twice into one process, and a plugin that brought its own
        // copy would produce a second set of FrameworkElement types — every cast across the
        // boundary would fail. Returning null defers to the default context, which already
        // has the host's copies loaded.
        if (MustShareWithHost(assemblyName.Name))
            return null;

        string? path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadManaged(path);
    }

    private static readonly string[] SharedPrefixes =
    [
        "Microsoft.WinUI",
        "Microsoft.UI.",
        "Microsoft.WindowsAppSDK",
        "Microsoft.Windows.SDK.NET",
        "Microsoft.Windows.SDK.BuildTools",
        "Microsoft.Web.WebView2",
        "WinRT.Runtime",
        "Microsoft.InteractiveExperiences",
        "WinRT.Interop",
    ];

    private static bool MustShareWithHost(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        if (string.Equals(name, typeof(PluginManifest).Assembly.GetName().Name,
                StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (string prefix in SharedPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        string? path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        if (path is null || (_canStream is not null && !_canStream(path)))
            return IntPtr.Zero;
        return LoadUnmanagedDllFromPath(path);
    }
}
