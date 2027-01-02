using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class LaunchParamsPane
{
    // Only read labels populated by ApplyLocalization. The preview, advisory hints,
    // command line and user-defined switches can all contain private values.
    private IEnumerable<(TextBlock Label, FrameworkElement Target, TextBlock? Hint)> LaunchFields(bool specialized)
    {
        bool localProfile = specialized && _access.Current.Ui.SelectedRepo == LauncherLocalRepository.Id;
        bool extras = !localProfile || _access.Current.Ui.CustomRepositoryPassLaunchParams;
        if (specialized)
        {
            if (!localProfile) yield return (ProfileRecommendText, ProfileRecommendButton, null);
            yield return (ProfileQuickText, ProfileQuickButton, null);
            if (!localProfile) yield return (ProfileShareText, ProfileShareButton, null);
            yield return (ProfileReloadText, ProfileReloadButton, null);
            yield return (ProfileOpenDirText, ProfileOpenDirButton, null);
            if (localProfile) yield return (RepositoryOptionsTitle, RepositoryOptionsCard, RepositoryOptionsHint);
            if (extras) yield return (ProfileExtrasToggleTitle, ProfileExtrasToggleButton, ProfileExtrasToggleHint);
        }
        else
        {
            yield return (RepositoryOptionsTitle, RepositoryOptionsCard, RepositoryOptionsHint);
            yield return (PictureTitle, PictureTitle, PictureHint);
            yield return (OverrideGameSettingsTitle, OverrideGameSettingsToggle, OverrideGameSettingsHint);
            yield return (PerRepoTitle, PerRepoToggle, PerRepoHint);
            yield return (ResLabel, ResSelector, PictureTitle);
            yield return (DlssLabel, DlssSelector, PictureTitle);
            yield return (RayTracingLabel, RayTracingSelector, PictureTitle);
            yield return (TextureQualityLabel, TextureQualitySelector, PictureTitle);
            yield return (VSyncLabel, VSyncSelector, PictureTitle);
            yield return (FramegenLabel, FramegenSelector, PictureTitle);
            yield return (FramegenMultiplierLabel, FramegenMultiplierSelector, PictureTitle);
            yield return (FpsLabel, FpsBox, PictureTitle);
            yield return (SeriesSTitle, SeriesSToggle, SeriesSHint);
            yield return (SeriesSRetryHint, SeriesSRetryToggle, SeriesSTitle);
        }
        if (extras)
        {
            yield return (ExtraSetsTitle, ExtraSetsTitle, ExtraSetsHint);
            yield return (ExtraArgsTitle, ExtraArgsBox, ExtraArgsHint);
        }
        yield return (PreviewTitle, PreviewTitle, null);
    }

    internal void IndexLaunchSettings(Action<string, string, string> add)
    {
        var profile = ResolveCurrentProfile(forSearch: true);
        foreach (var (label, target, hint) in LaunchFields(profile is not null))
            add(label.Text, hint?.Text ?? string.Empty, target.Name);
        if (profile is null) return;

        string locale = CurrentLocale;
        string repo = _access.Current.Ui.SelectedRepo;
        foreach (var page in profile.Pages)
        {
            string title = page.Title(locale);
            add(title, page.Description(locale), $"page:{page.Id}");
            bool keybinds = ShouldRenderAsKeybindsPage(profile, page);
            if (keybinds && profile.KeybindSchema is { } schema)
            {
                foreach (var group in schema.Groups)
                    foreach (var action in group.Actions)
                        add(action.Label(locale), Describe(group.Label(locale), action.Description(locale)),
                            $"binding:{page.Id}:{action.Key}");
            }
            var options = keybinds ? KeybindOptions(page, profile.KeybindSchema!)
                : page.Sections.SelectMany(s => s.Options).Where(o => !o.Kind.Equals("keybinds", StringComparison.OrdinalIgnoreCase));
            foreach (var option in options)
            {
                string description = VodkaConsolePreset.Supports(repo, profile, option)
                    ? VodkaConsolePreset.Hint(locale) : option.Description(locale);
                add(option.Label(locale), Describe(title, description), $"option:{page.Id}:{option.Key}");
                if (VodkaAspectEditor.Supports(profile, option))
                    add(VodkaAspectEditor.Label(locale), option.Label(locale), $"aspect:{page.Id}:{option.Key}");
            }
        }

        static string Describe(string context, string hint) => hint.Length == 0 ? context : $"{context} · {hint}";
    }

    internal FrameworkElement? FindLaunchSetting(string key)
    {
        if (Visibility != Visibility.Visible || IsPageActive?.Invoke() == false || IsCapturingKeybind) return null;
        _pendingOptionReveal = null;
        foreach (var (_, target, _) in LaunchFields(_activeProfile is not null))
        {
            if (target.Name != key) continue;
            if (_activeProfile is not null && (target == ExtraSetsTitle || target == ExtraArgsBox))
            {
                _profileExtrasExpanded = true;
                ApplyProfileExtrasVisibility();
            }
            return target;
        }

        var parts = key.Split(':', 3);
        if (_activeProfile is not { } profile || parts.Length < 2 ||
            profile.Pages.FirstOrDefault(p => p.Id == parts[1]) is not { } page) return null;
        if (parts.Length == 3 && parts[0] is "option" or "aspect")
        {
            var section = page.Sections.FirstOrDefault(s => s.Collapsible && s.Options.Any(o => o.Key == parts[2]));
            if (section is not null) _sectionExpandedState[section.Id] = true;
        }
        if (_activeProfilePageId != page.Id)
            SelectProfilePage(page.Id, scrollToTop: false);
        else
        {
            _advancedSearchQuery = string.Empty;
            _advancedModifiedOnly = false;
            if (_filterSearch is not null) _filterSearch.Text = string.Empty;
            _activeFilter?.Invoke();
        }
        if (parts[0] == "page") return _subPageTabs.FirstOrDefault(tab => tab.Page == page)?.Button;
        if (parts.Length != 3) return null;
        string field = parts[2];
        if (parts[0] == "binding") return _keybindEditor?.Find(field);
        var row = _activeOptionBindings.FirstOrDefault(binding => binding.Option.Key == field);
        // Later batches reuse the same reveal path as fields selected by the assistant.
        if (row is null && _pendingProfileRows is not null) _pendingOptionReveal = field;
        return parts[0] == "aspect" && row?.Aspect is { } aspect ? aspect : row?.RowRoot;
    }
}
