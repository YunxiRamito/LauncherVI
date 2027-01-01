using System.IO;
using System.Net.Http;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Updates;

namespace LauncherVI;

internal static class BackgroundUpdate
{
    internal readonly record struct Download(string Directory, string Path, Uri? Source);

    internal static async Task RunAsync(UpdateOperation operation, UpdateRelease release, CancellationToken lifetime,
        Func<CancellationToken> readNetwork, Func<bool> current, Func<bool> eligible,
        Func<UpdateRelease, CancellationToken, Task> validateRuntime, Func<CancellationToken, Action<int>, Task<Download>> download,
        Action<UpdateUiSnapshot> publish, Action<VerifiedUpdatePackage> accept, Action<Uri?> displaySource,
        Action<Exception> displayFailed, Action<Exception> failed,
        Action resume)
    {
        var network = new UpdateNetworkSession(readNetwork);
        if (lifetime.IsCancellationRequested || !network.Current || operation.Busy ||
            !current() || !eligible()) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, network.Token);
        if (!operation.TryBegin(request, automatic: true)) return;

        bool Owns() => operation.Owns(request) && !lifetime.IsCancellationRequested && current();
        bool Active() => Owns() && !request.IsCancellationRequested && network.Current && eligible();
        void Display(Action show)
        {
            try { show(); }
            catch (Exception error) { displayFailed(error); }
        }

        void Progress(int percent)
        {
            if (Active()) Display(() => publish(new(UpdateUiActivity.Downloading, release.Version, percent,
                IsWorking: true, CanInstall: false, SourceConfigured: true, BackgroundDownload: true)));
        }

        bool ready = false;
        try
        {
            Progress(0);
            if (!Active()) return;
            await validateRuntime(release, request.Token);
            if (!Active()) return;
            var result = await download(request.Token, Progress);
            var package = UpdatePackageTransfer.StageBackground(result.Directory, result.Path, release,
                network, request.Token, Active);
            if (package is null) return;
            accept(package);
            ready = true;
            if (Owns()) Display(() => displaySource(result.Source));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is UpdateRuntimeChangedException or HttpRequestException or IOException
            or InvalidOperationException or InvalidDataException or CryptographicException or JsonException
            or ArgumentException or UnauthorizedAccessException or SecurityException)
        {
            if (Owns()) failed(error);
        }
        finally
        {
            try
            {
                if (Owns())
                    Display(() => publish(new(ready ? UpdateUiActivity.ReadyToInstall : UpdateUiActivity.Available,
                        release.Version, CanInstall: true, SourceConfigured: true)));
            }
            finally
            {
                if (operation.End(request) && !lifetime.IsCancellationRequested) resume();
            }
        }
    }
}
