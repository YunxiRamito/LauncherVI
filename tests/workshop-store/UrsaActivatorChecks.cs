using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class UrsaActivatorChecks
{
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
            string? mode = null;
            string? token = null;
            int forcedExit = int.MinValue;
            string forcedOutput = "";
            UrsaActivatorCli.Runner = (file, args, timeout, workdir, cancellation) =>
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

            var status = await UrsaActivatorCli.CheckStatusAsync(activator, temp);
            if (status.Status != UrsaActivatorCli.State.NotActivated || mode != "--status")
                throw new InvalidOperationException("Status CLI was not parsed");
            var rescue = await UrsaActivatorCli.PrintRescueCodeAsync(activator, temp);
            if (!UrsaActivatorCli.ValidRescueCode(rescue.RescueCode) || mode != "--print-rescue-code")
                throw new InvalidOperationException("Rescue-code CLI was not parsed");
            var active = await UrsaActivatorCli.ActivateAsync(activator, temp,
                "URSATOK-ABCDEFGHIJKLMNOP");
            if (active.Status != UrsaActivatorCli.State.Activated || !active.Activated ||
                !active.CacheSaved || token != "URSATOK-ABCDEFGHIJKLMNOP")
                throw new InvalidOperationException("Token activation CLI was not parsed");

            var invalid = await UrsaActivatorCli.ActivateAsync(activator, temp, "card-key");
            if (invalid.Status != UrsaActivatorCli.State.InvalidArguments || mode != "--activate")
                throw new InvalidOperationException("Invalid token reached the helper");
            forcedExit = 3;
            forcedOutput = "{\"ok\":false,\"error_code\":\"ERR_NETWORK\"}";
            var network = await UrsaActivatorCli.CheckStatusAsync(activator, temp);
            if (network.Status != UrsaActivatorCli.State.NetworkUnavailable)
                throw new InvalidOperationException("Network exit code was not mapped");
            forcedExit = 4;
            forcedOutput = "{\"ok\":false,\"error_code\":\"ERR_PROVIDER\"}";
            var rejected = await UrsaActivatorCli.ActivateAsync(activator, temp,
                "URSATOK-ABCDEFGHIJKLMNOP");
            if (rejected.Status != UrsaActivatorCli.State.BusinessRejected)
                throw new InvalidOperationException("Business exit code was not mapped");
            forcedExit = 5;
            forcedOutput = "{\"ok\":false,\"error_code\":\"ERR_WRITE\"}";
            var writeFailed = await UrsaActivatorCli.ActivateAsync(activator, temp,
                "URSATOK-ABCDEFGHIJKLMNOP");
            if (writeFailed.Status != UrsaActivatorCli.State.WriteFailed)
                throw new InvalidOperationException("Write exit code was not mapped");
            forcedExit = int.MinValue;
            forcedOutput = "";
            var wrongName = Path.Combine(temp, "evilUrsa_卡密激活器.exe");
            File.WriteAllBytes(wrongName, [0]);
            var wrongTarget = await UrsaActivatorCli.CheckStatusAsync(wrongName, temp);
            if (wrongTarget.Status != UrsaActivatorCli.State.InvalidArguments)
                throw new InvalidOperationException("Unexpected helper filename was accepted");
            File.Delete(wrongName);
            var original = Path.Combine(temp, "game_scarlett_master.exe");
            File.WriteAllBytes(original, [0]);
            var blocked = await UrsaActivatorCli.CheckStatusAsync(activator, temp);
            if (blocked.Status != UrsaActivatorCli.State.InvalidArguments)
                throw new InvalidOperationException("Original game directory was accepted");
            File.Delete(original);
            Console.WriteLine("PASS  Ursa CLI status, rescue-code, token activation and directory guard");
        }
        finally
        {
            UrsaActivatorCli.Runner = null;
            try { Directory.Delete(temp, true); } catch { }
        }
    }
}
