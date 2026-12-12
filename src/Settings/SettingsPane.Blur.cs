using System.Numerics;
using LauncherVI.Engine;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private const float HomeBlurAmount = 42f;
    private CompositionEffectBrush? _homeBlurBrush;
    private CompositionColorBrush? _homeBlurBase;
    private SpriteVisual? _homeBlurVisual;

    private void EnsureHomeBlur()
    {
        if (_homeBlurBrush is not null || _appearance.MotionEffects != AppearanceMotionEffects.Full || _highContrast)
            return;
        try
        {
            var compositor = ElementCompositionPreview.GetElementVisual(HomeBlur).Compositor;
            var blur = new GaussianBlurEffect
            {
                BlurAmount = HomeBlurAmount,
                BorderMode = EffectBorderMode.Hard,
                Source = new CompositionEffectSourceParameter("Backdrop"),
            };
            // With Mica the backdrop includes transparent areas. Fill them before
            // compositing over the live view so sharp text cannot show through twice.
            var result = new CompositeEffect
            {
                Sources = { new CompositionEffectSourceParameter("Base"), blur },
            };
            using var factory = compositor.CreateEffectFactory(result);
            _homeBlurBrush = factory.CreateBrush();
            _homeBlurBase = compositor.CreateColorBrush(BackdropAcrylic.TintColor);
            _homeBlurBrush.SetSourceParameter("Base", _homeBlurBase);
            _homeBlurBrush.SetSourceParameter("Backdrop", compositor.CreateBackdropBrush());
            _homeBlurVisual = compositor.CreateSpriteVisual();
            _homeBlurVisual.RelativeSizeAdjustment = Vector2.One;
            _homeBlurVisual.Brush = _homeBlurBrush;
            // Keep translucent strokes out of the near-zero blur path. Crossfade the
            // finished image only when the last part of the drawer slides away.
            var tint = ElementCompositionPreview.GetElementVisual(Backdrop);
            using var strength = compositor.CreateExpressionAnimation("Clamp(tint.Opacity * 6.0, 0.0, 1.0)");
            strength.SetReferenceParameter("tint", tint);
            _homeBlurVisual.StartAnimation("Opacity", strength);

            var clip = compositor.CreateInsetClip();
            using var edge = compositor.CreateExpressionAnimation("nav.Size.X * tint.Opacity");
            edge.SetReferenceParameter("nav", ElementCompositionPreview.GetElementVisual(PaneSurface));
            edge.SetReferenceParameter("tint", tint);
            clip.StartAnimation("LeftInset", edge);
            _homeBlurVisual.Clip = clip;
            ElementCompositionPreview.SetElementChildVisual(HomeBlur, _homeBlurVisual);
        }
        catch (Exception error)
        {
            ReleaseHomeBlur();
            LauncherLog.Write("backdrop", $"Settings blur unavailable: {error.Message}");
        }
    }

    private void ReleaseHomeBlur()
    {
        if (_homeBlurVisual is not null)
        {
            ElementCompositionPreview.SetElementChildVisual(HomeBlur, null);
            _homeBlurVisual.Dispose();
            _homeBlurVisual = null;
        }
        _homeBlurBrush?.Dispose();
        _homeBlurBrush = null;
        _homeBlurBase?.Dispose();
        _homeBlurBase = null;
    }
}
