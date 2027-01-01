using System.Numerics;
using LauncherVI.Engine;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private XamlRoot? _saveBadgeRoot;
    private double _saveBadgeScale;
    private bool _saveBadgeQueued;
    private bool _saveBadgeCloseRegistered;
    private CompositionGeometricClip? _saveBadgeClip;
    private CompositionPathGeometry? _saveBadgeGeometry;
    private (string Text, Point Origin, double Scale)? _saveBadgeKey;

    private void SaveBadge_Loaded(object sender, RoutedEventArgs args)
    {
        if (_closed || _saveBadgeRoot is not null || SaveBadgeText.XamlRoot is not { } root) return;
        if (!_saveBadgeCloseRegistered)
        {
            _modules.Save.OnClose("save.badge", DetachSaveBadge);
            _saveBadgeCloseRegistered = true;
        }
        _saveBadgeRoot = root;
        _saveBadgeScale = root.RasterizationScale;
        root.Changed += SaveBadgeRoot_Changed;
        RefreshSaveBadgeMask();
    }

    private void SaveBadge_Unloaded(object sender, RoutedEventArgs args) => DetachSaveBadge();
    private void SaveBadge_SizeChanged(object sender, SizeChangedEventArgs args) => RefreshSaveBadgeMask();

    private void SaveBadgeRoot_Changed(XamlRoot root, XamlRootChangedEventArgs args)
    {
        if (_saveBadgeScale == root.RasterizationScale) return;
        _saveBadgeScale = root.RasterizationScale;
        RefreshSaveBadgeMask();
    }

    // 同宽编号切换不会触发 SizeChanged。合并本轮变更，等 XAML 排版完成再取基线。
    private void RefreshSaveBadgeMask()
    {
        if (_closed || _saveBadgeRoot is null || _saveBadgeQueued) return;
        _saveBadgeQueued = true;
        CompositionTarget.Rendering += RenderSaveBadgeMask;
    }

    private void RenderSaveBadgeMask(object? sender, object args)
    {
        CompositionTarget.Rendering -= RenderSaveBadgeMask;
        _saveBadgeQueued = false;
        var text = SaveBadgeText;
        if (_closed || !text.IsLoaded || text.ActualWidth <= 0 || text.ActualHeight <= 0) return;
        try
        {
            // 文字和软盘共用祖先的缩放；相对坐标和描边都是 DIP，不再乘屏幕缩放率。
            var origin = text.TransformToVisual(SaveBadgeDisk).TransformPoint(new Point(0, text.BaselineOffset));
            var key = (text.Text, origin, _saveBadgeScale);
            if (_saveBadgeKey is { } previous && previous.Equals(key)) return;
            var visual = ElementCompositionPreview.GetElementVisual(SaveBadgeDisk);
            using var mask = CreateSaveBadgeMask(origin);
            _saveBadgeGeometry ??= visual.Compositor.CreatePathGeometry();
            _saveBadgeGeometry.Path = new CompositionPath(mask);
            _saveBadgeClip ??= visual.Compositor.CreateGeometricClip(_saveBadgeGeometry);
            visual.Clip = _saveBadgeClip;
            SaveBadgeDiskScale.ScaleX = SaveBadgeDiskScale.ScaleY = 1;
            _saveBadgeKey = key;
        }
        catch (Exception ex)
        {
            // 图形设备不可用时让完整软盘缩到左上方，不覆盖文字，也不伪造底色。
            SaveBadgeDiskScale.ScaleX = SaveBadgeDiskScale.ScaleY = 0.65;
            ClearSaveBadgeClip();
            LauncherLog.Write("ui", $"存档角标裁剪不可用：{ex.GetType().Name}");
        }
    }

    private CanvasGeometry CreateSaveBadgeMask(Point origin)
    {
        const float gap = 1.5f;
        const float tolerance = 0.05f;
        var device = CanvasDevice.GetSharedDevice();
        var text = SaveBadgeText;
        using var format = new CanvasTextFormat
        {
            FontFamily = text.FontFamily.Source,
            FontSize = (float)text.FontSize,
            FontWeight = text.FontWeight,
            WordWrapping = CanvasWordWrapping.NoWrap
        };
        using var layout = new CanvasTextLayout(device, text.Text, format, (float)text.ActualWidth, (float)text.ActualHeight);
        var offset = Matrix3x2.CreateTranslation((float)origin.X, (float)origin.Y - layout.LineMetrics[0].Baseline);
        using var glyphs = CanvasGeometry.CreateText(layout);
        using var contours = glyphs.Simplify(CanvasGeometrySimplification.Lines, offset, tolerance);
        using var builder = new CanvasPathBuilder(device);
        builder.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
        contours.SendPathTo(new SaveBadgeContours(builder));
        using var solid = CanvasGeometry.CreatePath(builder);
        using var style = new CanvasStrokeStyle { LineJoin = CanvasLineJoin.Round };
        using var stroke = solid.Stroke(2 * gap, style, Matrix3x2.Identity, tolerance);
        using var clearance = solid.CombineWith(stroke, Matrix3x2.Identity, CanvasGeometryCombine.Union, tolerance);
        using var bounds = CanvasGeometry.CreateRectangle(device, 0, 0, (float)SaveBadgeDisk.ActualWidth, (float)SaveBadgeDisk.ActualHeight);
        return bounds.CombineWith(clearance, Matrix3x2.Identity, CanvasGeometryCombine.Exclude, tolerance);
    }

    // 仅对遮罩统一各闭合轮廓的绕向，使 A、0、8 等字孔也排除软盘线条，实际文字仍由 TextBlock 绘制。
    private sealed partial class SaveBadgeContours(CanvasPathBuilder builder) : ICanvasPathReceiver
    {
        private readonly List<Vector2> _points = [];

        public void BeginFigure(Vector2 startPoint, CanvasFigureFill fill)
        {
            _points.Clear();
            _points.Add(startPoint);
        }

        public void AddLine(Vector2 endPoint) => _points.Add(endPoint);

        public void EndFigure(CanvasFigureLoop loop)
        {
            if (_points.Count < 3) return;
            float area = 0;
            var last = _points[^1];
            foreach (var point in _points)
            {
                area += last.X * point.Y - last.Y * point.X;
                last = point;
            }
            if (area < 0) _points.Reverse();
            builder.BeginFigure(_points[0]);
            for (int i = 1; i < _points.Count; i++) builder.AddLine(_points[i]);
            builder.EndFigure(CanvasFigureLoop.Closed);
        }

        // Simplify(Lines) 已把所有曲线展开为折线；不继承字体的奇偶填充规则。
        public void SetFilledRegionDetermination(CanvasFilledRegionDetermination rule) { }
        public void SetSegmentOptions(CanvasFigureSegmentOptions options) { }
        public void AddArc(Vector2 end, float rx, float ry, float angle, CanvasSweepDirection sweep, CanvasArcSize size) => throw new NotSupportedException();
        public void AddCubicBezier(Vector2 first, Vector2 second, Vector2 end) => throw new NotSupportedException();
        public void AddQuadraticBezier(Vector2 control, Vector2 end) => throw new NotSupportedException();
    }

    private void DetachSaveBadge()
    {
        if (_saveBadgeRoot is not null) _saveBadgeRoot.Changed -= SaveBadgeRoot_Changed;
        _saveBadgeRoot = null;
        if (_saveBadgeQueued) CompositionTarget.Rendering -= RenderSaveBadgeMask;
        _saveBadgeQueued = false;
        ClearSaveBadgeClip();
    }

    private void ClearSaveBadgeClip()
    {
        _saveBadgeKey = null;
        using var geometry = _saveBadgeGeometry;
        using var clip = _saveBadgeClip;
        _saveBadgeGeometry = null;
        _saveBadgeClip = null;
        if (clip is null) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(SaveBadgeDisk);
            if (ReferenceEquals(visual.Clip, clip)) visual.Clip = null;
        }
        catch (Exception ex)
        {
            // 窗口关闭或设备丢失时宿主可能已销毁，仍需释放持有的裁剪对象。
            LauncherLog.Write("ui", $"存档角标已脱离视觉树：{ex.GetType().Name}");
        }
    }
}
