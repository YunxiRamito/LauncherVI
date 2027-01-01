using System.Net.Http;
using System.Text.Json;

namespace LauncherVI;

internal sealed class RepositoryConfigurationRefresh(Func<CancellationToken, Task<LauncherConfiguration?>> fetch,
    Func<Uri, int, CancellationToken, Task<byte[]>> read)
{
    private int _generation;

    internal async Task RunAsync<T>(Func<bool> open,
        Action<LauncherConfiguration> publish, Func<byte[], Task<T?>> decode, Action<T> display,
        CancellationToken token) where T : class
    {
        if (!open() || token.IsCancellationRequested) return;
        int generation = ++_generation;
        bool Current() => generation == _generation && !token.IsCancellationRequested && open();
        try
        {
            var config = await fetch(token);
            if (config == null || !Current()) return;
            publish(config);
            if (!Current() || !Uri.TryCreate(config.Background.ImageUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0) return;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromSeconds(8));
            var data = await read(uri, 8 * 1024 * 1024, attempt.Token);
            if (!Current() || attempt.IsCancellationRequested) return;
            var image = await decode(data);
            if (image != null && Current() && !attempt.IsCancellationRequested) display(image);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // Keep the last complete configuration when offline.
        }
    }
}
