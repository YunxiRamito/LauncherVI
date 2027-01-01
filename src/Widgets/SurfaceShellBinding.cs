using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

// Own only the temporary input and transform overrides. Feature modules keep
// writing their normal IsEnabled values while the surface editor is active.
internal sealed class SurfaceShellBinding : IDisposable
{
    private readonly FrameworkElement[] _targets;
    private readonly List<FrameworkElement> _suppressed = [];
    private readonly Dictionary<FrameworkElement, (Transform Original, TranslateTransform Applied)> _offsets = [];
    private bool _disposed;
    internal IReadOnlyList<HostMovableElement> Movables { get; }

    internal SurfaceShellBinding(FrameworkElement dock, FrameworkElement account, FrameworkElement ai)
    {
        _targets = [dock, account, ai];
        Movables = [Movable("account", account), Movable("dock", dock)];
    }

    private HostMovableElement Movable(string id, FrameworkElement element) => new()
    {
        Id = id, Element = element,
        Move = (x, y) =>
        {
            if (_disposed || !double.IsFinite(x) || !double.IsFinite(y)) return;
            if (!_offsets.TryGetValue(element, out var entry))
            {
                entry = (element.RenderTransform, new TranslateTransform());
                _offsets.Add(element, entry);
                element.RenderTransform = entry.Applied;
            }
            entry.Applied.X = x;
            entry.Applied.Y = y;
        }
    };

    private static void BlockActivation(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space)
            args.Handled = true;
    }

    internal void SetInteractive(bool enabled)
    {
        if (_disposed) return;
        if (enabled)
        {
            foreach (var target in _suppressed)
            {
                target.PreviewKeyDown -= BlockActivation;
                target.IsHitTestVisible = true;
            }
            _suppressed.Clear();
        }
        else
        {
            foreach (var target in _targets)
            {
                if (!target.IsHitTestVisible || _suppressed.Contains(target)) continue;
                _suppressed.Add(target);
                target.PreviewKeyDown += BlockActivation;
                target.IsHitTestVisible = false;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        SetInteractive(true);
        _disposed = true;
        foreach (var (element, entry) in _offsets)
            if (ReferenceEquals(element.RenderTransform, entry.Applied))
                element.RenderTransform = entry.Original;
        _offsets.Clear();
    }
}
