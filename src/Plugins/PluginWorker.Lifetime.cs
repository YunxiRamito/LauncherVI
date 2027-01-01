using System.IO;
using System.Runtime.InteropServices;
using LauncherVI.Plugins;
using Microsoft.Win32.SafeHandles;

namespace LauncherVI;

internal sealed partial class PluginWorker
{
    // Boot only acknowledges the CLR. Launch observers and Mod providers are available
    // after the dispatcher has applied the first snapshot, or are retired on revocation.
    private readonly TaskCompletionSource<bool> _initialSnapshot = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<bool> InitialSnapshot => _initialSnapshot.Task;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool CancelIoEx(SafeFileHandle file, nint overlapped);

    // Other processes may still own stdout. Interrupt only this launcher's read
    // handle. A cancellation just before ReadFile starts can miss it, so retry
    // briefly after revocation and never wait on the UI thread or the other app.
    private static async Task StopPipeReaderAsync(SafeFileHandle? handle, Task? reader)
    {
        if (reader == null || handle == null) return;
        for (int attempt = 0; attempt < 10 && !reader.IsCompleted; attempt++)
        {
            if (handle.IsClosed || handle.IsInvalid) break;
            try { CancelIoEx(handle, 0); }
            catch (ObjectDisposedException) { break; }
            await Task.WhenAny(reader, Task.Delay(10)).ConfigureAwait(false);
        }
    }

    // The pipe reader stays independent of the view thread and the executing plugin.
    // There is at most one exchange in flight, including its cancellation and reply.
    private sealed class ChildLifetime
    {
        private readonly CancellationTokenSource _stopping = new();
        private readonly object _gate = new();
        private string? _id;
        private CancellationTokenSource? _release;
        private Task? _cancelling;

        internal CancellationToken Stopping => _stopping.Token;

        internal bool Receive(Request request)
        {
            switch (request.Op)
            {
                case "release":
                    lock (_gate)
                    {
                        if (_release != null) throw new InvalidDataException();
                        _id = request.Id;
                        _release = new();
                    }
                    break;
                case "release.cancel":
                    lock (_gate)
                        if (_id == request.Id) _cancelling ??= _release?.CancelAsync();
                    return false;
                case "stop":
                    _ = _stopping.CancelAsync();
                    lock (_gate) _cancelling ??= _release?.CancelAsync();
                    break;
            }
            return true;
        }

        internal bool Release(ILaunchHandoffObserver? observer)
        {
            CancellationTokenSource source;
            lock (_gate) source = _release ?? throw new InvalidDataException();
            try
            {
                source.Token.ThrowIfCancellationRequested();
                return observer == null || observer.PrepareForGameLaunchAsync(source.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { return false; }
            finally
            {
                Task? cancelling;
                lock (_gate)
                {
                    cancelling = _cancelling;
                    _cancelling = null;
                    _release = null;
                    _id = null;
                }
                _ = DisposeAfterCancellationAsync(source, cancelling);
            }
        }

        // A plugin cancellation callback can block or throw. Neither may stall the reader
        // or prevent a later launch from receiving its own cancellation token.
        private static async Task DisposeAfterCancellationAsync(CancellationTokenSource source, Task? cancelling)
        {
            try { if (cancelling != null) await cancelling.ConfigureAwait(false); }
            catch (AggregateException error) { Console.Error.WriteLine(error); }
            finally { source.Dispose(); }
        }
    }
}
