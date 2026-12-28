using System.Globalization;
using System.Net.Http;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    // Stay inside the native details dialog. Only validated static images are requested,
    // and closing it cancels both outstanding downloads and work waiting for a preview slot.
    private async Task<ContentDialogResult?> ShowThemeGalleryAsync(
        ContentDialog dialog, StackPanel body, WorkshopItem item, Func<bool> current)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        var token = lifetime.Token;
        if (dialog.XamlRoot is not { } root || !current()) return null;
        var descriptions = body.Children.ToArray();
        var images = item.PreviewImages.Take(LauncherThemeCatalog.MaxScreenshots).ToArray();
        var thumbnails = new Button[images.Length];
        var loaded = new WriteableBitmap?[images.Length];
        var finished = new bool[images.Length];
        int selected = 0;
        bool expanded = false;

        var main = new Button
        {
            MinWidth = 0, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(main, "WorkshopThemeScreenshot");
        var caption = new TextBlock
        {
            FontSize = 12, Foreground = _mutedBrush, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
        };
        AutomationProperties.SetLiveSetting(caption, AutomationLiveSetting.Polite);
        var strip = new Grid { ColumnSpacing = 5, Visibility = images.Length > 1 ? Visibility.Visible : Visibility.Collapsed };
        var gallery = new StackPanel { Spacing = 5, Children = { main, strip, caption } };
        body.Children.Insert(0, gallery);
        dialog.Resources["ContentDialogMaxWidth"] = 1024d;
        if (_animateDetails) LauncherButtonMotion.AttachFade(gallery);

        string Position(int index) => string.Format(CultureInfo.CurrentCulture,
            T("workshopThemeScreenshot", "截图 {0} / {1}"), index + 1, images.Length);
        string unavailable = T("workshopThemeScreenshotUnavailable", "截图暂时无法显示");

        void Resize(XamlRoot sender, XamlRootChangedEventArgs? _)
        {
            body.Width = Math.Clamp(sender.Size.Width - 112, 180, expanded ? 940 : 520);
            // The native dialog can scroll. In a short window, zoom still needs to
            // enlarge the image beyond the compact preview's height.
            main.Height = expanded
                ? Math.Clamp(body.Width * 9 / 16, 128, 530)
                : Math.Clamp(Math.Min(body.Width * 9 / 16, sender.Size.Height - 278), 128, 214);
        }

        void DisplayImage()
        {
            string label = expanded ? T("workshopThemeShrink", "返回详情") : T("workshopThemeEnlarge", "查看大图");
            string position = Position(selected);
            if (loaded[selected] is { } bitmap)
            {
                var image = new Image { Source = bitmap, Stretch = Stretch.Uniform };
                if (_animateDetails) LauncherButtonMotion.AttachFade(image);
                main.Content = image;
            }
            else
            {
                main.Content = finished[selected] ? new TextBlock
                {
                    Text = unavailable, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center, Foreground = _mutedBrush,
                } : new ProgressRing
                {
                    IsActive = true, Width = 24, Height = 24, Foreground = _accentBrush,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                };
            }
            bool failed = finished[selected] && loaded[selected] is null;
            caption.Text = failed ? position : position + "  " + label;
            ToolTipService.SetToolTip(main, label);
            AutomationProperties.SetName(main, $"{item.LocalizedTitle(_language)} {position} {(failed ? unavailable : label)}");
        }

        void Show(int index, bool enlarge)
        {
            selected = (index + images.Length) % images.Length;
            expanded = enlarge;
            Resize(root, null);
            foreach (var element in descriptions) element.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
            for (int n = 0; n < thumbnails.Length; n++)
            {
                thumbnails[n].BorderBrush = n == selected ? _accentBrush : _lineBrush;
                AutomationProperties.SetItemStatus(thumbnails[n], n == selected ? T("shellActive", "已选中") : "");
            }
            DisplayImage();
        }

        for (int n = 0; n < images.Length; n++)
        {
            int index = n;
            strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var thumb = thumbnails[n] = new Button
            {
                MinWidth = 0, Height = 48, Padding = new Thickness(2), BorderThickness = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch, Content = (n + 1).ToString(CultureInfo.CurrentCulture),
            };
            AutomationProperties.SetAutomationId(thumb, $"WorkshopThemeThumbnail_{n + 1}");
            AutomationProperties.SetName(thumb, Position(n));
            ToolTipService.SetToolTip(thumb, Position(n));
            thumb.Click += (_, _) => Show(index, true);
            Grid.SetColumn(thumb, n);
            strip.Children.Add(thumb);
        }
        main.Click += (_, _) => Show(selected, !expanded);
        dialog.PreviewKeyDown += (_, args) =>
        {
            if (args.Handled) return;
            if (args.Key == VirtualKey.Escape && expanded)
            {
                args.Handled = true;
                Show(selected, false);
                main.Focus(FocusState.Keyboard);
            }
            else if (images.Length > 1 && (args.Key is VirtualKey.Left or VirtualKey.Right))
            {
                args.Handled = true;
                Show(selected + (args.Key == VirtualKey.Right ? 1 : -1), expanded);
                thumbnails[selected].Focus(FocusState.Keyboard);
            }
        };

        async Task LoadAsync(int index)
        {
            try
            {
                var image = await PreviewBitmapAsync(item with { PreviewImage = images[index] }, token);
                if (token.IsCancellationRequested) return;
                loaded[index] = image;
                if (image is not null)
                {
                    var thumb = new Image { Source = image, Stretch = Stretch.UniformToFill };
                    if (_animateDetails) LauncherButtonMotion.AttachFade(thumb);
                    thumbnails[index].Content = thumb;
                }
            }
            catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException or
                ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException or NotSupportedException)
            {
                // A failed optional screenshot must not prevent access to the rest of the gallery.
            }
            if (token.IsCancellationRequested) return;
            finished[index] = true;
            if (loaded[index] is null) AutomationProperties.SetHelpText(thumbnails[index], unavailable);
            if (index == selected) DisplayImage();
        }

        Show(0, false);
        LauncherCornerStyle.Sweep(gallery, _rounded);
        dialog.Opened += (_, _) =>
        {
            root.Changed += Resize;
            for (int index = 0; index < images.Length; index++) _ = LoadAsync(index);
        };
        try { return await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", current); }
        finally
        {
            lifetime.Cancel();
            root.Changed -= Resize;
        }
    }
}
