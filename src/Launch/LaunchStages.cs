namespace LauncherVI;

internal enum LaunchStep { Ready, Deployed, Compiled, Aborted, ExtrasCancelled, PathFailed, OpenFullSettings, AskAi }

internal enum PortProfileFirstLaunchAction { SaveAndLaunch, OpenFullSettings, AskAi, SkipAndLaunch }

// One run owns the stage and the decision to stop between deployment, compilation and launch.
internal sealed class LaunchStages(bool oneClick, bool trial, bool deploy, string trialError, Func<bool>? active = null)
{
    internal string FailureStage { get; set; } = "launch-preflight";
    internal bool ShaderPrecompileSkippedByUser { get; private set; }

    internal async Task PresentAsync(ModuleLifetime launch, bool expand, Action refreshSave,
        Action expandButton, Action updateStop, Func<Task> loading, Func<Task> paint, CancellationToken token, Action? started = null)
    {
        EnsureCurrent(token);
        refreshSave();
        EnsureCurrent(token);
        // Measure before the stop action takes part of the button width.
        if (expand) launch.TryRun("launch.expand", expandButton);
        EnsureCurrent(token);
        launch.TryRun("launch.stop-button", updateStop);
        EnsureCurrent(token);
        await loading();
        EnsureCurrent(token);
        if (started != null)
        {
            launch.TryRun("launch.starting", started);
            EnsureCurrent(token);
        }
        if (expand) await launch.RunAsync("launch.paint", paint);
        EnsureCurrent(token);
    }

    internal void EnsureCurrent(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (active?.Invoke() == false) throw new LaunchSupersededException(token);
    }

    // A late rejection belongs to the cancelled run, just like a late success.
    private bool Current(bool value, CancellationToken token)
    {
        EnsureCurrent(token);
        return value;
    }

    internal async Task<bool> HandoffAsync(Func<bool> current, Func<Task<bool>> save,
        Func<Task> prepareMemory, Action capture, Func<Task<bool>> beginSession, CancellationToken token)
    {
        void Check()
        {
            EnsureCurrent(token);
            if (!current()) throw new OperationCanceledException(token);
        }

        FailureStage = "launch-save";
        Check();
        if (!await save()) return false;
        Check();
        await prepareMemory();
        Check();
        FailureStage = "launch-process";
        capture();
        Check();
        // The caller keeps the attempt for cleanup even when it lost visibility while awaiting plugins.
        bool visible = await beginSession();
        Check();
        if (!visible) throw new OperationCanceledException(token);
        return true;
    }

    internal async Task<LaunchStep> PrepareAsync(
        Func<bool> missing, Func<bool, Task<bool>> pathReady, Func<Action, Task<bool>> install,
        Action deployed, Func<Task<bool>> cacheReady, Func<Task<bool>> extrasReady,
        Func<Task<(PrecompileOutcome Outcome, bool Translated)>> compile, CancellationToken token)
    {
        EnsureCurrent(token);
        if (!deploy && !Current(await pathReady(false), token)) return LaunchStep.PathFailed;
        EnsureCurrent(token);
        FailureStage = "deploy-install";
        deploy |= missing();
        if (trial && deploy) throw new InvalidOperationException(trialError);
        if (!Current(await install(() =>
        {
            if (trial) throw new InvalidOperationException(trialError);
            deploy = true;
        }), token)) return LaunchStep.Aborted;
        if (deploy)
        {
            deployed();
            EnsureCurrent(token);
            if (!oneClick && !trial) return LaunchStep.Deployed;
            if (!Current(await pathReady(true), token)) return LaunchStep.PathFailed;
        }
        EnsureCurrent(token);
        FailureStage = "launch-cache";
        if (!Current(await cacheReady(), token)) return LaunchStep.Aborted;
        FailureStage = "launch-plan";
        if (!Current(await extrasReady(), token)) return LaunchStep.ExtrasCancelled;
        FailureStage = "precompile";
        var (outcome, translated) = await compile();
        EnsureCurrent(token);
        ShaderPrecompileSkippedByUser = outcome == PrecompileOutcome.SkippedByUser;
        if (outcome == PrecompileOutcome.Aborted) return LaunchStep.Aborted;
        if (outcome == PrecompileOutcome.Succeeded && !translated && !oneClick && !trial)
            return LaunchStep.Compiled;
        FailureStage = "launch-plan";
        return LaunchStep.Ready;
    }

    // A trial must not prompt for (or persist) a new profile. Only work that may have
    // changed dependencies or the selected contract requires a second extras check.
    internal async Task<LaunchStep> ConfirmProfileAsync(bool compiled,
        Func<Task<PortProfileFirstLaunchAction>>? prompt, Func<bool> contractChanged,
        Func<Task<bool>> checkExtras, CancellationToken token, Func<bool>? contractCurrent = null)
    {
        EnsureCurrent(token);
        bool prompted = false;
        if (!trial && prompt is not null)
        {
            prompted = true;
            var action = await prompt();
            EnsureCurrent(token);
            if (action == PortProfileFirstLaunchAction.OpenFullSettings) return LaunchStep.OpenFullSettings;
            if (action == PortProfileFirstLaunchAction.AskAi) return LaunchStep.AskAi;
        }
        if ((compiled || prompted || contractChanged()) && !Current(await checkExtras(), token))
            return LaunchStep.ExtrasCancelled;
        EnsureCurrent(token);
        if (contractCurrent?.Invoke() == false) throw new InvalidOperationException(trialError);
        return LaunchStep.Ready;
    }
}

internal sealed class LaunchSupersededException(CancellationToken token) : OperationCanceledException(token);
