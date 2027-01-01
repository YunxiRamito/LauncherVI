using System.Runtime.InteropServices.WindowsRuntime;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;

namespace LauncherVI;

/// <summary>Per-plugin facade over the window's native dialog service (contract v10).</summary>
internal sealed class PluginDialogService : IPluginDialogService
{
    private readonly Func<IPluginHostBridge> _bridge;

    private readonly CancellationToken _lifetime;
    internal PluginDialogService(Func<IPluginHostBridge> bridge, CancellationToken lifetime) =>
        (_bridge, _lifetime) = (bridge, lifetime);

    // An async command can finish before its dialog. Leave time for the reply
    // before the worker drops the corresponding request at three minutes.
    private async Task<T> ShowAsync<T>(Func<CancellationToken, Task<T>> show)
    {
        if (!_lifetime.CanBeCanceled) return await show(default);
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        pending.CancelAfter(TimeSpan.FromSeconds(170));
        return await show(pending.Token);
    }

    public Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText,
        bool destructive = false) =>
        ShowAsync(token => _bridge().ConfirmPluginDialogAsync(
            title ?? string.Empty, message ?? string.Empty, confirmText ?? string.Empty,
            cancelText ?? string.Empty, destructive, token));

    public Task<string?> PickHotkeyAsync(string title, string currentKey, string? defaultKey = "F3",
        string? hint = null) =>
        ShowAsync(token => _bridge().PickPluginHotkeyAsync(
            title ?? string.Empty, currentKey ?? string.Empty, defaultKey, hint, token));

    public Task<IPluginQrDialog?> ShowQrDialogAsync(string title, string subtitle,
        string? initialStatus = null, CancellationToken cancellation = default) =>
        _bridge().ShowPluginQrDialogAsync(
            title ?? string.Empty,
            subtitle ?? string.Empty,
            initialStatus,
            cancellation);
}

/// <summary>
/// Builds and runs native WinUI 3 plugin dialogs (<see cref="IPluginDialogService"/>) using
/// <see cref="LauncherDialog.Create"/>, <see cref="LauncherCornerStyle.Sweep"/>, high-contrast
/// fallbacks, stable AutomationIds, and theme sounds.
/// </summary>
internal static class PluginDialogHost
{
    internal static Task<bool> ConfirmAsync(
        DispatcherQueue dispatcher,
        Func<XamlRoot?> getXamlRoot,
        Func<LauncherDialogTheme> getTheme,
        Action<ContentDialog> attachBackSound,
        Action<string> playSound,
        string language,
        string title,
        string message,
        string confirmText,
        string cancelText,
        bool destructive, CancellationToken cancellation)
    {
        return MarshalToUiAsync(dispatcher, async () =>
        {
            if (getXamlRoot() is not { } root)
                return false;

            var theme = getTheme();
            string effectiveConfirm = string.IsNullOrWhiteSpace(confirmText) ? Loc(language, "确认", "確認", "Confirm", "確認") : confirmText.Trim();
            string effectiveCancel = string.IsNullOrWhiteSpace(cancelText) ? Loc(language, "取消", "取消", "Cancel", "キャンセル") : cancelText.Trim();

            var body = LauncherDialog.Text(message, theme);
            body.IsTextSelectionEnabled = false;
            var dialog = LauncherDialog.Create(
                root,
                theme,
                string.IsNullOrWhiteSpace(title) ? effectiveConfirm : title.Trim(),
                LauncherDialog.Scroll(body, maxHeight: 280),
                primaryButtonText: effectiveConfirm,
                closeButtonText: effectiveCancel,
                defaultButton: destructive ? ContentDialogButton.Close : ContentDialogButton.Primary);

            AutomationProperties.SetAutomationId(dialog, "PluginDialog.Confirm");

            bool highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
            if (destructive && !highContrast)
            {
                var danger = Color.FromArgb(255, 0xD1, 0x34, 0x38);
                var dangerHover = Color.FromArgb(255, 0xE0, 0x43, 0x47);
                var dangerPressed = Color.FromArgb(255, 0xB8, 0x26, 0x2A);
                var onDanger = new SolidColorBrush(Colors.White);
                dialog.Resources["AccentButtonBackground"] = new SolidColorBrush(danger);
                dialog.Resources["AccentButtonBackgroundPointerOver"] = new SolidColorBrush(dangerHover);
                dialog.Resources["AccentButtonBackgroundPressed"] = new SolidColorBrush(dangerPressed);
                dialog.Resources["AccentButtonForeground"] = onDanger;
                dialog.Resources["AccentButtonForegroundPointerOver"] = onDanger;
                dialog.Resources["AccentButtonForegroundPressed"] = onDanger;
                dialog.Resources["AccentButtonBorderBrush"] = new SolidColorBrush(danger);
                dialog.Resources["AccentButtonBorderBrushPointerOver"] = new SolidColorBrush(dangerHover);
                dialog.Resources["AccentButtonBorderBrushPressed"] = new SolidColorBrush(dangerPressed);
                dialog.PrimaryButtonStyle = BuildDestructivePrimaryStyle(danger, dangerHover, dangerPressed);
            }

            attachBackSound(dialog);
            LauncherCornerStyle.Sweep(dialog, theme.Rounded);
            var result = await LauncherDialog.TryShowSerializedAsync(dialog, "plugins", cancellation: cancellation).ConfigureAwait(true);
            if (result == ContentDialogResult.Primary)
            {
                playSound("selected");
                return true;
            }
            return false;
        }, fallback: false);
    }

    internal static Task<string?> PickHotkeyAsync(
        DispatcherQueue dispatcher,
        Func<XamlRoot?> getXamlRoot,
        Func<LauncherDialogTheme> getTheme,
        Action<ContentDialog> attachBackSound,
        Action<string> playSound,
        string language,
        string title,
        string currentKey,
        string? defaultKey,
        string? hint, CancellationToken cancellation)
    {
        return MarshalToUiAsync<string?>(dispatcher, async () =>
        {
            if (getXamlRoot() is not { } root)
                return null;

            var theme = getTheme();
            bool highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
            string captured = string.IsNullOrWhiteSpace(currentKey)
                ? (string.IsNullOrWhiteSpace(defaultKey) ? "F3" : defaultKey.Trim())
                : currentKey.Trim();
            string? normalizedDefault = string.IsNullOrWhiteSpace(defaultKey) ? null : defaultKey.Trim();

            var panel = new StackPanel { Spacing = 12, MinWidth = 300 };

            string prompt = !string.IsNullOrWhiteSpace(hint)
                ? hint.Trim()
                : Loc(language,
                    "请直接按下你想绑定的按键，按 Esc 取消。",
                    "請直接按下你想綁定的按鍵，按 Esc 取消。",
                    "Press any supported key to bind it. Press Esc to cancel.",
                    "割り当てたいキーを押してください。Esc でキャンセルします。");
            var promptBlock = new TextBlock
            {
                Text = prompt,
                FontSize = 13,
                Foreground = new SolidColorBrush(theme.Muted),
                TextWrapping = TextWrapping.Wrap,
            };
            panel.Children.Add(promptBlock);

            var keyText = new TextBlock
            {
                Text = captured,
                FontSize = 24,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new FontFamily("Consolas, Segoe UI Variable Text, Segoe UI"),
                Foreground = new SolidColorBrush(highContrast ? theme.Text : theme.Accent),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(keyText, "PluginDialog.Hotkey.Preview");

            var keycap = new Border
            {
                Height = 62,
                MinWidth = 148,
                Padding = new Thickness(24, 10, 24, 10),
                HorizontalAlignment = HorizontalAlignment.Center,
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1.5),
                BorderBrush = new SolidColorBrush(highContrast ? theme.Line : theme.ControlAccent),
                Background = new SolidColorBrush(highContrast
                    ? theme.Surface
                    : LauncherPalette.Mix(theme.Surface, theme.ControlAccent, 0.08)),
                Child = keyText,
            };
            panel.Children.Add(keycap);

            var legend = new TextBlock
            {
                Text = Loc(language,
                    "支持 F1–F12 · A–Z · 0–9 · 小键盘 · 常用标点",
                    "支援 F1–F12 · A–Z · 0–9 · 數字鍵盤 · 常用標點",
                    "Supports F1–F12 · A–Z · 0–9 · NumPad · Punctuation",
                    "対応キー：F1–F12・A–Z・0–9・テンキー・記号"),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(theme.Muted),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            panel.Children.Add(legend);

            string effectiveTitle = string.IsNullOrWhiteSpace(title)
                ? Loc(language, "设置快捷键", "設定快捷鍵", "Set Hotkey", "ホットキー設定")
                : title.Trim();
            string saveText = Loc(language, "保存", "儲存", "Save", "保存");
            string cancelText = Loc(language, "取消", "取消", "Cancel", "キャンセル");
            string? resetText = normalizedDefault is not null
                ? Loc(language, $"恢复默认 ({normalizedDefault})", $"恢復預設 ({normalizedDefault})", $"Reset ({normalizedDefault})", $"既定 ({normalizedDefault})")
                : null;

            var dialog = LauncherDialog.Create(
                root,
                theme,
                effectiveTitle,
                panel,
                primaryButtonText: saveText,
                secondaryButtonText: resetText,
                closeButtonText: cancelText,
                defaultButton: ContentDialogButton.Primary);

            AutomationProperties.SetAutomationId(dialog, "PluginDialog.Hotkey");

            if (normalizedDefault is not null)
            {
                dialog.SecondaryButtonClick += (_, args) =>
                {
                    // Keep dialog open while resetting to the default key so the player sees the preview.
                    args.Cancel = true;
                    captured = normalizedDefault;
                    keyText.Text = captured;
                    playSound("toggle");
                };
            }

            // Capture key presses inside the dialog (Escape closes via default ContentDialog handler).
            dialog.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((_, args) =>
            {
                if (args.Key == VirtualKey.Escape)
                    return;
                if (args.Key is VirtualKey.Enter or VirtualKey.Space)
                    return;

                if (TryMapHotkey(args.Key, out string mapped))
                {
                    captured = mapped;
                    keyText.Text = captured;
                    playSound("toggle");
                    args.Handled = true;
                }
            }), handledEventsToo: true);

            attachBackSound(dialog);
            LauncherCornerStyle.Sweep(dialog, theme.Rounded);
            var result = await LauncherDialog.TryShowSerializedAsync(dialog, "plugins", cancellation: cancellation).ConfigureAwait(true);
            if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(captured))
            {
                playSound("selected");
                return captured;
            }
            return null;
        }, fallback: null);
    }

    internal static Task<IPluginQrDialog?> ShowQrDialogAsync(
        DispatcherQueue dispatcher,
        Func<XamlRoot?> getXamlRoot,
        Func<LauncherDialogTheme> getTheme,
        Action<ContentDialog> attachBackSound,
        string language,
        string title,
        string subtitle,
        string? initialStatus,
        CancellationToken cancellation)
    {
        return MarshalToUiAsync<IPluginQrDialog?>(dispatcher, () =>
        {
            if (cancellation.IsCancellationRequested || getXamlRoot() is not { } root)
                return Task.FromResult<IPluginQrDialog?>(null);

            var theme = getTheme();
            var panel = new StackPanel
            {
                Spacing = 12,
                MinWidth = 280,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            if (!string.IsNullOrWhiteSpace(subtitle))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = subtitle.Trim(),
                    FontSize = 12.5,
                    Foreground = new SolidColorBrush(theme.Muted),
                    TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                });
            }

            var progress = new ProgressBar
            {
                IsIndeterminate = true,
                Width = 132,
                Height = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var qrImage = new Image
            {
                Width = 202,
                Height = 202,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
            };
            AutomationProperties.SetAutomationId(qrImage, "PluginDialog.Qr.Image");
            var qrStage = new Grid();
            qrStage.Children.Add(progress);
            qrStage.Children.Add(qrImage);

            // Always render QR on a crisp white card so mobile cameras can scan it in both light and dark modes.
            var qrFrame = new Border
            {
                Width = 228,
                Height = 228,
                Padding = new Thickness(12),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Colors.White),
                BorderBrush = new SolidColorBrush(theme.Line),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = qrStage,
            };
            panel.Children.Add(qrFrame);

            var statusBlock = new TextBlock
            {
                Text = !string.IsNullOrWhiteSpace(initialStatus)
                    ? initialStatus.Trim()
                    : Loc(language, "正在加载二维码…", "正在載入二維碼…", "Loading QR code…", "QR コードを読み込み中…"),
                FontSize = 12.5,
                Foreground = new SolidColorBrush(theme.Muted),
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
            };
            AutomationProperties.SetAutomationId(statusBlock, "PluginDialog.Qr.Status");
            panel.Children.Add(statusBlock);

            string effectiveTitle = string.IsNullOrWhiteSpace(title)
                ? Loc(language, "扫码登录", "掃碼登入", "Scan QR Code", "QR コードログイン")
                : title.Trim();
            string cancelText = Loc(language, "取消", "取消", "Cancel", "キャンセル");

            var dialog = LauncherDialog.Create(
                root,
                theme,
                effectiveTitle,
                panel,
                closeButtonText: cancelText,
                defaultButton: ContentDialogButton.Close);

            AutomationProperties.SetAutomationId(dialog, "PluginDialog.Qr");
            attachBackSound(dialog);
            LauncherCornerStyle.Sweep(dialog, theme.Rounded);

            var handle = new PluginQrDialogHandle(dispatcher, dialog, qrImage, progress, statusBlock, theme, cancellation);
            handle.Start();
            return Task.FromResult<IPluginQrDialog?>(handle);
        }, fallback: null);
    }

    internal static bool TryMapHotkey(VirtualKey key, out string name)
    {
        if (key is >= VirtualKey.F1 and <= VirtualKey.F12)
        {
            name = $"F{(int)key - (int)VirtualKey.F1 + 1}";
            return true;
        }
        if (key is >= VirtualKey.A and <= VirtualKey.Z)
        {
            name = ((char)('A' + ((int)key - (int)VirtualKey.A))).ToString();
            return true;
        }
        if (key is >= VirtualKey.Number0 and <= VirtualKey.Number9)
        {
            name = ((char)('0' + ((int)key - (int)VirtualKey.Number0))).ToString();
            return true;
        }
        if (key is >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9)
        {
            name = $"NumPad{(int)key - (int)VirtualKey.NumberPad0}";
            return true;
        }

        name = (int)key switch
        {
            (int)VirtualKey.Insert => "Insert",
            (int)VirtualKey.Delete => "Delete",
            (int)VirtualKey.Home => "Home",
            (int)VirtualKey.End => "End",
            (int)VirtualKey.PageUp => "PageUp",
            (int)VirtualKey.PageDown => "PageDown",
            (int)VirtualKey.Pause => "Pause",
            (int)VirtualKey.Scroll => "ScrollLock",
            (int)VirtualKey.Multiply => "NumPad*",
            (int)VirtualKey.Add => "NumPad+",
            (int)VirtualKey.Subtract => "NumPad-",
            (int)VirtualKey.Decimal => "NumPad.",
            (int)VirtualKey.Divide => "NumPad/",
            0xBA => ";",  // VK_OEM_1
            0xBB => "=",  // VK_OEM_PLUS
            0xBC => ",",  // VK_OEM_COMMA
            0xBD => "-",  // VK_OEM_MINUS
            0xBE => ".",  // VK_OEM_PERIOD
            0xBF => "/",  // VK_OEM_2
            0xC0 => "`",  // VK_OEM_3
            0xDB => "[",  // VK_OEM_4
            0xDC => "\\", // VK_OEM_5
            0xDD => "]",  // VK_OEM_6
            0xDE => "'",  // VK_OEM_7
            _ => string.Empty,
        };
        return name.Length > 0;
    }

    private static Style BuildDestructivePrimaryStyle(Color normal, Color hover, Color pressed)
    {
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(normal)));
        style.Setters.Add(new Setter(Control.ForegroundProperty, new SolidColorBrush(Colors.White)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(normal)));
        _ = hover;
        _ = pressed;
        return style;
    }

    private static Task<T> MarshalToUiAsync<T>(DispatcherQueue dispatcher, Func<Task<T>> action, T fallback)
    {
        if (dispatcher.HasThreadAccess)
            return RunGuardedAsync(action, fallback);

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(async () =>
        {
            try
            {
                tcs.TrySetResult(await RunGuardedAsync(action, fallback).ConfigureAwait(true));
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"插件弹窗执行失败：{error.Message}");
                tcs.TrySetResult(fallback);
            }
        }))
        {
            return Task.FromResult(fallback);
        }
        return tcs.Task;
    }

    private static async Task<T> RunGuardedAsync<T>(Func<Task<T>> action, T fallback)
    {
        try
        {
            return await action().ConfigureAwait(true);
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"插件弹窗展示异常：{error.Message}");
            return fallback;
        }
    }

    private static string Loc(string language, string zhCn, string zhHant, string en, string ja)
    {
        string value = (language ?? string.Empty).Trim().ToLowerInvariant();
        if (value.StartsWith("zh-hant") || value.StartsWith("zh-tw") || value.StartsWith("zh-hk"))
            return zhHant;
        if (value.StartsWith("en"))
            return en;
        if (value.StartsWith("ja"))
            return ja;
        return zhCn;
    }

    private sealed class PluginQrDialogHandle : IPluginQrDialog
    {
        private readonly DispatcherQueue _dispatcher;
        private readonly ContentDialog _dialog;
        private readonly Image _image;
        private readonly ProgressBar _progress;
        private readonly TextBlock _status;
        private readonly LauncherDialogTheme _theme;
        private readonly CancellationTokenSource _cts;
        private readonly CancellationTokenRegistration _externalReg;
        private Task? _showTask;
        private int _closedFlag;

        internal PluginQrDialogHandle(
            DispatcherQueue dispatcher,
            ContentDialog dialog,
            Image image,
            ProgressBar progress,
            TextBlock status,
            LauncherDialogTheme theme,
            CancellationToken externalCancellation)
        {
            _dispatcher = dispatcher;
            _dialog = dialog;
            _image = image;
            _progress = progress;
            _status = status;
            _theme = theme;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(externalCancellation);
            _externalReg = externalCancellation.Register(Close);
            _dialog.Opened += OnDialogOpened;
            _dialog.Closed += OnDialogClosed;
        }

        public CancellationToken Cancelled => _cts.Token;

        internal void Start()
        {
            _showTask = ShowAndTrackAsync();
        }

        private async Task ShowAndTrackAsync()
        {
            try
            {
                if (Volatile.Read(ref _closedFlag) != 0)
                    return;
                await LauncherDialog.ShowSerializedAsync(_dialog, "plugins").ConfigureAwait(true);
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"QR 弹窗失败：{error.Message}");
            }
            finally
            {
                _dialog.Opened -= OnDialogOpened;
                _dialog.Closed -= OnDialogClosed;
                SignalClosed();
            }
        }

        // Cancellation can arrive while another dialog owns the serialized dialog gate.
        private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
        {
            if (Volatile.Read(ref _closedFlag) != 0)
                sender.Hide();
            else if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            {
                LauncherButtonMotion.AttachFade(_image);
                LauncherButtonMotion.AttachFade(_progress);
            }
        }

        private void OnDialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args) => SignalClosed();

        private void SignalClosed()
        {
            if (Interlocked.Exchange(ref _closedFlag, 1) == 0)
            {
                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        public void SetQrImage(byte[] pngBytes)
        {
            if (pngBytes is null || pngBytes.Length is 0 or > 4194304 || Volatile.Read(ref _closedFlag) != 0)
                return;
            byte[] copy = (byte[])pngBytes.Clone();

            RunOnUi(async () =>
            {
                if (Volatile.Read(ref _closedFlag) != 0)
                    return;
                try
                {
                    using var stream = new InMemoryRandomAccessStream();
                    using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                    {
                        writer.WriteBytes(copy);
                        await writer.StoreAsync();
                        writer.DetachStream();
                    }
                    stream.Seek(0);
                    var bitmap = new BitmapImage { DecodePixelWidth = 404, DecodePixelHeight = 404 };
                    await bitmap.SetSourceAsync(stream);
                    if (Volatile.Read(ref _closedFlag) != 0)
                        return;
                    _image.Width = _image.Height = 202;
                    _image.Source = bitmap;
                    _image.Visibility = Visibility.Visible;
                    _progress.IsIndeterminate = false;
                    _progress.Visibility = Visibility.Collapsed;
                }
                catch (Exception error)
                {
                    LauncherLog.Write("plugins", $"渲染 QR 图片失败：{error.Message}");
                }
            });
        }

        public void SetQrText(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload) || Volatile.Read(ref _closedFlag) != 0)
                return;

            var encoded = PluginQrEncoder.TryEncode(payload);
            if (encoded is not { } matrix)
            {
                LauncherLog.Write("plugins", $"QR 内容过长或无效（长度 {payload.Length}）");
                return;
            }

            DisplayMatrix(matrix, quietModules: 4);
        }

        public bool SetQrRows(IReadOnlyList<string> qrRows) =>
            Volatile.Read(ref _closedFlag) == 0 &&
            PluginQrEncoder.ParseRows(qrRows) is { } matrix &&
            DisplayMatrix(matrix, quietModules: 0);

        private bool DisplayMatrix(PluginQrEncoder.QrMatrix matrix, int quietModules)
        {
            return RunOnUi(() =>
            {
                if (Volatile.Read(ref _closedFlag) != 0)
                    return Task.CompletedTask;
                try
                {
                    int totalModules = matrix.Size + quietModules * 2;
                    // Match physical pixels to modules to avoid filtering away narrow lines.
                    double dpi = _dialog.XamlRoot?.RasterizationScale ?? 1;
                    int scale = Math.Max(1, (int)Math.Floor(202 * dpi / totalModules));
                    int pixels = totalModules * scale;

                    var wb = new WriteableBitmap(pixels, pixels);
                    byte[] bgra = new byte[pixels * pixels * 4];
                    // Fill pure white (#FFFFFFFF) background including quiet zone.
                    Array.Fill(bgra, (byte)0xFF);

                    for (int r = 0; r < matrix.Size; r++)
                    {
                        for (int c = 0; c < matrix.Size; c++)
                        {
                            if (!matrix.Modules[r, c])
                                continue;
                            int y0 = (r + quietModules) * scale;
                            int x0 = (c + quietModules) * scale;
                            for (int dy = 0; dy < scale; dy++)
                            {
                                int rowOffset = (y0 + dy) * pixels;
                                for (int dx = 0; dx < scale; dx++)
                                {
                                    int idx = (rowOffset + x0 + dx) * 4;
                                    bgra[idx] = 0x11;     // B
                                    bgra[idx + 1] = 0x11; // G
                                    bgra[idx + 2] = 0x11; // R
                                    bgra[idx + 3] = 0xFF; // A
                                }
                            }
                        }
                    }

                    using (var pixelStream = wb.PixelBuffer.AsStream())
                        pixelStream.Write(bgra, 0, bgra.Length);
                    wb.Invalidate();

                    _image.Width = _image.Height = pixels / dpi;
                    _image.Source = wb;
                    _image.Visibility = Visibility.Visible;
                    _progress.IsIndeterminate = false;
                    _progress.Visibility = Visibility.Collapsed;
                }
                catch (Exception error)
                {
                    LauncherLog.Write("plugins", $"生成 QR 位图失败：{error.Message}");
                }
                return Task.CompletedTask;
            });
        }

        public void SetStatus(string status, bool isError = false)
        {
            if (Volatile.Read(ref _closedFlag) != 0)
                return;
            string text = status ?? string.Empty;
            RunOnUi(() =>
            {
                if (Volatile.Read(ref _closedFlag) != 0)
                    return Task.CompletedTask;
                _status.Text = text;
                bool hc = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
                _status.Foreground = isError && !hc
                    ? new SolidColorBrush(Color.FromArgb(255, 0xE0, 0x48, 0x48))
                    : new SolidColorBrush(isError ? _theme.Accent : _theme.Muted);
                return Task.CompletedTask;
            });
        }

        public void Close()
        {
            SignalClosed();
            RunOnUi(() =>
            {
                try { _dialog.Hide(); }
                catch (Exception) { }
                return Task.CompletedTask;
            });
        }

        public async ValueTask DisposeAsync()
        {
            Close();
            if (_showTask is { } task)
            {
                try { await Task.WhenAny(task, Task.Delay(250)).ConfigureAwait(false); }
                catch { }
            }
            _externalReg.Dispose();
            _cts.Dispose();
        }

        private bool RunOnUi(Func<Task> action)
        {
            if (_dispatcher.HasThreadAccess)
            {
                _ = action();
                return true;
            }
            return _dispatcher.TryEnqueue(() => _ = action());
        }
    }
}
