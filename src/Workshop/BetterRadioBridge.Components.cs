using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LauncherVI;

internal sealed partial class BetterRadioBridge
{
    // Protocol 1 accepts a complete offline pair. Never delegate network access to the tool.
    internal sealed record Component(string Name, long Bytes, string Sha256, string Stage)
    {
        internal Uri Address => new($"https://dl.ramirinko.top/workshop/data/better-radio/{ToolVersion}/{Name}");
    }

    internal static readonly Component MusicPackage = new("electron-v45.6.2-win32-x64.zip", MusicBytes, MusicHash, "service_music");
    internal static readonly Component FontsPackage = new("Better-Radio-Fonts-v1.zip", FontsBytes, FontsHash, "service_fonts");
    internal string? ComponentRoot { get; init; }
    internal Func<Component, string, Action<long, long>, CancellationToken, Task>? FetchComponent { get; init; }
    internal static bool NeedsComponents(Preview p) =>
        CanPrepare(p) && (p.Service == "missing" || p.MusicBytes > 0 || p.FontsBytes > 0);

    internal sealed class ComponentPair(string directory) : IDisposable
    {
        internal string Music => Path.Combine(directory, MusicPackage.Name);
        internal string Fonts => Path.Combine(directory, FontsPackage.Name);
        public void Dispose()
        {
            // Only remove our two files. Never recurse into an unexpected directory.
            foreach (string path in new[] { Music, Fonts, directory })
            {
                try
                {
                    RequireOrdinary(directory, true);
                    if (path == directory) Directory.Delete(directory);
                    else File.Delete(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
            }
        }
    }

    internal async Task<ComponentPair> FetchComponentsAsync(IProgress<Step>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (FetchComponent is null || ComponentRoot is null) throw new ComponentFailure();
        string directory = Path.Combine(ComponentRoot, "radio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var pair = new ComponentPair(directory);
        try
        {
            foreach (var package in new[] { MusicPackage, FontsPackage })
            {
                token.ThrowIfCancellationRequested();
                RequireOrdinary(directory, true);
                string path = Path.Combine(directory, package.Name);
                int last = -1;
                void Report(long bytes, long total)
                {
                    int percent = (int)Math.Clamp(100d * bytes / package.Bytes, 0, 100);
                    if (percent <= last) return;
                    last = percent;
                    progress?.Report(new Step(package.Stage, percent));
                }
                Report(0, package.Bytes);
                await FetchComponent(package, path, Report, token);
            }
            return pair;
        }
        catch (Exception)
        {
            pair.Dispose();
            token.ThrowIfCancellationRequested();
            throw new ComponentFailure();
        }
    }

    private sealed class ComponentFailure : Exception { }
}
