using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// Five-tier Performance to Quality slider card inside the Quick Params flyout,
/// providing real-time hardware-anchored FPS and VRAM pressure estimates plus 1-click apply.
/// </summary>
public sealed partial class LaunchParamsFlyoutPane
{
    private PrimaryGpuInfo? _tierGpu;
    private GraphicsTierPlan? _tierPlan;
    private bool _tierLoading;
    private (LaunchParameterTarget Target, string Version, string? Directory, string? Profile)? _tierIdentity;

    private static readonly string[] TierNameKeys =
    [
        "graphicsTier0", "graphicsTier1", "graphicsTier2", "graphicsTier3", "graphicsTier4"
    ];

    private void ApplyGraphicsTierLabels()
    {
        if (GraphicsTierHeading is null)
            return;
        GraphicsTierHeading.Text = Text("graphicsTierHeading");
        GraphicsTierPerfEnd.Text = Text("graphicsTierEndPerf");
        GraphicsTierQualityEnd.Text = Text("graphicsTierEndQuality");
        GraphicsTierApplyButton.Content = Text("graphicsTierApply");
        AutomationProperties.SetName(GraphicsTierSlider, Text("graphicsTierHeading"));
        AutomationProperties.SetName(GraphicsTierApplyButton, Text("graphicsTierApply"));
    }

    private void RefreshGraphicsTierCard()
    {
        if (GraphicsTierCard is null || !_isOpen || _isClosing)
            return;

        var settings = _access.Current;
        string repo = _parameterTarget.Repo;
        if (string.IsNullOrWhiteSpace(repo) || repo == LauncherLocalRepository.Id)
        {
            _tierPlan = null;
            _tierIdentity = null;
            GraphicsTierCard.Visibility = Visibility.Collapsed;
            return;
        }

        GraphicsTierCard.Visibility = Visibility.Visible;
        _tierGpu ??= LauncherGraphicsTier.DetectPrimaryGpu();

        var identity = (_parameterTarget, _activeFlyoutVersion, _activeFlyoutInstallDir, _activeFlyoutProfile?.Id);
        if (_tierIdentity != identity)
        {
            _tierIdentity = identity;
            int inferred = LauncherGraphicsTier.InferInitialTier(
                _activeFlyoutProfile, repo, settings, _flyoutSettingsIni, _flyoutControlsIni, _tierGpu);
            _tierLoading = true;
            try { GraphicsTierSlider.Value = inferred; }
            finally { _tierLoading = false; }
        }

        UpdateGraphicsTierPreview((int)Math.Round(GraphicsTierSlider.Value));
    }

    private void UpdateGraphicsTierPreview(int tier)
    {
        if (_tierGpu is null || !_isOpen || _isClosing || GraphicsTierCard.Visibility != Visibility.Visible)
            return;

        tier = Math.Clamp(tier, 0, LauncherGraphicsTier.TierCount - 1);
        var settings = _access.Current;
        string repo = _parameterTarget.Repo;

        GraphicsTierPlan plan = _activeFlyoutProfile is { } profile
            ? LauncherGraphicsTier.BuildPortProfilePlan(
                profile, repo, tier, _tierGpu,
                settings.PortProfileValuesFor(repo), _flyoutSettingsIni, _flyoutControlsIni, FlyoutLocale())
            : LauncherGraphicsTier.BuildClassicPlan(settings.EffectiveParamsFor(repo), tier, _tierGpu, Text);
        _tierPlan = plan;

        bool fgBoost = LauncherGraphicsTier.PlanUsesFrameGen(plan, tier, _tierGpu);
        GraphicsTierEstimate estimate = LauncherGraphicsTier.Estimate(repo, tier, _tierGpu, fgBoost);

        string tierLabel = Text(TierNameKeys[tier]);
        bool isRecommended = tier == estimate.RecommendedTier;
        GraphicsTierNameText.Text = isRecommended
            ? $"{tierLabel} · {Text("graphicsTierRecommendedBadge")}"
            : tierLabel;

        // Estimated FPS badge
        string fpsStr = string.Format(CultureInfo.CurrentCulture, Text("graphicsTierFpsFormat"), estimate.EstimatedFps);
        GraphicsTierFpsValue.Text = fgBoost ? fpsStr + " (FG)" : fpsStr;

        Color fpsColor = estimate.EstimatedFps >= 60
            ? Color.FromArgb(255, 34, 168, 92)
            : estimate.EstimatedFps >= 40
                ? ((Resources["FpAccentStrongBrush"] as SolidColorBrush)?.Color ?? Color.FromArgb(255, 214, 43, 108))
                : Color.FromArgb(255, 217, 119, 6);
        GraphicsTierFpsValue.Foreground = _highContrast ? (Brush)Resources["FpTextBrush"] : new SolidColorBrush(fpsColor);

        // Source & GPU sub-caption
        string sourceText = estimate.Source switch
        {
            GraphicsEstimateSource.StarScout => string.Format(CultureInfo.CurrentCulture, Text("graphicsTierSourceScout"), estimate.StarScoutSamples ?? 3),
            GraphicsEstimateSource.LocalGpu => Text("graphicsTierSourceGpu"),
            _ => Text("graphicsTierSourceGeneric"),
        };
        string vramText = Text(estimate.VramPressure switch
        {
            GraphicsVramPressure.Low => "graphicsTierVramLow",
            GraphicsVramPressure.Medium => "graphicsTierVramMedium",
            GraphicsVramPressure.High => "graphicsTierVramHigh",
            _ => "graphicsTierVramCritical",
        });
        string gpuPart = estimate.GpuLabel.Length > 0 ? estimate.GpuLabel + " · " : string.Empty;
        GraphicsTierMetaText.Text = $"{gpuPart}{sourceText} · {vramText} (~{estimate.EstimatedVramGiB:0.#} GB)";

        // Key option summary line
        GraphicsTierSummaryText.Text = plan.SummaryItems.Count > 0
            ? string.Join(" · ", plan.SummaryItems)
            : Text("graphicsTierNoChanges");

        bool gameRunning = _access.Game.IsRunning && _activeFlyoutProfile is not null;
        GraphicsTierApplyButton.IsEnabled = ApplyButton.IsEnabled && !gameRunning && plan.ChangedCount > 0;
        GraphicsTierApplyButton.Content = plan.ChangedCount > 0
            ? string.Format(CultureInfo.CurrentCulture, Text("graphicsTierApplyCount"), plan.ChangedCount)
            : Text("graphicsTierAlreadyMatched");
    }

    private void GraphicsTierSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_tierLoading || GraphicsTierNameText is null || _tierGpu is null)
            return;
        int tier = Math.Clamp((int)Math.Round(args.NewValue), 0, LauncherGraphicsTier.TierCount - 1);
        SoundRequested?.Invoke(this, "progress");
        UpdateGraphicsTierPreview(tier);
    }

    private void GraphicsTierApplyButton_Click(object sender, RoutedEventArgs args)
    {
        if (!_isOpen || _isClosing || _loading || _flyoutProfileLoading || !ApplyButton.IsEnabled ||
            _tierPlan is not { ChangedCount: > 0 } plan || _tierGpu is null)
            return;

        // A delayed click must never apply another repository's preview or switch
        // from an independent profile to the global parameter set.
        var settings = _access.Current;
        var target = LaunchParameterTarget.Selected(settings);
        string repo = target.Repo;
        if (target != _parameterTarget || string.IsNullOrWhiteSpace(repo) || repo == LauncherLocalRepository.Id
            || _tierIdentity != (target, settings.Ui.SelectedVersion, FlyoutInstallDir(repo), _activeFlyoutProfile?.Id)
            || plan.ClassicMode != (_activeFlyoutProfile is null)
            || (_activeFlyoutProfile is { } active && !IsCurrentFlyoutProfile(active)))
        {
            Refresh();
            return;
        }

        if (_activeFlyoutProfile is { } profile)
        {
            if (_access.Game.IsRunning)
            {
                ApplyHint.Text = Text("workshopPresetGameRunning");
                return;
            }
            var (savedCount, error) = LauncherGraphicsTier.ApplyPortProfilePlan(_access.Profiles, _access.Read,
                profile, repo, plan, settings, _activeFlyoutInstallDir);
            if (error is not null)
            {
                ApplyHint.Text = string.Format(CultureInfo.CurrentCulture, Text("portProfileSaveFailedFormat"), error);
                return;
            }
            SoundRequested?.Invoke(this, "selected");
            Refresh();
            ApplyHint.Text = string.Format(CultureInfo.CurrentCulture, Text("graphicsTierAppliedFormat"), savedCount);
            ParamsChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            if (!LauncherGraphicsTier.ApplyClassicPlan(_access.Profiles, target, plan.Tier, _tierGpu))
            {
                ApplyHint.Text = Text("graphicsTierSaveFailed");
                return;
            }
            SoundRequested?.Invoke(this, "selected");
            Refresh();
            ApplyHint.Text = string.Format(CultureInfo.CurrentCulture, Text("graphicsTierAppliedFormat"), plan.ChangedCount);
            ParamsChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
