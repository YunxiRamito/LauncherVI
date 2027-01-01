using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private readonly List<CompositionObject> _dialEffects = [];
    private SpriteVisual? _dialTop, _dialBottom;
    private bool _dialBlurUnavailable;

    // Two stationary, feathered strips cover just the outer items. Neither
    // navigation nor dragging changes the effect graph or captures the page.
    private void UpdateDialFeather()
    {
        if (!DialOpen || SuppressSettingsMotion || _hasWebWallpaper || _dialBlurUnavailable ||
            _dialRows.Count < 2 * _dial.Sides)
        {
            ReleaseDialFeather();
            return;
        }
        try
        {
            if (_dialTop == null) CreateDialFeather();
            float depth = (float)(_dial.Pitch * (_dial.Sides == 1 ? .88 : 1.16));
            _dialTop!.Size = _dialBottom!.Size = new((float)_dial.Width, depth);
            _dialBottom.Offset = new(0, (float)_dial.Height - depth, 0);
        }
        catch (Exception error)
        {
            _dialBlurUnavailable = true;
            ReleaseDialFeather();
            LauncherLog.Write("settings", $"Dial edge blur unavailable: {error.GetType().Name}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CreateDialFeather()
    {
        T Keep<T>(T value) where T : CompositionObject { _dialEffects.Add(value); return value; }
        var compositor = ElementCompositionPreview.GetElementVisual(CategoryDial).Compositor;
        using var blur = new GaussianBlurEffect
        {
            BlurAmount = 1.05f, BorderMode = EffectBorderMode.Hard,
            Source = new CompositionEffectSourceParameter("Backdrop")
        };
        using var factory = compositor.CreateEffectFactory(blur);
        var backdrop = Keep(compositor.CreateBackdropBrush());
        var brush = Keep(factory.CreateBrush());
        brush.SetSourceParameter("Backdrop", backdrop);
        var group = Keep(compositor.CreateContainerVisual());
        SpriteVisual Edge(bool top)
        {
            var fade = Keep(compositor.CreateLinearGradientBrush());
            fade.StartPoint = new(0, top ? 0 : 1);
            fade.EndPoint = new(0, top ? 1 : 0);
            fade.ColorStops.Add(Keep(compositor.CreateColorGradientStop(0, Color.FromArgb(218, 255, 255, 255))));
            fade.ColorStops.Add(Keep(compositor.CreateColorGradientStop(.5f, Color.FromArgb(105, 255, 255, 255))));
            fade.ColorStops.Add(Keep(compositor.CreateColorGradientStop(1, Color.FromArgb(0, 255, 255, 255))));
            var mask = Keep(compositor.CreateMaskBrush());
            mask.Source = brush;
            mask.Mask = fade;
            var edge = Keep(compositor.CreateSpriteVisual());
            edge.Brush = mask;
            group.Children.InsertAtTop(edge);
            return edge;
        }
        _dialTop = Edge(true);
        _dialBottom = Edge(false);
        ElementCompositionPreview.SetElementChildVisual(CategoryDial, group);
    }

    private void ReleaseDialFeather()
    {
        if (_dialEffects.Count == 0) return;
        _dialTop = _dialBottom = null;
        // The compositor can already be disconnected during window teardown.
        try { ElementCompositionPreview.SetElementChildVisual(CategoryDial, null); }
        catch (Exception error) when (error is COMException or InvalidOperationException) { }
        for (int i = _dialEffects.Count - 1; i >= 0; i--)
        {
            try { _dialEffects[i].Dispose(); }
            catch (Exception error) when (error is COMException or InvalidOperationException) { }
        }
        _dialEffects.Clear();
    }
}
