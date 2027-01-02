using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class UrsaActivatorChecks
{
    private static void VerifyInstallation(string root, string prefix, string layout = "ursa-v1")
    {
        // Synthetic data only. No process, licensing server or actual game files.
        const string name = "Ursa_卡密激活器.exe";
        string relative = prefix.Length == 0 ? name : "bin/" + name;
        string directory = Path.Combine(root, prefix);
        Directory.CreateDirectory(directory);
        string executable = Path.Combine(directory, name);
        File.WriteAllBytes(executable, [1, 2, 3]);
        var record = new WorkshopInstalledRecord
        {
            Kind = "mod", Id = "community.ursa", SourceType = "workshop", PackLayout = layout,
            InstalledPath = root, PackTargetPrefix = prefix, InstallId = Guid.NewGuid().ToString("N"),
            Sha256 = new string('a', 64), Files = [relative],
            FileHashes = new() { [relative] = LauncherWorkshopStore.ComputeFileSha256(executable) },
            PackComponents = [new("core", layout == "ursa-v2" ? "0.9" : "0.6.0", new string('b', 64), false,
                [relative], "", [], Required: true)],
        };
        var licenses = new UrsaLicenseSession();
        UrsaLicenseSession.Probe Begin() => licenses.BeginCheck(record) ??
            throw new InvalidOperationException("A valid install should allow a license check");
        void Cache(UrsaActivatorCli.State state)
        {
            if (licenses.TryComplete(record, Begin(), state) != (state != UrsaActivatorCli.State.Failed))
                throw new InvalidOperationException("Unexpected Ursa status result");
        }
        void ExpectLock(bool expected)
        {
            using var lease = UrsaLicenseSession.LockUrsaActivatorFile(record, CancellationToken.None);
            if (expected != (lease is not null)) throw new InvalidOperationException("Invalid Ursa activator trust decision");
        }
        void ExpectStatus(string expected, string language = "zh-CN")
        {
            if (licenses.PackLicenseLabel(record, language) != expected)
                throw new InvalidOperationException("Wrong Ursa license status or localization");
        }

        ExpectLock(true);
        File.WriteAllBytes(executable, [4, 5, 6]);
        ExpectLock(false);
        File.WriteAllBytes(executable, [1, 2, 3]);
        record.Id = "community.other";
        ExpectLock(false);
        ExpectStatus("");
        record.Id = "community.ursa";
        record.PackTargetPrefix = prefix.Length == 0 ? "bin" : "";
        ExpectLock(false);
        record.PackTargetPrefix = prefix;
        var core = record.PackComponents!.Single();
        core.Files.Clear();
        ExpectLock(false);
        core.Files.Add(relative);
        ExpectLock(true);

        var stale = Begin();
        record.PackLayout = layout == "ursa-v2" ? "ursa-v1" : "ursa-v2";
        if (licenses.TryComplete(record, stale, UrsaActivatorCli.State.Activated))
            throw new InvalidOperationException("A result must not cross Ursa layouts");
        record.PackLayout = layout;
        var changedHelper = Begin();
        string expectedHelper = record.FileHashes[relative];
        record.FileHashes[relative] = new string('c', 64);
        if (licenses.TryComplete(record, changedHelper, UrsaActivatorCli.State.Activated))
            throw new InvalidOperationException("A result must not follow a different helper");
        ExpectLock(false);
        record.FileHashes[relative] = expectedHelper;

        string license = Path.Combine(directory, "mods/ursa_4s", "ursa_seat.lic");
        if (layout == "ursa-v2")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(license)!);
            File.WriteAllBytes(license, [0]);
            string isolated = Path.Combine(directory, "ursa_data", "4s", "ursa_seat.lic");
            var pending = Begin();
            if (pending.LicensePath != isolated)
                throw new InvalidOperationException("V2 must not adopt a legacy seat");
            Directory.CreateDirectory(Path.GetDirectoryName(isolated)!);
            File.WriteAllBytes(isolated, [1]);
            if (licenses.TryComplete(record, pending, UrsaActivatorCli.State.Activated))
                throw new InvalidOperationException("A stale status accepted a newly written v2 seat");
            Cache(UrsaActivatorCli.State.Activated);
            ExpectStatus("已激活");
            File.Delete(isolated);
            ExpectStatus("待检查");
            Directory.CreateDirectory(isolated);
            ExpectLock(false);
            Directory.Delete(isolated);
            ExpectLock(true);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(license)!);
        ExpectStatus("待检查");
        Cache(UrsaActivatorCli.State.NotActivated);
        ExpectStatus("待激活");
        File.WriteAllBytes(license, [0]); // Presence alone cannot prove activation.
        ExpectStatus("待检查");
        Cache(UrsaActivatorCli.State.Activated);
        ExpectStatus("已激活");
        ExpectStatus("已啟用", "zh-Hant");
        ExpectStatus("Activated", "en");
        ExpectStatus("認証済み", "ja");
        File.WriteAllBytes(license, [0, 1]);
        ExpectStatus("待检查");

        // Identical metadata must not let a result follow a license to a different location.
        string current = Path.Combine(directory, "ursa_data", "4s", "ursa_seat.lic");
        Directory.CreateDirectory(Path.GetDirectoryName(current)!);
        var delayed = Begin();
        File.Copy(license, current);
        if (licenses.TryComplete(record, delayed, UrsaActivatorCli.State.Activated))
            throw new InvalidOperationException("A legacy result was accepted for the new path");
        ExpectStatus("待检查");
        File.Delete(current);
        var old = Begin();
        Cache(UrsaActivatorCli.State.NotActivated);
        if (licenses.TryComplete(record, old, UrsaActivatorCli.State.Activated))
            throw new InvalidOperationException("A superseded status replaced the next request");
        ExpectStatus("待激活");
        if (new UrsaLicenseSession().PackLicenseLabel(record, "zh-CN") != "待检查")
            throw new InvalidOperationException("A new window reused a previous license result");
        using (var lifetime = new CancellationTokenSource())
        {
            var closing = new UrsaLicenseSession(lifetime.Token);
            var pending = closing.BeginCheck(record)!;
            lifetime.Cancel();
            if (closing.TryComplete(record, pending, UrsaActivatorCli.State.Activated) ||
                closing.BeginCheck(record) is not null)
                throw new InvalidOperationException("A closing workshop accepted a license result");
        }
        var changedTarget = Begin();
        record.TargetBuildId = "different";
        if (licenses.TryComplete(record, changedTarget, UrsaActivatorCli.State.Activated))
            throw new InvalidOperationException("A result was accepted for another target build");
        record.TargetBuildId = "";
        var checkedLicense = Begin();
        if (!licenses.TryComplete(record, checkedLicense, UrsaActivatorCli.State.NotActivated))
            throw new InvalidOperationException("Missing license status");
        File.Copy(license, current);
        if (licenses.CanActivate(record, checkedLicense) || licenses.BeginActivation(record, checkedLicense) is not null)
            throw new InvalidOperationException("A changed license was eligible for a device request");
        File.Delete(current);
        var ready = Begin();
        if (!licenses.TryComplete(record, ready, UrsaActivatorCli.State.NotActivated) ||
            !licenses.CanActivate(record, ready) || licenses.BeginActivation(record, ready) is not { } activating)
            throw new InvalidOperationException("Unchanged license should allow activation");
        File.Copy(license, current);
        if (licenses.TryComplete(record, ready, UrsaActivatorCli.State.Activated) ||
            licenses.TryComplete(record, activating, UrsaActivatorCli.State.Activated) ||
            licenses.BeginVerification(record, activating) is not { } verification ||
            !licenses.TryComplete(record, verification, UrsaActivatorCli.State.Activated))
            throw new InvalidOperationException("Only a fresh status check can confirm a newly written license");
        ExpectStatus("已激活");
        File.Delete(current);
        ExpectStatus("待检查");
        Cache(UrsaActivatorCli.State.Activated);
        File.Copy(license, current);
        File.SetLastWriteTimeUtc(current, File.GetLastWriteTimeUtc(license));
        ExpectStatus("待检查");
        ExpectLock(true);
        Cache(UrsaActivatorCli.State.Activated);
        File.WriteAllBytes(license, [0, 1, 2]);
        ExpectStatus("已激活"); // The new license takes priority.
        File.WriteAllBytes(current, [0]);
        ExpectStatus("待检查");
        Cache(UrsaActivatorCli.State.NotActivated);
        File.Delete(current);
        ExpectStatus("待检查");

        // Rechecking before the next render must also retire the old cache entry.
        Cache(UrsaActivatorCli.State.Activated);
        File.Copy(license, current);
        Cache(UrsaActivatorCli.State.NotActivated);
        ExpectStatus("待激活");
        File.Delete(current);
        ExpectStatus("待检查");
        Directory.CreateDirectory(current);
        ExpectLock(false); // A blocked new output path cannot fall back to the old license.
        Directory.Delete(current);
        ExpectLock(true);
        Directory.Delete(Path.GetDirectoryName(current)!);
        File.WriteAllBytes(Path.GetDirectoryName(current)!, [0]);
        ExpectLock(false);
        if (licenses.BeginCheck(record) is not null)
            throw new InvalidOperationException("A file cannot be used as a license directory");
        File.Delete(Path.GetDirectoryName(current)!);
        Directory.CreateDirectory(Path.GetDirectoryName(current)!);

        Cache(UrsaActivatorCli.State.Activated);
        record.InstallId = Guid.NewGuid().ToString("N");
        ExpectStatus("待检查");
        Cache(UrsaActivatorCli.State.Activated);
        record.Enabled = false;
        ExpectLock(false);
        ExpectStatus("待检查");
        record.Enabled = true;
        ExpectStatus("待检查");
        Cache(UrsaActivatorCli.State.Activated);
        File.Delete(license);
        ExpectStatus("待检查");
        File.WriteAllBytes(current, [0]);
        ExpectLock(true);
        Directory.CreateDirectory(license);
        ExpectLock(false); // The old helper may still write here.
        Directory.Delete(license);
        ExpectLock(true);
        Cache(UrsaActivatorCli.State.Failed);
        ExpectStatus("待检查");
    }

    private static async Task VerifyReceiptsAsync(string activator, string root)
    {
        const string inactive = """{"mode":"status","ok":false,"activated":false}""";
        const string cached = """{"mode":"status","ok":false,"activated":false,"cache_activated":true}""";
        var locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? directory = null;
        byte[]? receipt = null;
        string stdout = "";
        int exit = 6;
        using var stop = new CancellationTokenSource();
        Task<UrsaActivatorCli.CliProcessResult> Run(string file, IEnumerable<string> args, TimeSpan timeout,
            string? workdir, CancellationToken cancellation)
        {
            string[] list = args.ToArray();
            if (list[^2] != "--out" || !list.Contains("--json") || !list.Contains("--silent"))
                throw new InvalidOperationException("Expected a silent JSON receipt");
            string path = list[^1];
            directory = Path.GetDirectoryName(path)!;
            if (!locations.Add(directory) || !Directory.Exists(directory) || Path.Exists(path) ||
                !LauncherPaths.IsInside(Path.GetTempPath(), directory) || LauncherPaths.IsInside(root, directory))
                throw new InvalidOperationException("Receipt location is not isolated");
            if (receipt is not null) File.WriteAllBytes(path, receipt);
            if (cancellation.CanBeCanceled)
            {
                File.WriteAllText(path + ".tmp", "partial");
                stop.Cancel();
                cancellation.ThrowIfCancellationRequested();
            }
            return Task.FromResult(new UrsaActivatorCli.CliProcessResult(exit, stdout, ""));
        }
        void CheckClean()
        {
            if (directory is null || Path.Exists(directory)) throw new InvalidOperationException("Receipt was retained");
        }
        async Task Check(string? json, string fallback, UrsaActivatorCli.State expected)
        {
            receipt = json is null ? null : System.Text.Encoding.UTF8.GetBytes(json);
            stdout = fallback;
            var result = await UrsaActivatorCli.CheckStatusAsync(activator, root, runner: Run);
            if (result.Status != expected) throw new InvalidOperationException("Unexpected receipt status");
            CheckClean();
        }
        await Check(null, inactive, UrsaActivatorCli.State.NotActivated);
        await Check("\uFEFF" + inactive, "", UrsaActivatorCli.State.NotActivated);
        await Check(cached, "console noise", UrsaActivatorCli.State.CacheOnly);
        await Check(inactive, cached, UrsaActivatorCli.State.Failed);
        await Check("", inactive, UrsaActivatorCli.State.Failed);
        await Check("{", inactive, UrsaActivatorCli.State.Failed);
        await Check("""{"ok":false,"activated":true,"activated":false}""", inactive, UrsaActivatorCli.State.Failed);
        await Check(new string(' ', 16384) + inactive, inactive, UrsaActivatorCli.State.Failed);
        await Check(null, new string(' ', 16384) + inactive, UrsaActivatorCli.State.Failed);
        receipt = [0xff, 0xff];
        stdout = inactive;
        if ((await UrsaActivatorCli.CheckStatusAsync(activator, root, runner: Run)).Status != UrsaActivatorCli.State.Failed)
            throw new InvalidOperationException("Malformed UTF-8 receipt was accepted");
        CheckClean();

        exit = 0;
        stdout = "";
        receipt = """{"mode":"print_rescue_code","ok":true,"rescue_code":"URSA-TEST-ABCD"}"""u8.ToArray();
        if ((await UrsaActivatorCli.PrintRescueCodeAsync(activator, root, runner: Run)).RescueCode != "URSA-TEST-ABCD")
            throw new InvalidOperationException("Device code receipt was ignored");
        CheckClean();
        receipt = """{"mode":"activate","ok":true,"activated":true}"""u8.ToArray();
        if (!(await UrsaActivatorCli.ActivateAsync(activator, root, "URSATOK-ABCDEFGHIJKLMNOP", runner: Run)).Activated)
            throw new InvalidOperationException("Activation receipt was ignored");
        CheckClean();
        try
        {
            await UrsaActivatorCli.CheckStatusAsync(activator, root, stop.Token, Run);
            throw new InvalidOperationException("Cancellation was swallowed");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        CheckClean();
    }

    internal static async Task RunAsync()
    {
        string tempRoot = Environment.GetEnvironmentVariable("GTAVI_TMP") is { Length: > 0 } configured
            ? configured : Path.Combine(AppContext.BaseDirectory, ".tmp");
        string temp = Path.Combine(tempRoot,
            "ursa-cli-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        string activator = Path.Combine(temp, "Ursa_卡密激活器.exe");
        File.WriteAllBytes(activator, [0]);
        try
        {
            await VerifyReceiptsAsync(activator, temp);
            await UrsaActivationChecks.RunAsync(temp);
            VerifyInstallation(Path.Combine(temp, "root-layout"), "");
            VerifyInstallation(Path.Combine(temp, "bin-layout"), "bin");
            VerifyInstallation(Path.Combine(temp, "isolated-layout"), "bin", "ursa-v2");
            VerifyInstallation(Path.Combine(temp, "isolated-root"), "", "ursa-v2");
            string? mode = null;
            string? token = null;
            int forcedExit = int.MinValue;
            string forcedOutput = "";
            UrsaActivatorCli.ProcessRunner runner = (file, args, timeout, workdir, cancellation) =>
            {
                if (!string.Equals(file, activator, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(workdir, temp, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("CLI target was changed");
                var list = args.ToArray();
                mode = list[0];
                if (list.Contains("--token")) token = list[Array.IndexOf(list, "--token") + 1];
                if (forcedExit != int.MinValue)
                    return Task.FromResult(new UrsaActivatorCli.CliProcessResult(forcedExit, forcedOutput, ""));
                return Task.FromResult(mode switch
                {
                    "--status" => new UrsaActivatorCli.CliProcessResult(6, "{\"ok\":false,\"activated\":false}", ""),
                    "--print-rescue-code" => new UrsaActivatorCli.CliProcessResult(0,
                        "{\"ok\":true,\"mode\":\"print_rescue_code\",\"rescue_code\":\"URSA-TEST-ABCD\"}", ""),
                    "--activate" => new UrsaActivatorCli.CliProcessResult(0,
                        "{\"ok\":true,\"mode\":\"activate\",\"activated\":true,\"cache_saved\":true}", ""),
                    _ => new UrsaActivatorCli.CliProcessResult(2, "{\"ok\":false,\"error_code\":\"ERR_INVALID_ARGS\"}", ""),
                });
            };

            var untrusted = await UrsaActivatorCli.CheckStatusAsync(activator, temp);
            if (untrusted.Status != UrsaActivatorCli.State.Unsupported)
                throw new InvalidOperationException("Unknown executable was not blocked before process launch");
            var status = await UrsaActivatorCli.CheckStatusAsync(activator, temp, runner: runner);
            if (status.Status != UrsaActivatorCli.State.NotActivated || mode != "--status")
                throw new InvalidOperationException("Status CLI was not parsed");
            var rescue = await UrsaActivatorCli.PrintRescueCodeAsync(activator, temp, runner: runner);
            if (!UrsaActivatorCli.ValidRescueCode(rescue.RescueCode) || mode != "--print-rescue-code")
                throw new InvalidOperationException("Rescue-code CLI was not parsed");
            var active = await UrsaActivatorCli.ActivateAsync(activator, temp,
                "URSATOK-ABCDEFGHIJKLMNOP", runner: runner);
            if (active.Status != UrsaActivatorCli.State.Activated || !active.Activated ||
                !active.CacheSaved || token != "URSATOK-ABCDEFGHIJKLMNOP")
                throw new InvalidOperationException("Token activation CLI was not parsed");

            var invalid = await UrsaActivatorCli.ActivateAsync(activator, temp, "card-key", runner: runner);
            if (invalid.Status != UrsaActivatorCli.State.InvalidArguments || mode != "--activate")
                throw new InvalidOperationException("Invalid token reached the helper");
            forcedExit = 3;
            forcedOutput = "{\"ok\":false,\"error_code\":\"ERR_NETWORK\"}";
            var network = await UrsaActivatorCli.CheckStatusAsync(activator, temp, runner: runner);
            if (network.Status != UrsaActivatorCli.State.NetworkUnavailable)
                throw new InvalidOperationException("Network exit code was not mapped");
            forcedExit = 4;
            forcedOutput = "{\"ok\":false,\"error_code\":\"ERR_PROVIDER\"}";
            var rejected = await UrsaActivatorCli.ActivateAsync(activator, temp,
                "URSATOK-ABCDEFGHIJKLMNOP", runner: runner);
            if (rejected.Status != UrsaActivatorCli.State.BusinessRejected)
                throw new InvalidOperationException("Business exit code was not mapped");
            forcedExit = 5;
            forcedOutput = "{\"ok\":false,\"error_code\":\"ERR_WRITE\"}";
            var writeFailed = await UrsaActivatorCli.ActivateAsync(activator, temp,
                "URSATOK-ABCDEFGHIJKLMNOP", runner: runner);
            if (writeFailed.Status != UrsaActivatorCli.State.WriteFailed)
                throw new InvalidOperationException("Write exit code was not mapped");
            forcedExit = int.MinValue;
            forcedOutput = "";
            var wrongName = Path.Combine(temp, "evilUrsa_卡密激活器.exe");
            File.WriteAllBytes(wrongName, [0]);
            var wrongTarget = await UrsaActivatorCli.CheckStatusAsync(wrongName, temp, runner: runner);
            if (wrongTarget.Status != UrsaActivatorCli.State.InvalidArguments)
                throw new InvalidOperationException("Unexpected helper filename was accepted");
            File.Delete(wrongName);
            var original = Path.Combine(temp, "game_scarlett_master.exe");
            File.WriteAllBytes(original, [0]);
            var blocked = await UrsaActivatorCli.CheckStatusAsync(activator, temp, runner: runner);
            if (blocked.Status != UrsaActivatorCli.State.InvalidArguments)
                throw new InvalidOperationException("Original game directory was accepted");
            File.Delete(original);
            Console.WriteLine("PASS  Ursa CLI status, rescue-code, token activation and directory guard");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }
}
