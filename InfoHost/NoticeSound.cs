#nullable enable

using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace LauncherVI.InfoHost;

internal static class NoticeSound
{
    private const int Message = 301;

    // The group and the clip are independent draws. Previewing a track never consumes a draw.
    internal static int PickTrack(Random random) => random.Next(100) switch
    {
        < 95 => random.Next(1, 6),
        < 99 => random.Next(6, 9),
        _ => random.Next(9, 11)
    };

    // The original message MP3 is silent until 338 ms. Seek into that silence while the
    // HWND is being created. The last few milliseconds cover the first compositor tick.
    internal static async Task PlayAsync(string? sound, int volume, Task? firstFrame = null,
        TaskCompletionSource? startAnimation = null, Func<bool>? closing = null)
    {
        if (volume <= 0 || string.IsNullOrEmpty(sound) || sound == "none")
        {
            startAnimation?.TrySetResult();
            return;
        }
        int id = sound switch
        {
            "message" => Message,
            "scout" => Message + PickTrack(Random.Shared),
#if DEBUG
            _ when sound.StartsWith("track", StringComparison.Ordinal) &&
                   int.TryParse(sound.AsSpan(5), out int track) && track is >= 1 and <= 10 => Message + track,
#endif
            _ => 0,
        };
        if (id == 0) { startAnimation?.TrySetResult(); return; }

        try
        {
            byte[] audio = ReadResource(id);
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(audio);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            using var source = MediaSource.CreateFromStream(stream, "audio/mpeg");
            using var player = new MediaPlayer();
            player.CommandManager.IsEnabled = false;
            player.AudioCategory = MediaPlayerAudioCategory.SoundEffects;
            player.Volume = Math.Clamp(volume, 0, 100) / 100.0;
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.MediaOpened += (_, _) => opened.TrySetResult();
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.MediaEnded += (_, _) => ended.TrySetResult();
            player.MediaFailed += (_, error) =>
            {
                Debug.WriteLine($"Notification audio failed: {error.Error}");
                ended.TrySetResult();
            };
            player.AutoPlay = false;
            player.Source = source;
            if (id == Message)
            {
                await Task.WhenAny(opened.Task, ended.Task, Task.Delay(350));
                if (opened.Task.IsCompleted && player.PlaybackSession.CanSeek)
                    player.PlaybackSession.Position = TimeSpan.FromMilliseconds(260);
            }
            if (firstFrame != null) await firstFrame.WaitAsync(TimeSpan.FromSeconds(2));
            if (closing?.Invoke() == true) return;
            player.Play();
            if (startAnimation != null && id == Message)
            {
                // Use the media clock rather than a fixed delay. Never hold a visual notification
                // indefinitely when the selected audio endpoint disappears or refuses to play.
                long deadline = Environment.TickCount64 + 430;
                while (!ended.Task.IsCompleted && Environment.TickCount64 < deadline &&
                       player.PlaybackSession.Position.TotalMilliseconds < 310)
                {
                    if (closing?.Invoke() == true) return;
                    await Task.Delay(5);
                }
                if (Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE") == "notifications")
                    Console.Error.WriteLine($"audio-clock={player.PlaybackSession.Position.TotalMilliseconds:F1}ms tick={Environment.TickCount64}");
            }
            startAnimation?.TrySetResult();
            // Audio drivers can disappear mid-playback. Do not block the notification queue forever.
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Notification audio unavailable: {error.Message}");
        }
        finally { startAnimation?.TrySetResult(); }
    }

    private static byte[] ReadResource(int id)
    {
        // A null module selects LauncherVI.InfoHost.exe, not its managed DLL.
        nint resource = FindResourceW(0, id, 10);
        uint length = SizeofResource(0, resource);
        if (length is 0 or > 1_048_576) throw new InvalidDataException("Invalid sound resource.");
        nint pointer = LockResource(LoadResource(0, resource));
        if (pointer == 0) throw new InvalidDataException("Cannot load sound resource.");
        byte[] buffer = new byte[length];
        Marshal.Copy(pointer, buffer, 0, buffer.Length);
        return buffer;
    }

    [DllImport("kernel32.dll")] private static extern nint FindResourceW(nint module, nint id, nint type);
    [DllImport("kernel32.dll")] private static extern uint SizeofResource(nint module, nint resource);
    [DllImport("kernel32.dll")] private static extern nint LoadResource(nint module, nint resource);
    [DllImport("kernel32.dll")] private static extern nint LockResource(nint resource);
}
