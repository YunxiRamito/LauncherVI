using System.Globalization;
using LauncherVI.Engine;
using LauncherVI.Shared;

namespace LauncherVI;

internal sealed class LaunchRequiredExtras(
    LauncherUpdateCoordinator updates, LaunchExtraChoices choices, Func<LauncherSettings> settings,
    LauncherText strings, Func<IReadOnlyDictionary<string, string>, string, string> localized,
    Func<bool> closed, Func<string, string, Task> showError,
    Func<string, CancellationToken, Task<bool>> askAdopted,
    Func<string, RequiredExtraPrompt, CancellationToken, bool, Task<RequiredExtraChoice>> askRequired,
    Action<string> start, Action<string> loading, Action stop)
{
    internal async Task<bool> EnsureAsync(LauncherJob job, InstalledPort installed, string repo,
        RequiredExtraPolicy requiredExtras, CancellationToken token, RepositoryVersion version,
        VersionContractContext context, bool includeWorkshop,
        Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>, Task<bool>> optional)
    {
        bool Active()
        {
            token.ThrowIfCancellationRequested();
            return !closed();
        }

        if (!Active()) return false;
        var required = version.Extras.Where(item => item.Required)
            .Select(item => (Extra: item, Target: LauncherVersionContract.Expand(item.Target, context))).ToArray();
        if (version.InvalidRequiredExtras)
        {
            job.Log("必需运行库清单无效（目录解析失败），已停止本次启动", "error");
            await showError(strings.Get("requiredExtraTitle"), strings.Get("requiredExtraInvalid"));
            return false;
        }
        if (required.Length > 0)
        {
            var validation = await RepositoryExtras.ValidateRequiredTargetsAsync(required, installed.PortDir, token);
            if (!Active()) return false;
            if (!validation.Valid)
            {
                string reasonKey = validation.Failure switch
                {
                    RepositoryExtras.RequiredTargetFailure.Link => "requiredExtraReasonLink",
                    RepositoryExtras.RequiredTargetFailure.TypeConflict => "requiredExtraReasonTypeConflict",
                    RepositoryExtras.RequiredTargetFailure.Access => "requiredExtraReasonAccess",
                    RepositoryExtras.RequiredTargetFailure.Io => "requiredExtraReasonIo",
                    _ => "requiredExtraReasonManifest",
                };
                string reason = strings.Get(reasonKey);
                var matched = required.FirstOrDefault(item => item.Extra.Id == validation.ExtraId).Extra;
                string component = matched is not null ? localized(matched.Titles, matched.Id) : validation.ExtraId;
                string rel = validation.RelativePath.Length > 0 ? validation.RelativePath : ".";
                job.Log($"必需运行库校验失败：extra={validation.ExtraId}, reason={validation.Failure}, path={rel}", "error");
                string detail = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    strings.Get("requiredExtraInvalidDetail"), component, rel, reason);
                await showError(strings.Get("requiredExtraTitle"), detail);
                return false;
            }
        }
        if (installed.IsAdopted)
        {
            var missingNames = new List<string>();
            var missingKeys = new List<string>();
            foreach (var (extra, target) in required)
            {
                token.ThrowIfCancellationRequested();
                if (closed()) return false;
                var check = await RepositoryExtras.CheckRequiredFilesAsync(extra, target, token, installed.PortDir);
                if (!Active()) return false;
                if (!check.Installed)
                {
                    missingNames.Add(localized(extra.Titles, extra.Id));
                    missingKeys.Add(extra.Id + "\0" + RepositoryExtras.InstalledState(extra, target));
                }
            }
            return await requiredExtras.ConfirmAdoptedAsync(repo, installed.Version, installed.PortDir, missingKeys, async () =>
            {
                string list = string.Join("、", missingNames);
                job.Log($"已纳管的本地版本缺少必需运行库（{list}），为避免覆盖手动文件，不自动写入", "warn");
                return Active() && await askAdopted(list, token) && Active();
            }) && Active();
        }

        var resolved = LauncherVersionContract.ResolveSettings(version, context);
        var environment = LauncherVersionContract.BuildLaunchEnvironment(version, context, resolved);
        if ((includeWorkshop || version.Extras.Any(item => !item.Required))
            && !await optional(resolved, environment))
            return false;

        if (!Active()) return false;

        // Check after optional writes. Neither a remembered opt-out nor dismissing the optional
        // picker may suppress a required check, including before starting precompilation.
        foreach (var (extra, target) in required)
        {
            token.ThrowIfCancellationRequested();
            if (closed()) return false;
            string name = localized(extra.Titles, extra.Id);
            bool mirrorQuota = false;
            async Task<RepositoryExtraInstallOutcome> InstallAsync()
            {
                string caption = string.Format(CultureInfo.CurrentCulture, strings.Get("requiredExtraProgress"), name);
                if (!Active()) throw new LaunchSupersededException(token);
                try
                {
                    start(caption);
                    loading(caption);
                    using var extraTask = updates.Track("extra", name, repo, repo,
                        isUpdate: false, parent: token);
                    using var downloadScope = extraTask.BindDownload();
                    extraTask.ReportStatus(caption);
                    using var extraCts = CancellationTokenSource.CreateLinkedTokenSource(token, extraTask.Token);
                    extraCts.Token.ThrowIfCancellationRequested();
                    if (!Active()) throw new LaunchSupersededException(token);
                    var result = await RepositoryExtras.EnsureAsync(extra, target, Path.Combine(installed.PortDir, installed.Exe),
                        installed.PortDir, environment, (line, level) => job.Log(line, level),
                        (text, percent) => extraTask.ReportStatus(RepositoryExtras.LocalizeProgress(text, strings.Get), percent),
                        extraCts.Token, repo, installed.Version, settings().Ui.LogMode);
                    string status = result.Ok ? strings.Get("updatesDone") : result.Message;
                    if (extraCts.IsCancellationRequested || closed())
                    {
                        extraTask.Cancelled(strings.Get("consoleStateCancelled"));
                        throw new LaunchSupersededException(token);
                    }
                    extraTask.Complete(result.Ok, status);
                    mirrorQuota = result.MirrorQuota;
                    if (!result.Ok) job.Log($"必需运行库 {extra.Id} 安装失败：{result.Message}", "error");
                    return result;
                }
                finally { stop(); }
            }

            var status = await requiredExtras.EnsureAsync(repo, installed.Version, extra, target,
                installed.PortDir, InstallAsync, async prompt =>
                {
                    if (!Active()) return RequiredExtraChoice.Cancel;
                    var choice = await askRequired(name, prompt, token, mirrorQuota);
                    return Active() ? choice : RequiredExtraChoice.Cancel;
                }, token);
            if (!Active() || status == RequiredExtraResult.Cancelled)
                return false;
            if (status == RequiredExtraResult.ContinuedOnce)
            {
                job.Log($"必需运行库 {extra.Id} 未装齐，用户选择仅本次继续", "warn");
                continue;
            }
            string state = RepositoryExtras.InstalledState(extra, target);
            if (choices.ExtraState(settings(), repo, extra.Id) != state)
                choices.MarkExtraState(repo, extra.Id, state);
        }
        return true;
    }
}
