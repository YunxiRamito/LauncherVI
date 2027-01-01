namespace LauncherVI.Engine;

internal enum RequiredExtraPrompt { Install, Retry, Integrity }
internal enum RequiredExtraChoice { Cancel, Install, ContinueOnce }
internal enum RequiredExtraResult { Cancelled, Ready, ContinuedOnce }

/// <summary>One instance per launch click, shared by deployment, precompile and launch checks.</summary>
internal sealed class RequiredExtraPolicy
{
    private readonly HashSet<string> _overrides = new(StringComparer.OrdinalIgnoreCase);

    internal static bool ShouldInstall(IReadOnlySet<string> chosen, IReadOnlySet<string> unchosen,
        string id, bool isMod, bool defaultMigration) =>
        chosen.Contains(id) || (!unchosen.Contains(id) && (!isMod || defaultMigration));

    private string? _confirmedMissing;

    internal async Task<bool> ConfirmAdoptedAsync(string repo, string version, string directory,
        IEnumerable<string> missing, Func<Task<bool>> ask)
    {
        var keys = missing.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToArray();
        if (keys.Length == 0)
        {
            _confirmedMissing = null;
            return true;
        }
        string identity = string.Join('\0', repo, version, directory, string.Join('\0', keys));
        if (string.Equals(identity, _confirmedMissing, StringComparison.OrdinalIgnoreCase))
            return true;
        _confirmedMissing = null;
        if (!await ask())
            return false;
        _confirmedMissing = identity;
        return true;
    }

    internal async Task<RequiredExtraResult> EnsureAsync(string repo, string version, RepositoryExtra extra,
        string target, string portDir, Func<Task<RepositoryExtraInstallOutcome>> install,
        Func<RequiredExtraPrompt, Task<RequiredExtraChoice>> ask, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string key = string.Join('\0', repo, version, extra.Id, RepositoryExtras.InstalledState(extra, target));
        var check = await RepositoryExtras.CheckRequiredFilesAsync(extra, target, token, portDir);
        token.ThrowIfCancellationRequested();
        if (check.Installed)
        {
            _overrides.Remove(key);
            return RequiredExtraResult.Ready;
        }
        if (!check.IntegrityFailure && _overrides.Contains(key))
            return RequiredExtraResult.ContinuedOnce;
        _overrides.Remove(key);

        // A failed repair must not turn into a bypassable error on the next network timeout.
        bool integrityFailure = check.IntegrityFailure;
        var prompt = RequiredExtraPrompt.Install;
        while (true)
        {
            RequiredExtraChoice choice = await ask(prompt);
            token.ThrowIfCancellationRequested();
            if (choice == RequiredExtraChoice.ContinueOnce && prompt == RequiredExtraPrompt.Retry)
            {
                // A file may have been restored or replaced while the prompt was open.
                check = await RepositoryExtras.CheckRequiredFilesAsync(extra, target, token, portDir);
                token.ThrowIfCancellationRequested();
                if (check.Installed)
                    return RequiredExtraResult.Ready;
                if (check.IntegrityFailure)
                {
                    integrityFailure = true;
                    prompt = RequiredExtraPrompt.Integrity;
                    continue;
                }
                _overrides.Add(key);
                return RequiredExtraResult.ContinuedOnce;
            }
            if (choice != RequiredExtraChoice.Install)
                return RequiredExtraResult.Cancelled;

            var outcome = await install();
            token.ThrowIfCancellationRequested();
            check = await RepositoryExtras.CheckRequiredFilesAsync(extra, target, token, portDir);
            token.ThrowIfCancellationRequested();
            if (check.Installed)
                return RequiredExtraResult.Ready;
            integrityFailure |= check.IntegrityFailure || outcome.IntegrityFailure || outcome.Ok;
            prompt = integrityFailure ? RequiredExtraPrompt.Integrity : RequiredExtraPrompt.Retry;
        }
    }

    internal static void MergeChoices(Dictionary<string, string> profile, IEnumerable<string> selected,
        IEnumerable<string> unselected)
    {
        var yes = RepositoryExtras.ParseIdList(profile.GetValueOrDefault(RepositoryExtras.ChosenKey));
        var no = RepositoryExtras.ParseIdList(profile.GetValueOrDefault(RepositoryExtras.UnchosenKey));
        foreach (string id in selected) { no.Remove(id); yes.Add(id); }
        foreach (string id in unselected) { yes.Remove(id); no.Add(id); }
        profile[RepositoryExtras.RememberKey] = "1";
        profile[RepositoryExtras.ChosenKey] = string.Join(",", yes);
        profile[RepositoryExtras.UnchosenKey] = string.Join(",", no);
    }
}
