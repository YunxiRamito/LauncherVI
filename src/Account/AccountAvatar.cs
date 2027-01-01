using System.Buffers.Binary;

namespace LauncherVI;

internal sealed class AccountAvatar
{
    internal const int SourcePixels = 128;
    private bool _busy;

    internal static byte[]? Read(string? data)
    {
        const string prefix = "data:image/png;base64,";
        const int maxBytes = 72 * 1024;
        if (data is null || data.Length > prefix.Length + ((maxBytes + 2) / 3 * 4) ||
            !data.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        byte[] png = new byte[maxBytes];
        if (!Convert.TryFromBase64Chars(data.AsSpan(prefix.Length), png, out int count) || count < 24 ||
            BinaryPrimitives.ReadUInt64BigEndian(png) != 0x89504E470D0A1A0A ||
            !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)) != SourcePixels ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)) != SourcePixels)
            return null;
        return png[..count];
    }

    internal readonly record struct Request(byte[] Png, (int Greeting, int Details) Size);

    internal async Task RefreshAsync<T>(Func<Request?> next, Func<Request, Task<T>> decode, Action<Request, T> apply)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            while (next() is { } request)
            {
                T result;
                try { result = await decode(request); }
                catch (Exception) when (next() is { } newer && newer != request) { continue; }
                if (next() != request) continue;
                apply(request, result);
                if (next() == request) break;
            }
        }
        finally { _busy = false; }
    }
}
