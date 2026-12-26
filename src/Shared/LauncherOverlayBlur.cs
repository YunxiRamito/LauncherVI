using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// Shared live blur behind an overlay's tint and content. Animate the tint's opacity,
/// not the effect strength, so text never passes through a nearly sharp blur.
/// </summary>
internal sealed class LauncherOverlayBlur(
    FrameworkElement host, UIElement tint, string diagnosticName, FrameworkElement? leftOccluder = null,
    float blurAmount = 42f, bool preserveBaseAlpha = false)
{
    private readonly float _blurAmount = blurAmount;
    private readonly bool _preserveBaseAlpha = preserveBaseAlpha;
    private CompositionEffectBrush? _brush;
    private CompositionColorBrush? _base;
    private CompositionBackdropBrush? _backdrop;
    private SpriteVisual? _visual;
    private InsetClip? _clip;
    private bool _unavailable;

    internal void Update(bool enabled, Color baseColor)
    {
        if (!enabled)
        {
            Release();
            return;
        }

        SetBaseColor(baseColor);
        if (_brush is not null || _unavailable || host.XamlRoot is null)
            return;
        try
        {
            // Isolate Win2D type resolution so missing native interop also falls
            // back to the overlay's existing tint instead of crashing during JIT.
            CreateCore(baseColor);
        }
        catch (Exception error)
        {
            _unavailable = true;
            Release();
            LauncherLog.Write("backdrop", $"{diagnosticName} blur unavailable: {error.GetType().Name}: {error.Message}");
        }
    }

    internal void SetBaseColor(Color color)
    {
        if (_base is null)
            return;
        try
        {
            _base.Color = _preserveBaseAlpha ? color : Color.FromArgb(255, color.R, color.G, color.B);
        }
        catch (Exception error) when (error is ObjectDisposedException or COMException or InvalidOperationException)
        {
            Release();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CreateCore(Color baseColor)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
        using var blur = new GaussianBlurEffect
        {
            BlurAmount = _blurAmount,
            BorderMode = EffectBorderMode.Hard,
            Source = new CompositionEffectSourceParameter("Backdrop"),
        };
        // Fill transparent backdrop pixels with baseColor. Overlays that opt into
        // preserveBaseAlpha use a translucent base so underlying WebView2 wallpapers
        // and system Mica remain visible through the frosted glass.
        using var result = new CompositeEffect
        {
            Sources = { new CompositionEffectSourceParameter("Base"), blur },
        };
        using var factory = compositor.CreateEffectFactory(result);
        _brush = factory.CreateBrush();
        _base = compositor.CreateColorBrush(_preserveBaseAlpha ? baseColor : Color.FromArgb(255, baseColor.R, baseColor.G, baseColor.B));
        _backdrop = compositor.CreateBackdropBrush();
        _brush.SetSourceParameter("Base", _base);
        _brush.SetSourceParameter("Backdrop", _backdrop);
        _visual = compositor.CreateSpriteVisual();
        _visual.RelativeSizeAdjustment = Vector2.One;
        _visual.Brush = _brush;

        var tintVisual = ElementCompositionPreview.GetElementVisual(tint);
        using var strength = compositor.CreateExpressionAnimation("Clamp(tint.Opacity * 6.0, 0.0, 1.0)");
        strength.SetReferenceParameter("tint", tintVisual);
        _visual.StartAnimation("Opacity", strength);

        // Settings keeps its existing left drawer reveal. Other overlays blur
        // the full background, including the area beneath their moving sheet.
        if (leftOccluder is not null)
        {
            _clip = compositor.CreateInsetClip();
            using var edge = compositor.CreateExpressionAnimation("nav.Size.X * tint.Opacity");
            edge.SetReferenceParameter("nav", ElementCompositionPreview.GetElementVisual(leftOccluder));
            edge.SetReferenceParameter("tint", tintVisual);
            _clip.StartAnimation("LeftInset", edge);
            _visual.Clip = _clip;
        }
        ElementCompositionPreview.SetElementChildVisual(host, _visual);
    }

    internal void Release()
    {
        var visual = _visual;
        var clip = _clip;
        var brush = _brush;
        var backdrop = _backdrop;
        var baseBrush = _base;
        _visual = null;
        _clip = null;
        _brush = null;
        _backdrop = null;
        _base = null;

        if (visual is not null)
        {
            try
            {
                visual.StopAnimation("Opacity");
                clip?.StopAnimation("LeftInset");
                visual.Clip = null;
                visual.Brush = null;
                ElementCompositionPreview.SetElementChildVisual(host, null);
            }
            catch (Exception error) when (error is ObjectDisposedException or COMException or InvalidOperationException)
            {
            }
            SafeDispose(visual);
        }
        SafeDispose(clip);
        SafeDispose(brush);
        SafeDispose(backdrop);
        SafeDispose(baseBrush);
    }

    private static void SafeDispose(IDisposable? disposable)
    {
        if (disposable is null)
            return;
        try { disposable.Dispose(); }
        catch (Exception error) when (error is ObjectDisposedException or COMException or InvalidOperationException)
        {
        }
    }
}
