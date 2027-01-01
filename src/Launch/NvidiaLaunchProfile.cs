using LauncherVI.Engine;

namespace LauncherVI;

internal static class NvidiaLaunchProfile
{
    internal enum Choice { Skip, Apply, Dismiss }
    internal enum Notice { Applied, Failed, SaveFailed }

    internal static async Task PrepareAsync(string exe, IReadOnlyList<string> args, string workdir, string? repo, LauncherJob? job,
        WindowSettings settings, Func<bool> open, Func<CancellationToken, Task<Choice>>? prompt,
        Action<Notice, string> notify, CancellationToken token)
    {
        var owner = settings.Current;
        bool Current() => open() && ReferenceEquals(settings.Current, owner);
        if (!args.Contains("run", StringComparer.Ordinal) || !LauncherNvidiaProfile.IsCandidatePort(repo, exe))
            return;

        var adapters = await Task.Run(() => LauncherGpuInventory.Detect(), token);
        token.ThrowIfCancellationRequested();
        if (!Current() || !LauncherGpuInventory.HasVendor("Nvidia", adapters))
            return;

        var probe = await LauncherNvidiaProfile.ProbeAsync(repo, exe, workdir, adapters, token).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();
        if (!Current()) return;
        if (probe.Status == NvidiaProfileStatus.Applied)
        {
            job?.Log("启动前预检：NVIDIA 驱动着色器缓存配置已生效");
            return;
        }
        if (probe.Status != NvidiaProfileStatus.NeedsApply)
            return;

        Task<NvidiaProfileApplyResult> Apply() => Task.Run(() =>
            LauncherNvidiaProfile.ApplyAsync(repo, exe, workdir, probe.Protocol, probe.TargetMiB, token), token);

        if (LauncherNvidiaProfile.IsCurrentProcessElevated())
        {
            var applied = await Apply();
            token.ThrowIfCancellationRequested();
            if (!Current()) return;
            string msg = applied.Applied
                ? "NVIDIA 驱动着色器缓存配置已自动应用（防 0x887A0005 设备重置）"
                : $"NVIDIA 驱动着色器缓存配置写入失败：{applied.Detail}";
            LauncherLog.Write("launch", msg);
            job?.Log(msg);
            return;
        }

        LauncherLog.Write("launch", $"NVIDIA 着色器堆仍为驱动默认 512 MB（protocol={probe.Protocol}），应用需要管理员权限。");
        job?.Log("启动前预检：NVIDIA 驱动着色器堆仍为默认 512 MB，建议应用配置以减少 0x887A0005 设备重置崩溃");

        if (prompt != null && !owner.Launch.DismissNvidiaProfilePrompt)
            await ReviewAsync(prompt, Current, Apply, () => settings.DismissNvidiaPrompt(owner), notify, job, token);
    }

    internal static async Task ReviewAsync(Func<CancellationToken, Task<Choice>> prompt, Func<bool> current,
        Func<Task<NvidiaProfileApplyResult>> apply, Func<bool> dismiss, Action<Notice, string> notify,
        LauncherJob? job, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!current()) return;
        var result = await prompt(token);
        token.ThrowIfCancellationRequested();
        if (!current()) return;
        if (result == Choice.Apply)
        {
            var outcome = await apply();
            token.ThrowIfCancellationRequested();
            if (!current()) return;
            if (outcome.Applied)
            {
                LauncherLog.Write("launch", "用户已通过 UAC 应用 NVIDIA 着色器缓存配置");
                job?.Log("已应用 NVIDIA 着色器缓存配置（本次及后续启动生效）");
                notify(Notice.Applied, "");
            }
            else if (outcome.Canceled)
            {
                LauncherLog.Write("launch", "用户取消了 NVIDIA 着色器缓存配置的管理员授权，继续启动游戏");
                job?.Log("已取消管理员授权，本次按默认驱动配置继续启动");
            }
            else
            {
                LauncherLog.Write("launch", $"NVIDIA 着色器缓存配置应用失败：{outcome.Detail}");
                notify(Notice.Failed, outcome.Detail);
            }
        }
        else if (result == Choice.Dismiss)
        {
            if (!dismiss())
            {
                LauncherLog.Write("launch", "无法保存 NVIDIA 提醒偏好");
                notify(Notice.SaveFailed, "");
                return;
            }
            LauncherLog.Write("launch", "用户选择不再提醒 NVIDIA 着色器缓存配置（仍可在设置→预编译中随时应用）");
        }
    }
}
