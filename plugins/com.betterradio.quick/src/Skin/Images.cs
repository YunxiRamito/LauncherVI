using System.Net.Http;

namespace BetterRadio.Quick;

internal sealed partial class RadioView
{
    private readonly Dictionary<string, string> _images = new();
    private readonly Dictionary<string, string> _tokens = new();
    private readonly SemaphoreSlim _slots = new(4);
    private int _next;

    private void ResetImages()
    {
        _images.Clear();
        _tokens.Clear();
    }

    private string ImageId(string? raw)
    {
        var url = Radio.Image(raw);
        if (url == "") return "";
        if (!_tokens.TryGetValue(url, out var id))
        {
            id = "i" + ++_next;
            _tokens.Add(url, id);
            _images.Add(id, url);
        }
        return id;
    }

    private async Task LoadImage(string id)
    {
        if (!_images.TryGetValue(id, out var url)) return;
        var ct = _lifetime.Token;
        try
        {
            await _slots.WaitAsync(ct);
            try
            {
                if (!_images.ContainsKey(id) || _context == null) return;
                var b = await _context.FetchImageAsync(url, ct);
                if (!_images.ContainsKey(id) || b == null || b.Length < 16) return;
                var mime = b[0] == 255 && b[1] == 216 ? "jpeg" : b[0] == 137 && b[1] == 80 ? "png" :
                    b[0] == 82 && b[8] == 87 && b[9] == 69 ? "webp" : b[0] == 71 && b[1] == 73 ? "gif" : "";
                if (mime != "") Send(new { type = "art", key = id,
                    src = "data:image/" + mime + ";base64," + Convert.ToBase64String(b) });
            }
            finally { _slots.Release(); }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Retain the local placeholder when artwork cannot be fetched.
        }
    }
}
