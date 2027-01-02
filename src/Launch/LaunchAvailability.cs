using LauncherVI.Engine;

namespace LauncherVI;

internal static class LaunchAvailability
{
    internal readonly record struct Local(string Path, string GameDir, bool Generated)
    {
        internal static Local Capture(LauncherSettings settings) => new(settings.Ui.CustomRepositoryExecutable,
            settings.GameDir, LauncherLocalRepository.NormalizeArguments(settings.Ui.CustomRepositoryArguments).Length == 0);

        internal Task<(bool Exists, bool ChooseDirectory)> ProbeAsync(CancellationToken token)
        {
            var snapshot = this;
            return Task.Run(() =>
            {
                bool exists = LauncherLocalRepository.IsExecutable(snapshot.Path);
                bool choose = exists && string.IsNullOrWhiteSpace(snapshot.GameDir) && snapshot.Generated &&
                    (LauncherLocalRepository.IsWingVIn(snapshot.Path) || LauncherLocalRepository.IsStandaloneLmb(snapshot.Path));
                return (exists, choose);
            }, token).WaitAsync(token);
        }
    }

    internal sealed class LocalChecks
    {
        private int _revision;
        private bool _checking;
        private string? _selection;
        private int _selectionRevision;

        internal void Refresh(string? selection)
        {
            ++_revision;
            if (_selection == selection) return;
            _selection = selection;
            ++_selectionRevision;
        }

        internal async Task<(bool Exists, bool ChooseDirectory)?> CheckAsync(bool click, Func<Local?> capture,
            CancellationToken token, Func<Local, CancellationToken, Task<(bool, bool)>>? probe = null)
        {
            if (token.IsCancellationRequested || (click && _checking) || capture() is not { } local) return null;
            int revision = click ? _selectionRevision : _revision;
            if (click) _checking = true;
            try
            {
                var result = await (probe == null ? local.ProbeAsync(token) : probe(local, token));
                if (token.IsCancellationRequested || revision != (click ? _selectionRevision : _revision) ||
                    capture() != local) return null;
                return result;
            }
            finally { if (click) _checking = false; }
        }
    }

    internal static bool NeedsDirectory(LauncherSettings settings, string? repo, string wanted,
        Func<string, string, bool?> needsGamePath)
    {
        if (settings.HasGameDirectory) return false;
        if (repo is null) return true;
        if (repo == LauncherLocalRepository.Id)
        {
            // Explicit local commands can carry their own game path.
            string exe = settings.Ui.CustomRepositoryExecutable;
            return LauncherLocalRepository.NormalizeArguments(settings.Ui.CustomRepositoryArguments).Length == 0
                && LauncherLocalRepository.IsExecutable(exe)
                && (LauncherLocalRepository.IsWingVIn(exe) || LauncherLocalRepository.IsStandaloneLmb(exe));
        }
        var installed = settings.FindInstalled(repo);
        if (LaunchRequest.Deployment(installed, wanted) is not null)
            return string.IsNullOrWhiteSpace(settings.EffectivePortsDir);
        return needsGamePath(repo, wanted.Length > 0 ? wanted : installed?.Version ?? string.Empty) != false;
    }

    internal static RepositoryVersion? BlockedVersion(LauncherSettings settings, RepositoryCatalog? catalog,
        string? repo, string requested)
    {
        if (string.IsNullOrEmpty(repo) || repo == LauncherLocalRepository.Id) return null;
        var record = catalog?.Find(repo);
        if (record is null) return null;
        string? target = string.IsNullOrEmpty(requested) ? settings.FindInstalled(repo)?.Version : requested;
        if (!string.IsNullOrEmpty(target))
            return record.Versions.FirstOrDefault(v => !v.IsLauncherCompatible &&
                string.Equals(v.Name, target, StringComparison.OrdinalIgnoreCase));
        return record.LatestCompatible is null ? record.Versions.FirstOrDefault(v => !v.IsLauncherCompatible) : null;
    }
}
