using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record CloudSaveConflict(SaveSlot? Local, SaveSlot Cloud, int? Target,
    DateTimeOffset UploadedAt, string? LocalHash, string CloudHash, bool Native = false);

internal sealed record CloudLaunchResult(CloudSaveRun? Run, bool Stop = false, string? Notice = null,
    CloudSaveRun.Binding? Unavailable = null);

internal static class CloudSaveLaunch
{
    internal static async Task<CloudLaunchResult> PrepareAsync(SaveAccess access, IDisposable operation,
        string repo, LaunchPlan plan, LauncherCloudSaveClient client, Func<bool> current,
        Func<CloudSaveConflict, Task<bool>> confirm, CancellationToken token, Func<bool> launchCurrent)
    {
        client = client.ForRepository(repo);
        var settings = access.ReadSettings();
        bool Authorized() => !token.IsCancellationRequested && current() && client.IsCurrent &&
            CloudSaveConsent.IsEnabled(access.ReadSettings().Saves.CloudBackupOwner, client.Uid);
        // The selection belongs to the UI. Only pass the thread-safe authorization guard to the file transaction.
        if (!launchCurrent()) return new(null, true);
        if (!Authorized()) return new(null);
        Task<CloudLaunchResult> Capture() => Task.Run(() =>
        {
            var baseline = CloudSaveRun.Capture(access.ReadSettings(), repo, plan, token, out var unavailable);
            return new CloudLaunchResult(baseline, Unavailable: unavailable);
        }, token);
        var captured = await Capture();
        if (!Authorized()) return new(null);
        if (captured.Run is not { } run) return captured;
        bool Current() => Authorized() && run.Matches(access.ReadSettings()) &&
            client.Online;
        if (!Current()) return new(run);
        const string failed = "savesCloudCompareFailed";
        CloudLaunchResult stopped = new(null, true, "savesCloudReplaceFailed");
        bool replacing = false;
        try
        {
            // Bound only network time. The player may take as long as needed to decide.
            using var download = CancellationTokenSource.CreateLinkedTokenSource(token);
            download.CancelAfter(TimeSpan.FromSeconds(10));
            var items = await client.ListAsync(download.Token);
            var item = items.MaxBy(s => s.CreatedAt);
            if (item is null || !Current()) return new(run);
            bool native = LauncherSaves.IsCnf(repo);
            var local = run.Latest;
            string? localHash = run.LatestHash;
            if (!native && local is null) return new(run, Notice: "savesCloudNeedsProfile");
            if (!native && localHash is null) return new(run, Notice: failed);
            var bytes = await client.DownloadAsync(item, download.Token);
            // A disconnect can prevent comparison without invalidating the local
            // snapshot. The exit session rechecks ownership before any upload.
            if (!Current()) return new(run);
            // The account service hashes the ZIP. Only the payload is invariant under
            // slot remapping, activation timestamps and header changes.
            using var stage = await Task.Run(() => LauncherSaves.StageCloudSaveAsync(access, bytes,
                item.Sha256, item.SlotId, settings, token, run.Scope), token);
            var cloud = stage.Source.Slot;
            var hash = await Task.Run(() => CloudSaveRun.Progress(cloud, token), token);
            if (!Current()) return new(run);
            int? target;
            if (native)
            {
                // CNF loads the original container, including SARC0015. Never show the
                // newest unrelated save as the one that will be overwritten.
                if (cloud.SlotNumber is not int slotNumber) return new(run, Notice: failed);
                var before = run.NativeSlot(slotNumber);
                local = before?.Slot;
                localHash = before?.Hash;
                var choice = stage.Choices.SingleOrDefault(c => c.SlotNumber == slotNumber);
                if (choice is null || (choice.Existing is null) != (local is null))
                    return new(run, Notice: failed);
                target = choice.Blocked ? null : slotNumber;
            }
            else
            {
                int mask = settings.Saves.ReservedManualSlots.GetValueOrDefault(stage.ReservationKey);
                var targets = stage.Targets(mask);
                target = local!.IsAutosave
                    ? targets.FirstOrDefault(t => t.Existing is null)?.SlotNumber
                    : targets.FirstOrDefault(t => t.Existing?.Id == local.Id)?.SlotNumber;
            }
            if (hash == localHash) return new(run);
            var preview = new CloudSaveConflict(local, cloud, target, item.CreatedAt, localHash, hash, native);
            if (!launchCurrent()) return stopped;
            bool accepted = await confirm(preview);
            if (!launchCurrent()) return stopped;
            if (!accepted || target is not int number)
                return Authorized() ? await Capture() : new(null);

            replacing = true;
            if (!Current()) return stopped;
            // A player or another launcher could have changed which slot loads first
            // while the dialog was visible. Never substitute a different destination.
            var fresh = (await Capture()).Run;
            if (fresh is null || !launchCurrent() || !Current()) return stopped;
            if (native)
            {
                if (!run.SameNativeTarget(fresh, number)) return stopped;
            }
            else if (fresh.Latest is not { } latest || fresh.LatestHash != localHash ||
                !StringComparer.OrdinalIgnoreCase.Equals(latest.Dir, local!.Dir) || latest.Version != local.Version ||
                latest.Modified != local.Modified) return stopped;
            var imported = await stage.ImportBeforeLaunchAsync(number, operation, Current, token);
            if (!imported.Ok) return stopped;
            return await Capture();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or SocketException
            or LauncherAuthorizationUnavailableException or IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return replacing ? stopped : new(run, Notice: failed);
        }
    }
}
