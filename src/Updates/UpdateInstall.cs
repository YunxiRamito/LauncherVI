using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Engine;
using LauncherVI.Updates;

namespace LauncherVI;

internal sealed class UpdateInstall(LauncherPortOperation ports, Func<bool> current, Func<bool> playing,
    Action<bool> setHandoff, Action starting, CancellationToken? downloadSession,
    Func<CancellationToken> network)
{
    private bool Current() => current() && (downloadSession is not { } session ||
        (!session.IsCancellationRequested && session == network()));

    internal readonly record struct Selection(string Directory, string Path, CancellationToken? Session,
        Func<bool> Current);

    internal enum Result { Stale, Busy, Offline, Started }

    // Keep image and font reads off the dispatcher. Both callers recheck ownership after this await.
    internal static Task ValidateRuntimeAsync(UpdateRelease release, CancellationToken token) =>
        Task.Run(() =>
        {
            string installed = UpdateRuntimeIdentity.Capture(AppContext.BaseDirectory);
            if (!UpdateRuntimeIdentity.Matches(installed, release.Runtime) || !release.HasRequiredFonts(AppContext.BaseDirectory))
                throw new UpdateRuntimeChangedException(installed, release.Runtime);
        }, token);

    internal static async Task RunExplicitAsync(UpdateOperation operation, UpdateRelease release, CancellationToken lifetime,
        Func<bool> current, Func<bool> clearSkip, Func<bool> ready,
        Func<CancellationToken, Action<int>, Action, Task<bool>> install,
        Action<UpdateUiSnapshot> publish, Func<Exception, Task> showError, Action close)
    {
        if (operation.Busy || lifetime.IsCancellationRequested || !current()) return;
        using var action = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        if (!operation.TryBegin(action)) return;
        bool Active() => operation.Owns(action) && !action.IsCancellationRequested && current();
        bool failed = false;
        void Working(UpdateUiActivity activity, int percent = 0)
        {
            if (Active()) publish(new(activity, release.Version, percent, IsWorking: true, SourceConfigured: true));
        }
        try
        {
            if (!clearSkip() || !Active()) return;
            Working(UpdateUiActivity.Downloading);
            if (!Active()) return;
            if (!await install(action.Token, percent => Working(UpdateUiActivity.Downloading, percent),
                () => Working(UpdateUiActivity.StartingHelper))) return;
            operation.End(action);
        }
        catch (OperationCanceledException) when (!Active()) { return; }
        catch (Exception error) when (error is UpdateRuntimeChangedException or HttpRequestException or IOException
            or InvalidOperationException or InvalidDataException or CryptographicException or JsonException
            or ArgumentException or UnauthorizedAccessException or SecurityException or Win32Exception)
        {
            if (!Active()) return;
            failed = true;
            publish(new(UpdateUiActivity.Failed, release.Version, CanInstall: true, SourceConfigured: true));
            if (Active()) await showError(error);
            return;
        }
        finally
        {
            if (operation.End(action) && !lifetime.IsCancellationRequested && current())
            {
                var state = failed ? UpdateUiActivity.Failed :
                    ready() ? UpdateUiActivity.ReadyToInstall : UpdateUiActivity.Available;
                publish(new(state, release.Version, CanInstall: true, SourceConfigured: true));
            }
        }
        close();
    }

    internal static async Task<Result> SelectAsync(UpdateRelease release, CancellationToken token,
        Func<bool> current, Func<bool> busy, Func<UpdateRelease, CancellationToken, Task> validateRuntime, Action stopBackground,
        Func<VerifiedUpdatePackage?> staged, Action clear, Func<CancellationToken> network,
        Func<string> directory, Func<string, Task<string>> download,
        Func<Selection, Task<Result>> install)
    {
        bool Active() => !token.IsCancellationRequested && current();
        if (!Active()) return Result.Stale;
        if (busy()) return Result.Busy;
        var session = network();
        await validateRuntime(release, token);
        if (!Active() || session != network()) return Result.Stale;
        if (busy()) return Result.Busy;
        stopBackground();
        if (!Active() || session != network()) return Result.Stale;

        var package = staged();
        if (package?.Matches(release) == true)
        {
            bool OwnsPackage() => Active() && ReferenceEquals(package, staged());
            try { return await install(new(directory(), package.FilePath, null, OwnsPackage)); }
            catch (UpdatePackageChangedException)
            {
                if (OwnsPackage()) clear();
                throw;
            }
        }

        if (session.IsCancellationRequested) return Result.Offline;
        string staging = directory();
        string path;
        try { path = await download(staging); }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { return Result.Stale; }
        if (!Active() || session.IsCancellationRequested || session != network())
        {
            UpdatePackageCleanup.Release(staging, path);
            return Result.Stale;
        }
        return await install(new(staging, path, session, Active));
    }

    internal async Task<Result> InstallAsync(UpdateRelease release, string staging, string package,
        bool reused, string installedVersion, Action validateLocation, CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested || !Current()) return Result.Stale;
            validateLocation();
            return await RunAsync(() => Task.Run(() => UpdateHelperLauncher.PrepareAsync(release, package,
                installedVersion, token, relaunchAfterUpdate: true), token),
                prepared => prepared.Start().Dispose(), token);
        }
        finally
        {
            if (!reused) UpdatePackageCleanup.Release(staging, package);
        }
    }

    internal async Task<Result> RunAsync<T>(Func<Task<T>> prepare, Action<T> start, CancellationToken token)
        where T : IDisposable
    {
        using var prepared = await prepare();
        if (token.IsCancellationRequested || !Current()) return Result.Stale;
        using var lease = ports.TryEnter();
        if (lease is null || playing()) return Result.Busy;

        bool started = false;
        try
        {
            setHandoff(true);
            starting();
            token.ThrowIfCancellationRequested();
            if (!Current()) return Result.Stale;
            if (playing()) return Result.Busy;
            start(prepared);
            started = true;
            return Result.Started;
        }
        finally
        {
            if (!started) setHandoff(false);
        }
    }
}

internal readonly record struct UpdateExitState(bool Requested, bool ExplicitInstall, bool Handoff,
    bool Downloading, bool ShuttingDown, bool Crashed, bool Checking, bool Playing)
{
    internal bool AllowsInstall => Requested && !ExplicitInstall && !Handoff && !Downloading &&
        !ShuttingDown && !Crashed && !Checking && !Playing;
}

// Accessed on the dispatcher. Revocation releases the slot immediately, even if
// a previous helper preparation ignores cancellation and finishes much later.
internal sealed class SilentPreparation<T> where T : class, IDisposable
{
    private readonly UpdateOperation _operation = new();
    private T? _ready;
    private VerifiedUpdatePackage? _package;
    internal bool ReadyFor(VerifiedUpdatePackage? package) => Ready && ReferenceEquals(_package, package);
    internal bool Busy => _operation.Busy;
    internal bool Ready => _ready is not null;
    internal void Cancel() => _operation.CancelAutomatic();

    // Called during ordered shutdown, before Invalidate disposes any unused helper.
    internal bool TryApplyOnExit(LauncherPortOperation ports, UpdateRelease release, VerifiedUpdatePackage package,
        Func<bool> current, Func<bool> validate, Action<T> start)
    {
        var expected = _ready;
        if (expected is null || !ReadyFor(package) || !current() || !package.Matches(release)) return false;
        using var lease = ports.TryEnter();
        if (lease is null || !validate() || !package.Matches(release) || !current() ||
            !ReferenceEquals(expected, _ready) || !ReadyFor(package)) return false;
        using var prepared = Take()!;
        start(prepared);
        return true;
    }

    internal T? Take()
    {
        var ready = _ready;
        _ready = null;
        _package = null;
        return ready;
    }

    internal void Invalidate()
    {
        _operation.Stop();
        Take()?.Dispose();
    }

    internal async Task RunAsync(VerifiedUpdatePackage package, CancellationToken parent, Func<CancellationToken, Task<T>> prepare,
        Func<bool> current, Action ready, Action changed, Action finished)
    {
        if (ReadyFor(package) || parent.IsCancellationRequested) return;
        if (Ready) Invalidate();
        using var action = CancellationTokenSource.CreateLinkedTokenSource(parent);
        if (!_operation.TryBegin(action, automatic: true)) return;
        bool Active() => !action.IsCancellationRequested && _operation.Owns(action);
        T? pending = null;
        try
        {
            try { pending = await prepare(action.Token); }
            catch (OperationCanceledException) when (action.IsCancellationRequested) { return; }
            catch (UpdatePackageChangedException)
            {
                if (Active()) changed();
                return;
            }
            if (!Active() || !current() || !Active()) return;
            _package = package;
            _ready = pending;
            pending = null;
            ready();
        }
        finally
        {
            try { pending?.Dispose(); }
            finally { if (_operation.End(action)) finished(); }
        }
    }
}


internal static class SilentUpdateHandoff
{
    internal static Task PrepareAsync(this SilentPreparation<UpdateHelperLauncher.PreparedUpdate> slot,
        VerifiedUpdatePackage package, string installedVersion, Action validateLocation, CancellationToken token,
        Func<bool> current, Action ready, Action changed, Action finished) =>
        slot.RunAsync(package, token, ct =>
        {
            validateLocation();
            return Task.Run(() => UpdateHelperLauncher.PrepareAsync(package.Release, package.FilePath,
                installedVersion, ct, relaunchAfterUpdate: false), ct);
        }, current, ready, changed, finished);

    internal static bool ApplyOnExit(this SilentPreparation<UpdateHelperLauncher.PreparedUpdate> slot,
        LauncherPortOperation ports, UpdateRelease release, VerifiedUpdatePackage package, string installedVersion,
        Func<UpdateExitState> state, Func<bool> current, Action validateLocation) =>
        slot.TryApplyOnExit(ports, release, package, () => state().AllowsInstall && current(), () =>
        {
            if (!StagedUpdateStore.CanApplyNow(UpdateWatchdog.TryGetCurrentInstallDirectory(),
                installedVersion, release.Version)) return false;
            validateLocation();
            return true;
        }, prepared => prepared.Start().Dispose());
}

internal sealed class RequiredUpdateSession(UpdateOperation operation, CancellationToken lifetime,
    Func<bool> active, Func<UpdateRelease?> available)
{
    private CancellationTokenSource? _attempt;
    private bool _retry;
    private bool _closed;
    internal bool Busy => _attempt != null;
    internal bool Active() => !_closed && !lifetime.IsCancellationRequested && active();
    internal void Cancel()
    {
        if (_attempt is { } pending) _ = UpdateOperation.CancelAsync(pending);
    }

    internal void Close()
    {
        _closed = true;
        Cancel();
    }

    internal async Task RunAsync(Action begin, Func<Task> notices, Func<bool> offline,
        Func<CancellationToken, Task> refresh, Func<bool> busy,
        Func<UpdateRelease, CancellationToken, Action<int>, Action, Task<bool>> install,
        Action<int> progress, Action<string> status, Action retry, Action close, Action<Exception> report)
    {
        if (!Active() || Busy || operation.Busy) return;
        using var action = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _attempt = action;
        UpdateRelease? selected = null;
        bool Current() => ReferenceEquals(action, _attempt) && !action.IsCancellationRequested && Active()
            && (selected == null || (operation.Owns(action) && ReferenceEquals(selected, available())));
        try
        {
            begin();
            if (!Current()) return;
            await notices().WaitAsync(action.Token);
            if (!Current()) return;
            if (_retry && !offline()) await refresh(action.Token);
            if (!Current() || available() is not { } release) return;
            if (operation.Busy || busy()) { status("shaderCleanupBusy"); return; }
            if (!operation.TryBegin(action)) return;
            selected = release;
            bool launched = await install(release, action.Token, percent =>
            {
                if (Current()) progress(percent);
            }, () =>
            {
                if (!Current()) Cancel();
                action.Token.ThrowIfCancellationRequested();
                status("updateDialogStartingHelper");
            });
            if (!launched)
            {
                if (Current()) status("updateFailed");
                return;
            }
            operation.End(action);
            _closed = true;
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
        {
            if (!Current()) return;
            status(error switch
            {
                UpdateRuntimeChangedException => "updateRequiresReinstall",
                UpdateHelperPathTooLongException => "updateHelperPathTooLong",
                _ => "updateFailed"
            });
            report(error);
            return;
        }
        finally
        {
            operation.End(action);
            _attempt = null;
            if (Active())
            {
                _retry = true;
                // Cancellation may return a stale result without throwing.
                if (action.IsCancellationRequested) status("");
                retry();
            }
        }
        close();
    }
}
