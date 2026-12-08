using System;

namespace LauncherVI;

internal readonly record struct LauncherWindowRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

internal enum LauncherSizingEdge
{
    Left = 1, Right, Top, TopLeft, TopRight, Bottom, BottomLeft, BottomRight
}

internal static class LauncherWindowGeometry
{
    internal const int MinimumWidth = 1280;
    private const int RatioWidth = 16;

    /// <summary>
    /// 认得的常见屏幕比例（宽 : 高）。只收「能整块买到」的比例。
    /// <para>
    /// 旧实现只认 16:9 和 16:10，而且判据是像素精确（误差不超过 1 个像素）。
    /// 带鱼屏的标称 21:9 实际面板是 64:27（2560×1080、5120×2160）或 43:18
    /// （3440×1440），离精确的 21:9 差 2%~3%，于是被判定为不兼容 —— 一旦不兼容，
    /// OnMaximizeAllowedChanged 就走兜底标题栏分支：最大化被关掉、系统标题栏被移除，
    /// 而那条分支的拖动是靠顶层 HWND 拦 WM_NCHITTEST 返回 HTCAPTION，
    /// 在 WinUI 3 里真实鼠标输入落在 DesktopChildSiteBridge 子窗口上，根本到不了回调，
    /// 结果窗口既拖不动也最大不了（21:9 / 3:2 用户都会踩到）。
    /// </para>
    /// </summary>
    private static readonly (int Width, int Height)[] CompatibleRatios =
    {
        (5, 4),    // 1280×1024
        (4, 3),    // 1024×768、1600×1200
        (3, 2),    // Surface 3:2：2160×1440、2256×1504、2496×1664
        (16, 10),  // 1920×1200、2560×1600、2880×1800、3840×2400
        (16, 9),   // 1366×768、1920×1080、2560×1440、3840×2160
        (21, 9),   // 带鱼屏：2560×1080、3440×1440、3840×1600、5120×2160
        (32, 9),   // 超宽：3840×1080、5120×1440
    };

    /// <summary>
    /// 比例容差（相对值）。5% 刚好收下 64:27 / 43:18 这些「标称 21:9」的面板，
    /// 又不会把 2:1（如 2560×1280）或 1.7 这类非标比例算成常见比例 ——
    /// 那些仍然落进兜底分支，和改动前一样。
    /// </summary>
    private const double RatioTolerance = 0.05;

    internal static int MinimumHeight(int ratioHeight) => HeightForWidth(MinimumWidth, ratioHeight);

    internal static bool IsCompatibleMonitor(int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return false;

        double actual = (double)pixelWidth / pixelHeight;
        foreach (var (width, height) in CompatibleRatios)
        {
            double ratio = (double)width / height;
            if (Math.Abs(actual - ratio) <= ratio * RatioTolerance)
                return true;
        }

        return false;
    }

    internal static LauncherWindowRect ConstrainDrag(LauncherWindowRect proposed, LauncherWindowRect anchor,
        LauncherSizingEdge edge, int ratioHeight)
    {
        bool horizontalOnly = edge is LauncherSizingEdge.Left or LauncherSizingEdge.Right;
        bool verticalOnly = edge is LauncherSizingEdge.Top or LauncherSizingEdge.Bottom;
        int width = Math.Max(0, proposed.Width);
        int height = Math.Max(0, proposed.Height);

        if (verticalOnly)
        {
            height = Math.Max(height, MinimumHeight(ratioHeight));
            width = RoundDivide((long)height * RatioWidth, ratioHeight);
        }
        else
        {
            // Project the pointer's two axes onto the ratio line for corner drags.
            if (!horizontalOnly)
                width = RoundDivide(RatioWidth * ((long)width * RatioWidth + (long)height * ratioHeight),
                    RatioWidth * RatioWidth + ratioHeight * ratioHeight);

            width = Math.Max(width, MinimumWidth);
            height = HeightForWidth(width, ratioHeight);
        }

        // Single-edge drags keep the other axis centered on the original rectangle.
        int left = verticalOnly ? anchor.Left + (anchor.Width - width) / 2
            : edge is LauncherSizingEdge.Left or LauncherSizingEdge.TopLeft or LauncherSizingEdge.BottomLeft
                ? proposed.Right - width : proposed.Left;
        int top = horizontalOnly ? anchor.Top + (anchor.Height - height) / 2
            : edge is LauncherSizingEdge.Top or LauncherSizingEdge.TopLeft or LauncherSizingEdge.TopRight
                ? proposed.Bottom - height : proposed.Top;

        return new(left, top, left + width, top + height);
    }

    internal static LauncherWindowRect FitWidth(LauncherWindowRect current, LauncherWindowRect? workArea,
        int desiredWidth, int ratioHeight)
    {
        int width = Math.Max(desiredWidth, MinimumWidth);
        int left = current.Left;
        int top = current.Top;

        if (workArea is { Width: > 0, Height: > 0 } work)
        {
            // Largest width whose rounded height fits. The physical minimum takes precedence.
            int widthFromHeight = (int)(((long)work.Height * RatioWidth + RatioWidth / 2 - 1) / ratioHeight);
            width = Math.Max(MinimumWidth, Math.Min(width, Math.Min(work.Width, widthFromHeight)));
            left = Math.Clamp(left, work.Left, Math.Max(work.Left, work.Right - width));
            top = Math.Clamp(top, work.Top, Math.Max(work.Top, work.Bottom - HeightForWidth(width, ratioHeight)));
        }

        return new(left, top, left + width, top + HeightForWidth(width, ratioHeight));
    }

    private static int HeightForWidth(int width, int ratioHeight) => RoundDivide((long)width * ratioHeight, RatioWidth);

    private static int RoundDivide(long numerator, int denominator) => (int)((numerator + denominator / 2) / denominator);
}
