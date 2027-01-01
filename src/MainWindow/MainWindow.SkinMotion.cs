using System.Runtime.CompilerServices;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly SliderSoundGate _sliderSoundGate = new();
    private Slider? _draggingThemeSlider;
    private Slider? _keyboardThemeSlider;
    private bool _keyboardSliderMoved;
    private bool SkinMotionAllowed => !_closed && !_skinRecovery && !_reduceMotion && !SolidBackground &&
        _systemColors.AnimationsEnabled;

    private string? SkinRecommendation(string surface) =>
        ActiveSkinPack?.Skin?.Animations.GetValueOrDefault(surface);

    private SkinMotionPreset ResolveMotion(string surface, string choice) =>
        SkinMotionPolicy.Resolve(SkinMotionAllowed, choice, SkinRecommendation(surface), ActiveSkinPack?.Id);

    private SkinMotionPreset IntroPreset => ResolveMotion("intro", _appearance.IntroMotion);
    private SkinMotionPreset LoadingPreset => ResolveMotion("loading", _appearance.LoadingMotion);
    private SkinMotionPreset PagePreset => ResolveMotion("page", _appearance.PageMotion);
    private bool SuppressPageMotion => !ShellMotion || PagePreset == SkinMotionPreset.None;
    private SkinMotionPreset DialogPreset => ResolveMotion("dialog", _appearance.DialogMotion);
    private SkinMotionPreset ControlPreset => ResolveMotion("control", _appearance.ControlMotion);

    private bool UseSkinIntroMedia => ActiveSkinPack is { } pack &&
        SkinMotionPolicy.UseMedia(_appearance.IntroMotion, SkinRecommendation("intro"), SkinMotionAllowed,
            pack.LauncherIntroFrames.Count > 0 || pack.LauncherIntroVideo is not null || pack.SupportsLayeredScenePlayback)
        && LauncherThemeSupport.IsSupported;

    private bool UseSkinLoadingMedia => ActiveSkinPack is { } pack &&
        SkinMotionPolicy.UseMedia(_appearance.LoadingMotion, SkinRecommendation("loading"), SkinMotionAllowed,
            pack.GameLaunchIntroFrames.Count > 0 || pack.GameLaunchLoopFrames.Count > 0 ||
            pack.GameLaunchLoopVideo is not null || pack.SupportsLayeredScenePlayback)
        && LauncherThemeSupport.IsSupported;

    private void ApplySkinMotionSettings()
    {
        if (_wordmarkSkip is not null && !CanShowWordmark) SkipWordmark();
        SyncThemeSoundProvider();
        ThemePlayback.IntroPreset = IntroPreset;
        ThemePlayback.LoadingPreset = LoadingPreset;
        if (PreferencesPane.IsOpen) PreferencesPane.SetPageMotionSuppressed(SuppressPageMotion);
        if (PagePreset == SkinMotionPreset.None) FinishPageMotion();
        if (LoadingPreset == SkinMotionPreset.None) StopLaunchExpansion();
        if (ThemePlayback.HasLauncherRun && !UseSkinIntroMedia)
            _ = _modules.Theme.CompleteAsync("theme.hide", () => ThemePlayback.HideAsync());
        if (_launchLoadingScreenOpen && !UseSkinLoadingMedia)
        {
            if (_themePreviewCancellation is not null) _ = _modules.Theme.RunAsync("ReturnFromLaunchLoading", () => ReturnFromLaunchLoadingAsync());
            else ThemePlayback.UseStaticLoading();
        }
    }

    private void InitializeJobSounds()
    {
        var jobs = _jobs;
        var dispatcher = DispatcherQueue;
        var heard = new ConditionalWeakTable<LauncherJob, object>();
        jobs.Changed += OnJobChanged;
        _modules.Theme.OnClose("SkinMotion", () => jobs.Changed -= OnJobChanged);

        void OnJobChanged(LauncherJob job)
        {
            var state = job.State;
            if (state is not (LauncherJobState.Done or LauncherJobState.Failed)) return;
            // Jobs can log more messages after completion, and callbacks arrive on workers.
            lock (heard)
            {
                if (heard.TryGetValue(job, out _)) return;
                heard.Add(job, new object());
            }
            dispatcher.TryEnqueue(() =>
            {
                if (!_closed && _windowActive && !_hiddenInTray && !IsWindowMinimized() && !_settingsSession.Game.IsRunning)
                    PlayThemeSound(state == LauncherJobState.Done ? "success" : "error");
            });
        }
    }

    // Some sections, item templates and dialogs are created after Root.Loaded.
    // Attach to their first real input without scanning or retaining a popup tree.
    private void ThemeScope_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        _pendingThemeKeySound = null;
        _draggingThemeSlider = _keyboardThemeSlider = null;
        _keyboardSliderMoved = false;
        if (_closed || !args.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
        if (PrepareSkinInteraction(args.OriginalSource as DependencyObject) is Slider slider)
            _draggingThemeSlider = slider;
    }

    private Control? PrepareSkinInteraction(DependencyObject? source)
    {
        Control? target = null;
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Slider or ToggleSwitch or ComboBox)
            {
                target = (Control)node;
                break;
            }
            if (node is ButtonBase button) target ??= button;
            if (node is UserControl or ContentDialog) break;
        }
        if (target is not { IsEnabled: true }) return null;
        AttachThemeSoundHandler(target);
        if (target is not Slider) SkinMotionEffects.Pulse(target, ControlPreset);
        return target;
    }

    private static bool IsSliderKey(VirtualKey key) => key is VirtualKey.Left or VirtualKey.Right or
        VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown;

    private void ThemeScope_KeyUp(object sender, KeyRoutedEventArgs args)
    {
        if (!IsSliderKey(args.Key) || _keyboardThemeSlider is not { } slider) return;
        _keyboardThemeSlider = null;
        if (_keyboardSliderMoved && slider.IsLoaded && slider.IsEnabled)
            PlayThemeSound("sliderRelease");
        _keyboardSliderMoved = false;
    }

    private void ThemeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (sender is not Slider { IsEnabled: true } slider) return;
        if (ReferenceEquals(slider, _keyboardThemeSlider) && slider.FocusState == FocusState.Keyboard)
            _keyboardSliderMoved = true;
        else if (!ReferenceEquals(slider, _draggingThemeSlider)) return;
        PlayThemeSound("sliderDrag");
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (sender is ComboBox { IsDropDownOpen: true, IsEnabled: true } && args.AddedItems.Count > 0)
            PlayThemeSound("select");
    }
}
