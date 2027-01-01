using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

// 两个选择器都在 ScaledContent 的坐标系内，不能混用窗口的物理像素。
internal readonly record struct LauncherPickerDock(double Right, double Bottom, double? Top)
{
    internal void Arrange(FrameworkElement host, Border sheet, double preferredWidth, bool alignRight = false)
    {
        var parent = host.Parent as FrameworkElement;
        double height = host.ActualHeight > 0 ? host.ActualHeight : parent?.ActualHeight ?? 0;
        double width = host.ActualWidth > 0 ? host.ActualWidth : parent?.ActualWidth ?? 0;
        if (height <= 0) height = host.XamlRoot?.Size.Height ?? 0;
        if (width <= 0) width = host.XamlRoot?.Size.Width ?? 0;
        if (height <= 0) return;

        double bottom = Bottom > 0 ? Math.Min(Bottom, Math.Max(12, height - 188)) : Math.Clamp(height * .18, 12, 100);
        double top = 4;
        if (Top is { } y)
        {
            top = Math.Clamp(y, 4, Math.Max(4, height - 188));
            bottom = 4;
        }
        sheet.MaxHeight = Math.Max(180, height - bottom - top);
        if (sheet.Height > sheet.MaxHeight) sheet.Height = sheet.MaxHeight;
        double right = Math.Max(12, Right);
        if (width > 0)
        {
            // 先收窄存档列表以保留软盘的右边线；只有连槽号和日期都放不下时才向右挪。
            if (alignRight) right = Math.Min(right, Math.Max(12, width - 12 - 220));
            preferredWidth = Math.Min(preferredWidth, Math.Max(0, width - right - 12));
        }
        sheet.Width = preferredWidth;
        sheet.VerticalAlignment = Top.HasValue ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        sheet.Margin = new Thickness(0, top, right, bottom);
    }
}
