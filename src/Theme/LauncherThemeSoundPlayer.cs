using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace LauncherVI;

internal sealed class LauncherThemeSoundPlayer
{
    // winmm 的 PlaySound 标志位。SND_ASYNC：立刻返回，声音在后台由系统播，
    // 不会像 SoundPlayer.PlaySync 那样把调用方卡到放完为止。
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndFilename = 0x00020000;

    /// <summary>
    /// 同一个音效文件在这个窗口内被再次请求时**不再重播**：一声还没过去，下一声只是噪声。
    /// 为什么必须有这一条：方向键连按时每一次按键都重开一次音频，10 次快按（间隔 60ms）实测
    /// 处理器延迟一路堆到 745ms（用户报的「快速按方向键会卡」），合并之后同类按键只在
    /// 第一个和窗口过期之后各响一次。慢按（&gt; 这个窗口）完全不受影响，每按必响。
    /// </summary>
    private const int RepeatCoalesceMilliseconds = 150;

    /// <summary>覆盖一个完整的皮肤音效档位。旧包超过上限时淘汰最久没用的实例。</summary>
    private const int MaxCachedPlayers = 12;

    private readonly object _gate = new();
    // Never wait for Media Foundation from the input thread.
    private readonly object _decoderGate = new();
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    // 一个音效文件一个播放器：MediaPlayer + MediaSource 只建一次，之后复播只是 Seek(0) + Play。
    private readonly Dictionary<string, CachedPlayer> _players = new(StringComparer.OrdinalIgnoreCase);
    // 每个文件上一次真正起播的时刻（TickCount64），用来判断「这声还在响，别重开」。
    private readonly Dictionary<string, long> _lastStarted = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _disposed;

    internal bool Play(LauncherThemePack? theme, string? profileId, string actionId)
    {
        if (theme is null || string.IsNullOrWhiteSpace(profileId))
            return false;

        var sound = FindSound(theme, profileId, actionId);
        if (sound is null)
            return false;
        string path = sound.RelativePath;
        if (string.IsNullOrEmpty(path))
            return false;

        // 有 wav 就走 winmm：同一台机器上 MediaPlayer 这条路时不时不出声，
        // 而同一个文件走 winmm（PlaySound / SoundPlayer 都是它）反复实测都有声音。
        // winmm 起不来时才回落 MediaPlayer，那套解码能力原样留着。
        bool reserved;
        long now = Environment.TickCount64;
        long lastStarted = 0;
        lock (_gate)
        {
            if (_disposed)
                return false;
            // 同一个文件在合并窗口内已经起过：这一声并进上一声，不重开文件。
            bool seen = _lastStarted.TryGetValue(path, out lastStarted);
            reserved = !(seen && now - lastStarted < RepeatCoalesceMilliseconds);
            if (reserved)
                _lastStarted[path] = now;
        }

        if (!reserved)
        {
            if (Environment.GetEnvironmentVariable("LAUNCHER_VI_KEY_SOUND_DIAG") == "1")
                Engine.LauncherLog.Write("sound",
                    $"合并 {Path.GetFileName(path)}（{now - lastStarted}ms 内重复，不重开文件）");
            return true;
        }

        QueuePlayback(theme, sound, now);
        return true;
    }

    /// <summary>
    /// 预热：把某个音效档位的复用播放器先建好（<b>不发声</b>）。
    /// 「建 MediaPlayer + 打开音频文件」是一次性重活（本机实测 ~100ms），留在按键路径上就会变成
    /// 第一次按方向键时的一次卡顿尖峰（延迟从个位数跳到 130ms）。启动后调一次，这笔账就挪走了。
    /// 线程池上调用是安全的：MediaPlayer/MediaSource 是敏捷对象，这里只建对象，不碰 UI。
    /// </summary>
    internal void Preload(LauncherThemePack? theme, string? profileId)
    {
        if (theme is null || string.IsNullOrWhiteSpace(profileId))
            return;

        foreach (var sound in theme.ButtonSounds)
        {
            if (!string.Equals(sound.ProfileId, profileId, StringComparison.Ordinal))
                continue;
            if (!TryResolvePath(theme, sound, out string path) || IsWaveFile(path))
                continue;
            lock (_decoderGate)
            {
                if (_disposed) return;
                GetOrCreatePlayer(path);
            }
        }
    }

    /// <summary>主题包内的相对路径 → 绝对路径；越界或文件不在就返回 false（永远不抛）。</summary>
    private static bool TryResolvePath(LauncherThemePack theme, LauncherThemeSound sound, out string path)
    {
        path = string.Empty;
        try
        {
            path = LauncherSkinValidation.ResolveResourcePath(theme.RootPath, sound.RelativePath);
            return true;
        }
        catch (Exception error) when (error is LauncherThemePackStoreException or InvalidDataException ||
            IsPlaybackError(error) || error is System.Security.SecurityException)
        {
            return false;
        }
    }

    // Coalesce a cold request per file. Preload and replay share a decoder lock on worker threads,
    // independent of the short input lock, and never accumulate an unbounded backlog of old clicks.
    private void QueuePlayback(LauncherThemePack theme, LauncherThemeSound sound, long requested)
    {
        lock (_gate)
            if (_disposed || _pending.Count >= MaxCachedPlayers || !_pending.Add(sound.RelativePath)) return;
        _ = Task.Run(() =>
        {
            try
            {
                if (_disposed || !TryResolvePath(theme, sound, out string path)) return;
                if (IsWaveFile(path))
                {
                    try
                    {
                        if (!_disposed && PlaySound(path, IntPtr.Zero, SndAsync | SndFilename | SndNoDefault)) return;
                    }
                    catch (Exception error) when (IsPlaybackError(error))
                    {
                        Engine.LauncherLog.Write("sound", $"Wave playback fallback: {error.GetType().Name}");
                    }
                }
                lock (_decoderGate)
                {
                    if (_disposed || Environment.TickCount64 - requested > 350) return;
                    var player = GetOrCreatePlayer(path);
                    if (!_disposed && Environment.TickCount64 - requested <= 500) player?.Replay(path);
                }
            }
            catch (Exception error) when (IsPlaybackError(error))
            {
                Engine.LauncherLog.Write("sound", $"Playback unavailable: {error.GetType().Name}");
            }
            finally
            {
                lock (_gate) _pending.Remove(sound.RelativePath);
            }
        });
    }

    // Called only under _decoderGate. No player can be evicted between lookup and replay.
    private CachedPlayer? GetOrCreatePlayer(string path)
    {
        if (!_players.TryGetValue(path, out var player))
        {
            player = CachedPlayer.Create(path);
            if (player is null) return null;
            if (_players.Count >= MaxCachedPlayers)
            {
                var stale = _players.MinBy(pair => pair.Value.LastUsed);
                _players.Remove(stale.Key);
                stale.Value.Dispose();
            }
            _players[path] = player;
        }
        player.LastUsed = Environment.TickCount64;
        return player;
    }

    /// <summary>扩展名是 .wav 才走 winmm；主题包导入时已经校验过文件头是 WAVE/RF64。</summary>
    private static bool IsWaveFile(string path) =>
        path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string sound, IntPtr module, uint flags);

    private static LauncherThemeSound? FindSound(LauncherThemePack theme, string profileId, string actionId)
    {
        LauncherThemeSound? FindAction(string? id) => id is null ? null : theme.ButtonSounds.FirstOrDefault(sound =>
            string.Equals(sound.ProfileId, profileId, StringComparison.Ordinal) && sound.Id == id);

        var (alias, legacy, extracted) = SkinMotionPolicy.SoundAliases(actionId);
        return FindAction(actionId) ?? FindAction(alias) ?? FindAction(legacy) ?? FindAction(extracted);
    }

    internal Task RetireAsync()
    {
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            _disposed = true;
            _lastStarted.Clear();
        }
        return Task.Run(() =>
        {
            lock (_decoderGate)
            {
                foreach (var player in _players.Values) player.Dispose();
                _players.Clear();
            }
        });
    }

    private static bool IsPlaybackError(Exception error) => error is InvalidOperationException or IOException or
        UnauthorizedAccessException or COMException or ArgumentException or TimeoutException or NotSupportedException or
        InvalidCastException or NotImplementedException or ObjectDisposedException;

    /// <summary>
    /// 一个音效文件对应一个长期存活的播放器。MediaSource 只挂一次，
    /// 复播靠 PlaybackSession.Position = 0 + Play，不重新打开文件。
    /// </summary>
    private sealed class CachedPlayer : IDisposable
    {
        private readonly MediaPlayer _player;
        private readonly MediaSource _source;
        private bool _disposed;

        private CachedPlayer(MediaPlayer player, MediaSource source)
        {
            _player = player;
            _source = source;
            LastUsed = Environment.TickCount64;
        }

        internal long LastUsed { get; set; }

        internal static CachedPlayer? Create(string path)
        {
            MediaSource? source = null;
            MediaPlayer? player = null;
            try
            {
                source = MediaSource.CreateFromUri(new Uri(path, UriKind.Absolute));
                player = new MediaPlayer
                {
                    AutoPlay = false,
                    AudioCategory = MediaPlayerAudioCategory.GameMedia,
                    Volume = 1
                };
                var instance = new CachedPlayer(player, source);
                player.MediaFailed += (_, args) =>
                {
                    // 以前只写 Debug 输出，进程一关就没了 —— 用户报"没声音"时无从判断是
                    // 文件坏了、解码失败还是没接线。写进启动器日志，能直接看到 MediaFailed。
                    Engine.LauncherLog.Write("sound", $"播放失败 {Path.GetFileName(path)}：{args.ErrorMessage}");
                    Debug.WriteLine($"Theme UI sound could not play: {args.ErrorMessage}");
                };
                player.MediaOpened += (_, _) =>
                {
                    if (instance._disposed || Environment.GetEnvironmentVariable("LAUNCHER_VI_KEY_SOUND_DIAG") != "1") return;
                    try
                    {
                        Engine.LauncherLog.Write("sound",
                            $"已打开 {Path.GetFileName(path)} 时长={player.PlaybackSession.NaturalDuration.TotalSeconds:0.00}s 音量={player.Volume}");
                    }
                    catch (Exception error) when (IsPlaybackError(error)) { /* Theme changed during decode. */ }
                };
                player.Source = source;
                return instance;
            }
            catch (Exception error) when (IsPlaybackError(error))
            {
                Debug.WriteLine($"Theme UI sound could not start: {error.Message}");
                TryDispose(player, source);
                return null;
            }
        }

        /// <summary>从头重播这一声。上一声还在播时先 Seek(0)，不重开文件。</summary>
        internal bool Replay(string path)
        {
            if (_disposed)
                return false;
            try
            {
                var session = _player.PlaybackSession;
                // Opening 阶段还不能 seek，这时直接 Play：MediaPlayer 会自己接着播。
                if (session.CanSeek)
                    session.Position = TimeSpan.Zero;
                _player.Play();
                Engine.LauncherLog.Write("sound",
                    $"播放 {Path.GetFileName(path)}（复用播放器 状态={_player.PlaybackSession.PlaybackState}）");
                if (Environment.GetEnvironmentVariable("LAUNCHER_VI_KEY_SOUND_DIAG") == "1")
                    LogOpeningProbe(path);
                return true;
            }
            catch (Exception error) when (IsPlaybackError(error))
            {
                Engine.LauncherLog.Write("sound", $"复播失败 {Path.GetFileName(path)}：{error.Message}");
                return false;
            }
        }

        /// <summary>
        /// 400ms 后再看一眼状态：停在 Paused/None = 根本没出声（设备/会话问题）；
        /// Playing 却听不到 = 系统静音。逐键诊断才跑，默认不起任务、不写日志。
        /// </summary>
        private void LogOpeningProbe(string path)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(400).ConfigureAwait(false);
                    Engine.LauncherLog.Write("sound",
                        $"400ms 后 {Path.GetFileName(path)} 状态={_player.PlaybackSession.PlaybackState} " +
                        $"位置={_player.PlaybackSession.Position.TotalMilliseconds:0}ms");
                }
                catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException
                                                   or COMException)
                {
                    // 实例可能已经回收，忽略。
                }
            });
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            TryDispose(_player, _source);
        }

        private static void TryDispose(MediaPlayer? player, MediaSource? source)
        {
            try { player?.Dispose(); }
            catch (Exception error) when (IsPlaybackError(error))
            {
                Debug.WriteLine($"Theme UI sound player could not close: {error.Message}");
            }

            try { source?.Dispose(); }
            catch (Exception error) when (IsPlaybackError(error))
            {
                Debug.WriteLine($"Theme UI sound source could not close: {error.Message}");
            }
        }
    }
}

