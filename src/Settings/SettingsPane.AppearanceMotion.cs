using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private static readonly string[] MotionChoices =
        ["theme", "native", "none", "fade", "slide", "classic", "layers", "coast", "blocks"];

    private string MotionPresetLabel(string choice) => _text(choice switch
    {
        "native" => "skinMotionNative",
        "none" => "skinMotionNone",
        "fade" => "skinMotionFade",
        "slide" => "skinMotionSlide",
        "classic" => "skinMotionClassic",
        "layers" => "skinMotionLayers",
        "coast" => "skinMotionCoast",
        "blocks" => "skinMotionBlocks",
        _ => "skinFollowTheme"
    });

    private void ApplyMotionLabels()
    {
        void Label(ComboBox field, TextBlock label, string key)
        {
            label.Text = _text(key);
            AutomationProperties.SetLabeledBy(field, label);
        }
        AnimationSummaryLabel.Text = _text("skinAnimations");
        AnimationDescription.Text = _text("skinAnimationsHint");
        Label(IntroMotionComboBox, IntroMotionLabel, "themeIntroGroup");
        Label(LoadingMotionComboBox, LoadingMotionLabel, "themeLoadingGroup");
        Label(PageMotionComboBox, PageMotionLabel, "skinMotionPage");
        Label(DialogMotionComboBox, DialogMotionLabel, "skinMotionDialog");
        Label(ControlMotionComboBox, ControlMotionLabel, "skinMotionControl");
        ThemeStatusBarScaleLabel.Text = _text("themeStatusBarScale");
        AutomationProperties.SetLabeledBy(ThemeStatusBarScaleSlider, ThemeStatusBarScaleLabel);
        ThemePackPreviewIntroButton.Content = _text("themePackPreviewLauncher");
        ThemePackPreviewLoadingButton.Content = _text("themePackPreviewGame");
    }

    private void UpdateMotionOptions(LauncherThemePack? theme)
    {
        var options = MotionChoices.Select(id => new ThemePackOption(id, MotionPresetLabel(id))).ToArray();
        SyncComboBoxOptions(IntroMotionComboBox, options, _appearance.IntroMotion);
        SyncComboBoxOptions(LoadingMotionComboBox, options, _appearance.LoadingMotion);
        SyncComboBoxOptions(PageMotionComboBox, options, _appearance.PageMotion);
        SyncComboBoxOptions(DialogMotionComboBox, options, _appearance.DialogMotion);
        SyncComboBoxOptions(ControlMotionComboBox, options, _appearance.ControlMotion);

        string[] choices = [_appearance.IntroMotion, _appearance.LoadingMotion, _appearance.PageMotion,
            _appearance.DialogMotion, _appearance.ControlMotion];
        AnimationSummaryText.Text = choices.All(choice => choice == choices[0])
            ? MotionPresetLabel(choices[0]) : _text("skinMotionMixed");
        AutomationProperties.SetName(AnimationSummaryButton, AnimationSummaryLabel.Text + "\n" + AnimationSummaryText.Text);
        AutomationProperties.SetHelpText(AnimationSummaryButton, AnimationDescription.Text);

        // Only installed media used by the current pack has playback controls. A skin with
        // just a preset needs neither a media player nor the loading overlay scale setting.
        bool intro = false, loading = false;
        if (theme is not null && _skinMotionAllowed && LauncherThemeSupport.IsSupported)
        {
            intro = SkinMotionPolicy.UseMedia(_appearance.IntroMotion, theme.Skin?.Animations.GetValueOrDefault("intro"),
                true, theme.LauncherIntroFrames.Count > 0 || theme.LauncherIntroVideo is not null || theme.SupportsLayeredScenePlayback);
            loading = SkinMotionPolicy.UseMedia(_appearance.LoadingMotion, theme.Skin?.Animations.GetValueOrDefault("loading"),
                true, theme.GameLaunchLoopVideo is not null || theme.GameLaunchIntroFrames.Count > 0 ||
                    theme.GameLaunchLoopFrames.Count > 0 || theme.SupportsLayeredScenePlayback);
        }
        ThemePackPreviewIntroButton.IsEnabled = intro;
        ThemePackPreviewLoadingButton.IsEnabled = loading;
        ThemePackPreviewIntroButton.Visibility = intro ? Visibility.Visible : Visibility.Collapsed;
        ThemePackPreviewLoadingButton.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        MediaPreviewActions.Visibility = intro || loading ? Visibility.Visible : Visibility.Collapsed;
        ThemeStatusBarScaleSlider.IsEnabled = loading;
        ThemeStatusBarScaleSection.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        ThemeStatusBarScaleSlider.Value = Math.Clamp(_appearance.LoadingStatusBarScalePercent, 75, 140);
        ThemeStatusBarScaleValue.Text = string.Format(_text("themeStatusBarScaleFormat"), (int)ThemeStatusBarScaleSlider.Value);
        ArrangeMotionFields(AnimationContent.ActualWidth);
    }

    private void MotionPreset_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_themeControlsReady || sender is not ComboBox { SelectedValue: string id } field) return;
        if (field == IntroMotionComboBox) Commit(_appearance with { IntroMotion = id, UseLauncherIntro = id != "none" });
        else if (field == LoadingMotionComboBox) Commit(_appearance with { LoadingMotion = id, UseGameLoadingScreen = id != "none" });
        else if (field == PageMotionComboBox) Commit(_appearance with { PageMotion = id });
        else if (field == DialogMotionComboBox) Commit(_appearance with { DialogMotion = id });
        else if (field == ControlMotionComboBox) Commit(_appearance with { ControlMotion = id });
    }

    private void AnimationContent_SizeChanged(object sender, SizeChangedEventArgs args) =>
        ArrangeMotionFields(args.NewSize.Width);

    private void ArrangeMotionFields(double width)
    {
        if (width <= 0) return;
        bool stack = width < 392;
        foreach (var row in AnimationFields.Children.OfType<Grid>().Append((Grid)MotionEffectsCard.Child))
        {
            row.ColumnDefinitions[1].Width = new GridLength(stack ? 0 : 192);
            row.ColumnSpacing = stack ? 0 : 12;
            row.RowSpacing = stack ? 5 : 0;
            Grid.SetColumnSpan((FrameworkElement)row.Children[0], stack ? 2 : 1);
            var field = (FrameworkElement)row.Children[1];
            Grid.SetColumn(field, stack ? 0 : 1);
            Grid.SetColumnSpan(field, stack ? 2 : 1);
            Grid.SetRow(field, stack ? 1 : 0);
        }
        bool split = !stack && ThemePackPreviewIntroButton.IsEnabled && ThemePackPreviewLoadingButton.IsEnabled;
        Grid.SetColumnSpan(ThemePackPreviewIntroButton, split ? 1 : 2);
        Grid.SetColumn(ThemePackPreviewLoadingButton, split ? 1 : 0);
        Grid.SetColumnSpan(ThemePackPreviewLoadingButton, split ? 1 : 2);
        Grid.SetRow(ThemePackPreviewLoadingButton, stack && ThemePackPreviewIntroButton.IsEnabled ? 1 : 0);
    }
}
