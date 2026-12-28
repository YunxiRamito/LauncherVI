using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using VirtualKey = Windows.System.VirtualKey;
using Windows.UI;

namespace LauncherVI;

// The editor lives inside the background dialog and shares its scroll viewer.
// Opening a draft does not write settings or change the existing palette.
internal static class LauncherAccentPicker
{
    internal static Action Attach(Button entry, Button sample, Grid editor, Func<Color> read,
        Action<Color> apply, Func<string, string> text, Func<bool> rounded)
    {
        DesktopSample? sampling = null;
        ColorPicker? picker = null;

        void CancelSample()
        {
            sampling?.Cancel();
            sampling = null;
        }

        void Close()
        {
            CancelSample();
            if (picker is null) return;
            picker = null;
            editor.Visibility = Visibility.Collapsed;
            editor.Children.Clear();
        }

        void EndEdit()
        {
            Close();
            if (entry.IsLoaded && entry.Focus(FocusState.Programmatic)) entry.StartBringIntoView();
        }

        void ShowEditor(Color initial)
        {
            if (picker is not null)
            {
                picker.Color = Opaque(initial);
                return;
            }
            var spectrum = new ColorPicker
            {
                IsAlphaEnabled = false, IsHexInputVisible = true, IsMoreButtonVisible = false,
                IsColorChannelTextInputVisible = false, MinWidth = 0, MaxWidth = 336,
                HorizontalAlignment = HorizontalAlignment.Stretch, Color = Opaque(initial)
            };
            AutomationProperties.SetName(spectrum, text("accentPickerPalette"));
            AutomationProperties.SetAutomationId(spectrum, "LauncherAccentPalette");

            Button Command(string key)
            {
                var caption = text(key);
                var button = new Button
                {
                    Content = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
                    MinWidth = 0, MinHeight = 32, HorizontalAlignment = HorizontalAlignment.Stretch
                };
                LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(4), rounded());
                AutomationProperties.SetName(button, caption);
                AutomationProperties.SetAutomationId(button, "LauncherAccent_" + key);
                return button;
            }

            var confirm = Command("confirm");
            var cancel = Command("cancel");
            if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var style) && style is Style accent)
                confirm.Style = accent;
            var actions = new Grid { ColumnSpacing = 8 };
            actions.ColumnDefinitions.Add(new ColumnDefinition());
            actions.ColumnDefinitions.Add(new ColumnDefinition());
            actions.Children.Add(confirm);
            Grid.SetColumn(cancel, 1);
            actions.Children.Add(cancel);
            confirm.Click += (_, _) =>
            {
                if (sampling is not null || picker != spectrum || !entry.IsLoaded || !entry.IsEnabled) return;
                var selected = Opaque(spectrum.Color);
                EndEdit();
                apply(selected);
            };
            cancel.Click += (_, _) => EndEdit();

            picker = spectrum;
            // The stock vertical template needs at least 312 DIPs for the spectrum and preview.
            editor.Children.Add(new StackPanel { MaxWidth = spectrum.MaxWidth, Spacing = 8, Children = { spectrum, actions } });
            editor.Visibility = Visibility.Visible;
            editor.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (picker != spectrum || !spectrum.IsLoaded) return;
                if (entry.FocusState == FocusState.Keyboard || sample.FocusState == FocusState.Keyboard)
                    spectrum.Focus(FocusState.Keyboard);
                spectrum.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0 });
            });
        }

        entry.Click += (_, _) =>
        {
            if (picker is null) ShowEditor(read());
            else Close();
        };
        var status = (TextBlock)sample.Content;
        AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        void ShowStatus(string key)
        {
            status.Text = text(key);
            AutomationProperties.SetName(sample, status.Text);
        }
        sample.Click += (_, _) =>
        {
            if (sampling is not null) return;
            sample.Focus(FocusState.Programmatic);
            sampling = new DesktopSample(sample.DispatcherQueue, (color, failed) =>
            {
                sampling = null;
                ShowStatus(failed ? "accentPickerFailed" : "accentPickerSample");
                if (color is { } picked && sample.IsLoaded && sample.IsEnabled) ShowEditor(picked);
            });
            ShowStatus("accentPickerSampling");
            sampling.Start();
        };
        sample.LostFocus += (_, _) => CancelSample();
        sample.PreviewKeyDown += (_, args) =>
        {
            if (sampling is null) return;
            if (args.Key == VirtualKey.Tab) { CancelSample(); return; }
            if (args.Key is not (VirtualKey.Escape or VirtualKey.Enter or VirtualKey.Space)) return;
            args.Handled = true;
            if (args.Key == VirtualKey.Escape) CancelSample();
            else if (!args.KeyStatus.WasKeyDown) sampling.Pick();
        };
        editor.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Escape || picker is null) return;
            args.Handled = true;
            EndEdit();
        };
        entry.Unloaded += (_, _) => Close();
        LauncherButtonMotion.AttachFade(editor);
        return Close;
    }

    private static Color Opaque(Color color) => Color.FromArgb(255, color.R, color.G, color.B);

    // SetCapture alone lets a click activate another process. A temporary non-activating
    // owned window receives only the selection gesture. No hooks or screen images.
    private sealed class DesktopSample(DispatcherQueue queue, Action<Color?, bool> completed)
    {
        private const uint WsPopup = 0x80000000, SsNotify = 0x100, SsBlackRect = 4;
        private const uint Layered = 0x80000, ToolWindow = 0x80, NoActivate = 0x08000000, Topmost = 8;
        private const uint WmSetCursor = 0x20, WmMouseActivate = 0x21, WmNcDestroy = 0x82,
            WmLeftDown = 0x201, WmLeftUp = 0x202, WmRightDown = 0x204, WmRightUp = 0x205, WmCancelMode = 0x1F;
        private static readonly SubclassProc Callback = OnMessage;
        private static DesktopSample? _current;
        private readonly DispatcherQueueTimer _timer = queue.CreateTimer();
        private nint _owner, _surface;
        private long _deadline;
        private bool _ended;

        internal void Start()
        {
            _owner = GetActiveWindow();
            if (_current is not null || _owner == 0 || GetForegroundWindow() != _owner)
            {
                Finish(null, true);
                return;
            }
            _current = this;
            _surface = CreateWindowExW(Layered | ToolWindow | NoActivate | Topmost, "STATIC", null,
                WsPopup | SsNotify | SsBlackRect, GetSystemMetrics(76), GetSystemMetrics(77),
                GetSystemMetrics(78), GetSystemMetrics(79), _owner, 0, 0, 0);
            // Alpha zero passes clicks through. Remove this 1/255 veil before reading the pixel.
            if (_surface == 0 || !SetLayeredWindowAttributes(_surface, 0, 1, 2) ||
                !SetWindowSubclass(_surface, Callback, 1, 0))
            {
                Finish(null, true);
                return;
            }
            _deadline = Environment.TickCount64 + 20_000;
            _timer.Interval = TimeSpan.FromMilliseconds(100);
            _timer.Tick += CheckOwner;
            _timer.Start();
            ShowWindow(_surface, 4); // SW_SHOWNOACTIVATE
        }

        private void CheckOwner(DispatcherQueueTimer timer, object args)
        {
            if (GetForegroundWindow() != _owner || Environment.TickCount64 >= _deadline) Cancel();
        }

        private static nint OnMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
        {
            if (_current is { } session && hwnd == session._surface)
            {
                switch (message)
                {
                    case WmMouseActivate: return 3; // MA_NOACTIVATE
                    case WmSetCursor: SetCursor(LoadCursorW(0, 32515)); return 1; // IDC_CROSS
                    case WmLeftDown:
                    case WmRightDown: return 0; // Do not send STATIC notifications to the owner.
                    case WmLeftUp: session.Pick(); return 0;
                    case WmRightUp:
                    case WmCancelMode: session.Cancel(); return 0;
                    case WmNcDestroy:
                        session._surface = 0;
                        session.Cancel();
                        break;
                }
            }
            return DefSubclassProc(hwnd, message, wParam, lParam);
        }

        internal void Cancel() => Finish(null, false);

        internal void Pick()
        {
            if (GetForegroundWindow() != _owner || Environment.TickCount64 >= _deadline) { Cancel(); return; }
            if (GetCursorPos(out var point)) Finish(point, false);
            else Finish(null, true);
        }

        private void Finish(Point? point, bool failed)
        {
            if (_ended) return;
            _ended = true;
            _timer.Stop();
            _timer.Tick -= CheckOwner;
            if (_current == this) _current = null;
            if (_surface != 0)
            {
                // Stop intercepting input even when destroying the window fails.
                ShowWindow(_surface, 0); // SW_HIDE
                RemoveWindowSubclass(_surface, Callback, 1);
                if (!DestroyWindow(_surface))
                {
                    point = null;
                    failed = true;
                }
                _surface = 0;
            }
            Color? color = null;
            if (point is { } p)
            {
                if (DwmFlush() >= 0 && GetForegroundWindow() == _owner)
                {
                    nint dc = GetDC(0);
                    if (dc != 0)
                    {
                        try
                        {
                            uint rgb = GetPixel(dc, p.X, p.Y);
                            if (rgb != uint.MaxValue)
                                color = Color.FromArgb(255, (byte)rgb, (byte)(rgb >> 8), (byte)(rgb >> 16));
                        }
                        finally { ReleaseDC(0, dc); }
                    }
                }
                failed = color is null;
            }
            try { completed(color, failed); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or COMException)
            {
                // The dialog can unload while Win32 is dispatching the final gesture.
                System.Diagnostics.Debug.WriteLine($"Accent picker closed during completion ({ex.GetType().Name}).");
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point { internal int X, Y; }
        private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
        [DllImport("user32.dll")] private static extern nint GetActiveWindow();
        [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern nint CreateWindowExW(uint exStyle, string className, string? title, uint style,
            int x, int y, int width, int height, nint owner, nint menu, nint instance, nint param);
        [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
        [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll", ExactSpelling = true)] private static extern nint LoadCursorW(nint module, nint cursor);
        [DllImport("user32.dll")] private static extern nint SetCursor(nint cursor);
        [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
        [DllImport("gdi32.dll")] private static extern uint GetPixel(nint dc, int x, int y);
        [DllImport("dwmapi.dll")] private static extern int DwmFlush();
        [DllImport("comctl32.dll", ExactSpelling = true)] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint id, nuint data);
        [DllImport("comctl32.dll", ExactSpelling = true)] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint id);
        [DllImport("comctl32.dll", ExactSpelling = true)] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    }
}
