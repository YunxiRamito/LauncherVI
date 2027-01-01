using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record GameCrashAnalysis(string Reason, string Detail, bool OfferUpscalerFix, Ai.AiDialogEvidence? DialogEvidence)
{
    internal static async Task<GameCrashAnalysis> CollectAsync(GameExitObservation exit, LaunchPlan plan,
        string repo, bool startupExit, LauncherLarpLaunch.Output? larpOutput, GpuAdapter? larpGpu,
        RepositoryVersion? runContract, string? runPortDir, string? upscalerKey, string? observedError, Func<string, string> localize,
        Action<string> publishSummary, Action<string?> reportEarlyExit, CancellationToken token)
    {
        int code = exit.Code;
        var startedUtc = exit.StartedUtc;
        var larpFailures = larpOutput?.Failures ?? LauncherLarpLaunch.Failure.None;
        // Scan only this run's logs off the UI thread. Publishing the result stays on the owner thread.
        var (evidence, portLog, gameCrash) = await Task.Run(() => (
            LauncherLaunch.ScanVictoryLog(startedUtc.ToLocalTime(), plan.Workdir),
            LauncherPortLog.Scan(startedUtc),
            LauncherLaunch.ScanGameCrashLog(plan, startedUtc.ToLocalTime())), token);
        token.ThrowIfCancellationRequested();
        publishSummary(LaunchCrashDiagnostics.BuildTelemetryCrashSummary(
            code, larpFailures, larpOutput?.LastPipelineHash, gameCrash?.Exception,
            evidence?.Error, portLog?.Report, observedError));
        var diagnosis = LauncherLaunch.DescribeExitCode(code);
        string hint = unchecked((uint)code) switch
        {
            1 => localize("launchExitGeneral"),
            2 => localize("launchExitArguments"),
            78 => localize("launchExitCapabilities"),
            0x887A0004 => localize("launchExitDxgiUnsupported"),
            _ => diagnosis.Hint
        };
        string detail = code is 1 or 2 or 78 ? $"0x{code:X8}" : $"{diagnosis.Title} (0x{code:X8})";
        string reason = hint.Length > 0 ? hint : diagnosis.Title;
        if (hint.Length > 0)
            detail += $"\n{hint}";
        if (code == unchecked((int)0xC0000135) && runContract != null && runPortDir != null)
        {
            // Use the version actually started. An observed missing file is a lead,
            // not proof that it was the particular DLL the loader requested.
            string? key = await RuntimeEvidenceAsync(runContract, runPortDir, token);
            token.ThrowIfCancellationRequested();
            if (key is "repoCheckRuntimeMissing" or "repoCheckRuntimeFailed")
                reason = localize(key == "repoCheckRuntimeFailed" ? "launchRuntimeCheckFailed" : key);
            if (key != null) detail += $"\n{localize(key)}";
        }
        if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.DriverCapability))
        {
            reason = localize("launchLarpDriverCapability");
            if (larpGpu is { DriverVersion.Length: > 0 })
                detail += $"\n{larpGpu.Name} · {larpGpu.DriverVersion}";
        }
        else if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.CommitExhausted))
            reason = localize("launchLarpCommitExhausted");
        else if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.OutOfMemory))
            reason = localize("launchLarpOutOfMemory");
        else if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.DeviceLost))
            reason = localize("launchLarpDeviceLost");
        if (larpFailures != LauncherLarpLaunch.Failure.None)
            detail += $"\n{reason}";
        if (larpOutput is { LastPipelineHash.Length: > 0 })
            detail += $"\n崩溃管线: {larpOutput.LastPipelineHash}";
        if (portLog is { Report.Length: > 0 } crash)
            detail += $"\n{crash.Report}";
        // 标题（Breakpad）崩之前会自己写转储，就落在端口的临时目录里；抄出来才好交给端口作者。
        var titleDumps = await Task.Run(() => LauncherTitleDumps.Collect(startedUtc, LauncherPaths.DataDir, LauncherPaths.LogDir)).ConfigureAwait(true);
        if (titleDumps is { } dumps)
            detail += $"\n{dumps.Report}";
        token.ThrowIfCancellationRequested();
        if (evidence is { Error.Length: > 0 } found)
            detail += $"\n{found.Name}: {found.Error}";
        // 变量名别叫 crash：上面端口日志那一块已经用过这个模式变量名。
        if (gameCrash is { File.Length: > 0 } crashed)
        {
            if (crashed.Exception.Length > 0)
                detail += $"\n{crashed.Name}: {crashed.Exception}";
            if (crashed.Frame.Length > 0 && !crashed.Exception.Contains(crashed.Frame, StringComparison.Ordinal))
                detail += $"\n栈顶: {crashed.Frame}";
            detail += $"\n崩溃日志: {crashed.File}";
            LauncherLog.Write("launch",
                $"游戏崩溃证据：{crashed.File}（{crashed.Exception}）");
        }
        reportEarlyExit(gameCrash?.Exception ?? evidence?.Error ?? portLog?.Report ??
            observedError ?? detail);
        if (plan.Notes.Count > 0)
            detail += "\n" + string.Join("\n", plan.Notes);

        var rdna4Kind = LauncherLarpLaunch.DiagnoseRdna4Crash(
            repo, plan.Exe, code, larpFailures, detail, plan.Env, startupExit, upscalerKey: upscalerKey, args: plan.Args);
        if (rdna4Kind == LauncherLarpLaunch.Rdna4CrashKind.UpscalerInitBreakpoint)
        {
            reason = localize("rdna4UpscalerCrashReason");
            detail += $"\n{reason}";
        }
        else if (rdna4Kind == LauncherLarpLaunch.Rdna4CrashKind.MiniXsDriverInternalError)
        {
            reason = localize("rdna4MiniXsCrashReason");
            detail += $"\n{reason}";
        }

        return new(reason, detail, rdna4Kind == LauncherLarpLaunch.Rdna4CrashKind.UpscalerInitBreakpoint,
            Ai.AiDialogEvidence.FromExit(code, gameCrash?.Exception, gameCrash?.Frame, portLog?.Report, evidence?.RefusedMb ?? 0));
    }

    private static async Task<string?> RuntimeEvidenceAsync(RepositoryVersion version, string portDir,
        CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMilliseconds(600));
        var checkToken = limit.Token;
        try
        {
            return await Task.Run(() => RepositoryLaunchCheck.OptionalRuntimeKeyAsync(version, portDir, checkToken),
                checkToken).WaitAsync(checkToken).ConfigureAwait(false);
        }
        catch (Exception) { return null; } // Optional diagnostics cannot suppress the original crash dialog.
    }
}
