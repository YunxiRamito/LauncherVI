using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.UI;
using Windows.UI.ViewManagement;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace LauncherV.Danmaku;

/// <summary>
/// 「哦鲸鲸」鲸尾动效的共享帧源：60 帧 28×28 PNG（<c>assets/whale/whale_001.png..060.png</c>，MIT）按站点
/// <c>mask: url(...); mask-mode: alpha; background: currentColor</c> 的做法在本地染色。
///
/// 关键点：
/// <list type="bullet">
/// <item>Alpha 掩码只解一次（60 × 28 × 28 = 47 KB），之后按颜色懒合成预乘 BGRA <see cref="WriteableBitmap"/>；</item>
/// <item>最近 3 套颜色留在缓存里，深色 / 浅色 / 高对比度来回切时即时换色、零闪烁；</item>
/// <item>动效关闭、系统 <c>UISettings.AnimationsEnabled == false</c> 或资产缺失时，退回站点同源的 MIT 矢量鲸尾
/// （<c>danmaku-activity-view.js</c> 的 <c>WHALE_PATH</c>），不启动定时器。</item>
/// </list>
/// 供气泡内思考徽章与输入框上方详细思考框共用。
/// </summary>
internal static class DanmakuWhaleAnimation
{
    /// <summary>MIT 60 帧回退单帧边长（像素）。</summary>
    internal const int PixelSize = 28;

    /// <summary><c>dsh-go</c> 原版精灵图单帧尺寸与列数（<c>whale.json</c>：120×96，6 列）。</summary>
    internal const int SpriteFrameWidth = 120;
    internal const int SpriteFrameHeight = 96;
    internal const int SpriteColumns = 6;

    /// <summary>帧数（回退 MIT 60 帧；原版 Form 2 = 24 帧 @30ms，Form 3 = 24 帧 @20ms，Form 4 = 36 帧 @20ms）。</summary>
    internal const int FrameTotal = 60;
    internal const int Form2SpriteFrames = 24;
    internal const int Form3FrameTotal = 24;
    internal const int Form4FrameTotal = 36;

    /// <summary>原生帧率（回退 20fps；Form 2 精灵图 1000/30 ≈ 33.33fps；Form 3/4 精灵图 50fps）。</summary>
    internal const double NativeFps = 20.0;
    internal const double Form2SpriteNativeFps = 1000.0 / 30.0;
    internal const double FastFormNativeFps = 1000.0 / 20.0;

    /// <summary>形态切换交叉淡变时长（320ms，对齐 dsh-go whale_tail.dart）。</summary>
    internal const double CrossfadeSeconds = 0.32;

    /// <summary>基准逐帧间隔（50ms = 20fps）。</summary>
    internal const double FrameIntervalMs = 50;

    /// <summary>平滑驱动定时器的节拍（约 60Hz，实际步进按 Stopwatch 高精度 dt 累加，仅换帧时刷新 Image.Source）。</summary>
    internal const double TickIntervalMs = 16;

    /// <summary>速度追向目标的时间常数（秒），与 <c>dsh-go</c> <c>whale_tail.dart</c> 的 <c>_ease = 0.35</c> 一致。</summary>
    internal const double RateEaseSeconds = 0.35;

    internal const double MinRate = 0.25;
    internal const double MaxRate = 3.0;

    /// <summary>档位 0–4 → 鲸尾形态（2 = whale_2.png 温和摆尾，3 = whale_3.png 大幅甩尾，4 = whale_4.png 拧麻花）。</summary>
    internal static int FormForLevel(int level) => level >= 4 ? 4 : level == 3 ? 3 : 2;

    /// <summary>指定原版精灵图形态的原生帧率（Form 2 = 33.33fps / 30ms，Form 3 &amp; 4 = 50fps / 20ms）。</summary>
    internal static double NativeFpsForForm(int form) => form >= 3 ? FastFormNativeFps : Form2SpriteNativeFps;

    /// <summary>
    /// 推进一拍鲸尾相位与平滑倍率（对齐 <c>dsh-go</c> <c>whale_tail.dart</c> 的指数阻尼与连续小数相位）：
    /// <c>rate += (target - rate) * (1 - exp(-dt / 0.35))</c>，<c>phase = (phase + dt * nativeFps * rate) % frames</c>。
    /// </summary>
    internal static (double Rate, double Phase, int Frame) AdvanceStep(
        double rate, double targetRate, double phase, double dtSeconds, int frameCount, double nativeFps = NativeFps)
    {
        int count = Math.Max(1, frameCount);
        double fps = double.IsFinite(nativeFps) && nativeFps > 0 ? nativeFps : NativeFps;
        double dt = double.IsFinite(dtSeconds) ? Math.Clamp(dtSeconds, 0.0, 0.1) : 0.0;
        double clampedTarget = double.IsFinite(targetRate) ? Math.Clamp(targetRate, MinRate, MaxRate) : 0.5;
        double currentRate = double.IsFinite(rate) ? Math.Clamp(rate, MinRate, MaxRate) : clampedTarget;
        double alpha = dt > 0 ? 1.0 - Math.Exp(-dt / RateEaseSeconds) : 0.0;
        double nextRate = currentRate + (clampedTarget - currentRate) * alpha;
        double nextPhase = (phase + dt * fps * nextRate) % count;
        if (nextPhase < 0)
            nextPhase += count;
        int frame = Math.Clamp((int)Math.Floor(nextPhase), 0, count - 1);
        return (nextRate, nextPhase, frame);
    }

    /// <summary>最多缓存几套最近颜色（3 形态 × 3 颜色）。</summary>
    private const int ColorCacheSize = 9;

    // DeepSeek Harness RunningWhaleTail, MIT；见 assets/whale/LICENSE.txt 与站点 danmaku-activity-view.js:6。
    private const string WhalePathData =
        "M8.844 13.742C8.967 12.328 8.45 10.4 8.45 9.65C8.45 8.94 8.88 8.43 9.6 8.43C11.285 8.43 12.106 8.281 " +
        "12.685 8.104C13.710 7.791 14.585 6.768 15.055 5.945C15.137 5.803 14.99 5.641 14.829 5.671C13.829 5.86 " +
        "12.828 5.376 11.827 4.978C10.659 4.514 9.491 4.707 8.935 4.876C8.805 4.915 8.658 4.819 8.636 4.686C8.468 " +
        "3.643 7.405 2.615 5.498 2.238C4.54 2.048 3.748 1.574 3.347 1.202C3.252 1.113 3.088 1.125 3.03 1.242C2.628 " +
        "2.059 2.168 3.82 5.248 6.115C5.82 6.494 6.31 6.785 6.574 7.637C6.72 8.104 6.157 9.168 6.061 9.368C5.157 " +
        "11.27 5.089 12.19 4.926 13.742";

    internal sealed record MaskSheet(int FrameWidth, int FrameHeight, double NativeFps, byte[][] Frames);

    private sealed record FrameSet(ImageSource[] Frames, double NativeFps);

    private static readonly object Gate = new();
    private static readonly Dictionary<uint, FrameSet> Cache = new();
    private static readonly List<uint> CacheOrder = [];
    private static byte[][]? _fallbackMasks;
    private static bool _fallbackMasksTried;
    private static readonly Dictionary<int, MaskSheet?> SpriteSheets = new();
    private static Geometry? _tailGeometry;
    private static bool _tailTried;

    /// <summary>帧资产是否可用（否则一律走矢量回退）。</summary>
    internal static bool FramesAvailable => LoadMaskSheet(2) is not null;

    /// <summary>
    /// 用户在弹幕样式里关掉动效（<c>effects = false</c>）时置 false：鲸尾停在第一帧，
    /// 不启动 50ms 定时器；重新打开后下一次 <see cref="WhalePlayer.Start"/> 会自动恢复。
    /// </summary>
    internal static bool MotionEnabled { get; set; } = true;

    /// <summary>
    /// 系统「减弱动态」开关。每次现读、不缓存：玩家随时可能在系统设置里改，
    /// 而调用点只有显示 / 换色这一层（不是 20fps 的 tick），代价可以忽略。
    /// </summary>
    internal static bool SystemAnimationsEnabled
    {
        get
        {
            try
            {
                return new UISettings().AnimationsEnabled;
            }
            catch (Exception error) when (error is InvalidOperationException
                                              or System.Runtime.InteropServices.COMException)
            {
                return true;
            }
        }
    }

    /// <summary>取一套按 <paramref name="ink"/> 染好色的 Form 2 帧序列。</summary>
    internal static ImageSource[]? Frames(Color ink) => Frames(2, ink);

    /// <summary>
    /// 取指定形态（2 = <c>whale_2.png</c> 24 帧 @30ms，3 = <c>whale_3.png</c> 24 帧 @20ms，
    /// 4 = <c>whale_4.png</c> 36 帧 @20ms 拧麻花；缺失时回退 MIT 60 帧）按 <paramref name="ink"/> 染好色的帧序列。
    /// 必须在 UI 线程调用（<see cref="WriteableBitmap"/> 是 XAML 对象）。
    /// </summary>
    internal static ImageSource[]? Frames(int form, Color ink) => LoadFrameSet(form, ink)?.Frames;

    private static FrameSet? LoadFrameSet(int form, Color ink)
    {
        int safeForm = form >= 4 ? 4 : form == 3 ? 3 : 2;
        MaskSheet? sheet = LoadMaskSheet(safeForm);
        if (sheet is null)
            return null;

        uint key = Key(safeForm, ink);
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out FrameSet? cached))
            {
                Touch(key);
                return cached;
            }
        }

        ImageSource[]? frames = Compose(sheet.Frames, sheet.FrameWidth, sheet.FrameHeight, ink);
        if (frames is null)
            return null;

        var set = new FrameSet(frames, sheet.NativeFps);
        lock (Gate)
        {
            Cache[key] = set;
            CacheOrder.Add(key);
            while (CacheOrder.Count > ColorCacheSize)
            {
                uint oldest = CacheOrder[0];
                CacheOrder.RemoveAt(0);
                Cache.Remove(oldest);
            }
        }
        return set;
    }

    internal static MaskSheet? LoadMaskSheet(int form)
    {
        int safeForm = form >= 4 ? 4 : form == 3 ? 3 : 2;
        lock (Gate)
        {
            if (SpriteSheets.TryGetValue(safeForm, out MaskSheet? cached))
                return cached ?? FallbackSheet();
        }

        MaskSheet? loaded = TryLoadSpriteSheet(safeForm);
        lock (Gate)
        {
            SpriteSheets[safeForm] = loaded;
        }
        return loaded ?? FallbackSheet();
    }

    internal static byte[][]? MasksForForm(int form) => LoadMaskSheet(form)?.Frames;

    /// <summary>矢量鲸尾（站点同源的 MIT <c>WHALE_PATH</c>，viewBox 16×16）。解析失败时返回 null。</summary>
    internal static Geometry? TailGeometry()
    {
        if (_tailTried)
            return _tailGeometry;
        _tailTried = true;
        _tailGeometry = ParsePath(WhalePathData);
        return _tailGeometry;
    }

    private static uint Key(int form, Color ink) =>
        ((uint)(form & 0xFF) << 24) | ((uint)ink.R << 16) | ((uint)ink.G << 8) | ink.B;

    private static void Touch(uint key)
    {
        int index = CacheOrder.IndexOf(key);
        if (index < 0)
            return;
        CacheOrder.RemoveAt(index);
        CacheOrder.Add(key);
    }

    private static ImageSource[]? Compose(byte[][] masks, int width, int height, Color ink)
    {
        var frames = new ImageSource[masks.Length];
        for (int frame = 0; frame < masks.Length; frame++)
        {
            ImageSource? image = ComposeFrame(masks[frame], width, height, ink);
            if (image is null)
                return null;
            frames[frame] = image;
        }
        return frames;
    }

    private static ImageSource? ComposeFrame(byte[] alpha, int width, int height, Color ink)
    {
        var pixels = new byte[width * height * 4];
        for (int index = 0; index < alpha.Length; index++)
        {
            byte a = alpha[index];
            int at = index * 4;
            // 预乘 BGRA：B/G/R 先乘 alpha，A 保持掩码值。
            pixels[at] = (byte)((ink.B * a + 127) / 255);
            pixels[at + 1] = (byte)((ink.G * a + 127) / 255);
            pixels[at + 2] = (byte)((ink.R * a + 127) / 255);
            pixels[at + 3] = a;
        }

        try
        {
            var bitmap = new WriteableBitmap(width, height);
            var buffer = CryptographicBuffer.CreateFromByteArray(pixels);
            using SoftwareBitmap software = SoftwareBitmap.CreateCopyFromBuffer(buffer,
                BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
            software.CopyToBuffer(bitmap.PixelBuffer);
            bitmap.Invalidate();
            return bitmap;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    // —— Alpha 掩码加载（优先 dsh-go 原版 120×96 精灵图，缺失时回退 MIT 60 帧 28×28）——

    private static MaskSheet? TryLoadSpriteSheet(int form)
    {
        (string fileName, int frameCount, double fps) = form switch
        {
            3 => ("whale_3.png", Form3FrameTotal, FastFormNativeFps),
            4 => ("whale_4.png", Form4FrameTotal, FastFormNativeFps),
            _ => ("whale_2.png", Form2SpriteFrames, Form2SpriteNativeFps),
        };

        try
        {
            string? directory = Path.GetDirectoryName(typeof(DanmakuWhaleAnimation).Assembly.Location);
            if (directory is null)
                return null;
            string file = Path.Combine(directory, "assets", "whale", fileName);
            if (!File.Exists(file))
                return null;

            int rows = (frameCount + SpriteColumns - 1) / SpriteColumns;
            int expectedWidth = SpriteColumns * SpriteFrameWidth;
            int expectedHeight = rows * SpriteFrameHeight;
            byte[]? sheetAlpha = ReadAlpha(file, expectedWidth, expectedHeight);
            if (sheetAlpha is null)
                return null;

            var frames = new byte[frameCount][];
            for (int f = 0; f < frameCount; f++)
            {
                int col = f % SpriteColumns;
                int row = f / SpriteColumns;
                int srcX = col * SpriteFrameWidth;
                int srcY = row * SpriteFrameHeight;
                var slice = new byte[SpriteFrameWidth * SpriteFrameHeight];
                for (int y = 0; y < SpriteFrameHeight; y++)
                {
                    Buffer.BlockCopy(
                        sheetAlpha, (srcY + y) * expectedWidth + srcX,
                        slice, y * SpriteFrameWidth,
                        SpriteFrameWidth);
                }
                frames[f] = slice;
            }
            return new MaskSheet(SpriteFrameWidth, SpriteFrameHeight, fps, frames);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or NotSupportedException or InvalidOperationException
                                          or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static MaskSheet? FallbackSheet()
    {
        byte[][]? masks = FallbackMasks();
        return masks is null ? null : new MaskSheet(PixelSize, PixelSize, NativeFps, masks);
    }

    private static byte[][]? FallbackMasks()
    {
        if (_fallbackMasksTried)
            return _fallbackMasks;
        _fallbackMasksTried = true;

        try
        {
            string? directory = Path.GetDirectoryName(typeof(DanmakuWhaleAnimation).Assembly.Location);
            if (directory is null)
                return null;
            string path = Path.Combine(directory, "assets", "whale");
            if (!Directory.Exists(path))
                return null;

            var frames = new byte[FrameTotal][];
            for (int index = 0; index < FrameTotal; index++)
            {
                string file = Path.Combine(path, $"whale_{index + 1:000}.png");
                if (!File.Exists(file))
                    return null;
                byte[]? alpha = ReadAlpha(file, PixelSize, PixelSize);
                if (alpha is null)
                    return null;
                frames[index] = alpha;
            }
            _fallbackMasks = frames;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or NotSupportedException or InvalidOperationException
                                          or System.Security.SecurityException)
        {
            _fallbackMasks = null;
        }
        return _fallbackMasks;
    }

    /// <summary>
    /// 解出指定尺寸 PNG 的 Alpha 通道（支持 8bit 非隔行 Indexed+tRNS / RGBA / GrayAlpha / RGB），
    /// 直接读 IHDR/tRNS/IDAT 并 inflate，避免 BitmapDecoder 异步链路与 UI 线程互相等待。
    /// </summary>
    private static byte[]? ReadAlpha(string file, int expectedWidth, int expectedHeight)
    {
        byte[] data = File.ReadAllBytes(file);
        if (data.Length < 33 || data[0] != 0x89 || data[1] != 0x50 || data[2] != 0x4E || data[3] != 0x47)
            return null;

        int width = 0;
        int height = 0;
        int depth = 0;
        int colorType = 0;
        int interlace = 0;
        byte[]? trns = null;
        using var idat = new MemoryStream();
        int offset = 8;
        while (offset + 12 <= data.Length)
        {
            int length = (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];
            if (length < 0 || offset + 12 + length > data.Length)
                return null;
            string type = Encoding.ASCII.GetString(data, offset + 4, 4);
            if (type == "IHDR")
            {
                width = BigEndian(data, offset + 8);
                height = BigEndian(data, offset + 12);
                depth = data[offset + 16];
                colorType = data[offset + 17];
                interlace = data[offset + 20];
            }
            else if (type == "tRNS")
            {
                trns = new byte[length];
                Buffer.BlockCopy(data, offset + 8, trns, 0, length);
            }
            else if (type == "IDAT")
            {
                idat.Write(data, offset + 8, length);
            }
            else if (type == "IEND")
            {
                break;
            }
            offset += 12 + length;
        }

        if (width != expectedWidth || height != expectedHeight || depth != 8 || interlace != 0 ||
            colorType is not (2 or 3 or 4 or 6))
            return null;

        int channels = colorType switch
        {
            6 => 4,
            4 => 2,
            2 => 3,
            _ => 1,
        };
        int stride = width * channels;
        var raw = new byte[(stride + 1) * height];
        idat.Position = 0;
        try
        {
            using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
            int read = 0;
            while (read < raw.Length)
            {
                int chunk = zlib.Read(raw, read, raw.Length - read);
                if (chunk <= 0)
                    break;
                read += chunk;
            }
            if (read != raw.Length)
                return null;
        }
        catch (InvalidDataException)
        {
            return null;
        }

        var previous = new byte[stride];
        var current = new byte[stride];
        var alpha = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            int src = y * (stride + 1);
            int filter = raw[src];
            for (int x = 0; x < stride; x++)
            {
                int rawByte = raw[src + 1 + x];
                int left = x >= channels ? current[x - channels] : 0;
                int up = previous[x];
                int upLeft = x >= channels ? previous[x - channels] : 0;
                int value = filter switch
                {
                    0 => rawByte,
                    1 => rawByte + left,
                    2 => rawByte + up,
                    3 => rawByte + ((left + up) >> 1),
                    4 => rawByte + Paeth(left, up, upLeft),
                    _ => -1,
                };
                if (value < 0)
                    return null;
                current[x] = (byte)(value & 0xFF);
            }
            int rowOffset = y * width;
            for (int x = 0; x < width; x++)
                alpha[rowOffset + x] = ColorModeAlpha(current, x, colorType, trns);
            (previous, current) = (current, previous);
        }
        return alpha;
    }

    private static byte ColorModeAlpha(byte[] row, int x, int colorType, byte[]? trns) => colorType switch
    {
        6 => row[x * 4 + 3],
        4 => row[x * 2 + 1],
        3 => trns is not null && row[x] < trns.Length ? trns[row[x]] : (byte)255,
        _ => (byte)255,
    };

    private static int BigEndian(byte[] data, int at) =>
        (data[at] << 24) | (data[at + 1] << 16) | (data[at + 2] << 8) | data[at + 3];

    private static int Paeth(int left, int up, int upLeft)
    {
        int guess = left + up - upLeft;
        int pa = Math.Abs(guess - left);
        int pb = Math.Abs(guess - up);
        int pc = Math.Abs(guess - upLeft);
        if (pa <= pb && pa <= pc)
            return left;
        return pb <= pc ? up : upLeft;
    }

    // —— SVG path（只支持 M / L / C，站点这条鲸尾也只用到这些）——

    private static Geometry? ParsePath(string source)
    {
        try
        {
            var figure = new PathFigure { IsClosed = false, IsFilled = true };
            var segments = new PathSegmentCollection();
            bool started = false;

            char command = 'M';
            int index = 0;
            var numbers = new List<double>(6);
            while (index < source.Length)
            {
                char c = source[index];
                if (char.IsWhiteSpace(c) || c == ',')
                {
                    index++;
                    continue;
                }
                if (char.IsLetter(c))
                {
                    command = c;
                    index++;
                    numbers.Clear();
                    continue;
                }

                numbers.Clear();
                while (index < source.Length && numbers.Count < 6)
                {
                    int start = index;
                    while (index < source.Length && (char.IsDigit(source[index]) || source[index] is '-' or '+' or '.'))
                        index++;
                    if (start == index)
                        break;
                    if (!double.TryParse(source.AsSpan(start, index - start), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out double value))
                        return null;
                    numbers.Add(value);
                    while (index < source.Length && (char.IsWhiteSpace(source[index]) || source[index] == ','))
                        index++;
                    if (index < source.Length && char.IsLetter(source[index]))
                        break;
                }

                switch (command)
                {
                    case 'M':
                    case 'm' when numbers.Count >= 2:
                        figure.StartPoint = new Point(numbers[0], numbers[1]);
                        started = true;
                        command = 'L';
                        break;
                    case 'L' when numbers.Count >= 2 && started:
                        segments.Add(new LineSegment { Point = new Point(numbers[0], numbers[1]) });
                        break;
                    case 'C' when numbers.Count >= 6 && started:
                        segments.Add(new BezierSegment
                        {
                            Point1 = new Point(numbers[0], numbers[1]),
                            Point2 = new Point(numbers[2], numbers[3]),
                            Point3 = new Point(numbers[4], numbers[5]),
                        });
                        break;
                }
            }

            if (!started)
                return null;
            figure.Segments = segments;
            return new PathGeometry { Figures = { figure } };
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>
    /// 一枚鲸尾：按 <c>dsh-go</c> <c>whale_tail.dart</c> 支持 Form 2（温和摆尾）/ Form 3（大幅快速甩尾）/
    /// Form 4（高速 3D 螺旋拧麻花残影）三档形态 + 320ms 双图同步步进交叉淡变 + τ=0.35s 速度阻尼；
    /// 禁用动效或资产缺失时挂静态矢量 <see cref="Path"/>，绝不上下移动或整体摇晃。
    /// </summary>
    internal sealed class WhalePlayer
    {
        private readonly Grid _host = new();
        private readonly Image _prevImage = new();
        private readonly Image _image = new();
        private readonly XamlPath _fallback = new();
        private readonly double _width;
        private readonly double _height;
        private DispatcherQueueTimer? _timer;
        private TypedEventHandler<DispatcherQueueTimer, object>? _tick;
        private FrameSet? _frames;
        private FrameSet? _prevFrames;
        private Color _ink = Colors.White;
        private int _form = 2;
        private int _prevForm = 2;
        private int _frame;
        private int _prevFrame;
        private double _phase;
        private double _prevPhase;
        private bool _crossfading;
        private double _crossfadeElapsed;
        private int _level = 1;
        private string _activityPhase = "thinking";
        private double _rate = 0.5;
        private double _targetRate = 0.5;
        private long _lastTickTimestamp;
        private bool _running;
        private bool _animate = true;
        private bool _painted;

        internal WhalePlayer(double width, double height)
        {
            _width = Math.Max(1, width);
            _height = Math.Max(1, height);
            _host.Width = _width;
            _host.Height = _height;

            _prevImage.Width = _width;
            _prevImage.Height = _height;
            _prevImage.Stretch = Stretch.Uniform;
            _prevImage.VerticalAlignment = VerticalAlignment.Center;
            _prevImage.HorizontalAlignment = HorizontalAlignment.Center;
            _prevImage.Visibility = Visibility.Collapsed;
            _prevImage.Opacity = 0;

            _image.Width = _width;
            _image.Height = _height;
            _image.Stretch = Stretch.Uniform;
            _image.VerticalAlignment = VerticalAlignment.Center;
            _image.HorizontalAlignment = HorizontalAlignment.Center;
            _image.Visibility = Visibility.Collapsed;
            _image.Opacity = 1;

            _fallback.Width = _width;
            _fallback.Height = _height;
            _fallback.Stretch = Stretch.Uniform;
            _fallback.VerticalAlignment = VerticalAlignment.Center;
            _fallback.HorizontalAlignment = HorizontalAlignment.Center;
            _fallback.Visibility = Visibility.Collapsed;

            _host.Children.Add(_prevImage);
            _host.Children.Add(_image);
            _host.Children.Add(_fallback);
        }

        internal FrameworkElement Root => _host;

        /// <summary>当前实际用哪条渲染通道（帧 = 位图；矢量 = WHALE_PATH）。</summary>
        internal bool UsingFrames => _image.Visibility == Visibility.Visible;

        internal int CurrentLevel => _level;
        internal int CurrentForm => _form;
        internal string CurrentPhase => _activityPhase;
        internal double CurrentRate => _rate;
        internal double TargetRate => _targetRate;

        /// <summary>按当前思考档位（0–4）更新形态与 <c>dsh-go</c> 目标摆尾倍率（0→0.3× / 1→0.5× / 2,3,4→1.0×）。</summary>
        internal void SetSpeed(int level, double? tps = null, double? cps = null, string? phase = null)
        {
            _level = Math.Clamp(level, 0, 4);
            string? effectivePhase = string.IsNullOrWhiteSpace(phase) ? null : DanmakuActivity.Normalize(phase);
            if (effectivePhase is not null)
                _activityPhase = effectivePhase;

            int nextForm = FormForLevel(_level);
            _targetRate = Math.Clamp(DanmakuActivity.TargetTailRate(_level, tps, cps, effectivePhase), MinRate, MaxRate);

            if (!_running)
            {
                _rate = _targetRate;
                if (nextForm != _form)
                {
                    _form = nextForm;
                    _frames = null;
                    _frame = 0;
                    _phase = 0;
                }
                return;
            }

            if (nextForm != _form)
                TransitionForm(nextForm);
        }

        private void TransitionForm(int nextForm)
        {
            if (!Animated)
            {
                _form = nextForm;
                _frames = null;
                return;
            }

            FrameSet? nextFrames = LoadFrameSet(nextForm, _ink);
            if (nextFrames is null || nextFrames.Frames.Length == 0)
                return;

            if (_frames is { Frames.Length: > 0 } oldFrames && _image.Visibility == Visibility.Visible)
            {
                _prevForm = _form;
                _prevFrames = oldFrames;
                _prevPhase = _phase;
                _prevFrame = Math.Clamp(_frame, 0, oldFrames.Frames.Length - 1);
                _prevImage.Source = oldFrames.Frames[_prevFrame];
                _prevImage.Opacity = 1;
                _prevImage.Visibility = Visibility.Visible;
                _crossfadeElapsed = 0;
                _crossfading = true;
                _image.Opacity = 0;
            }
            else
            {
                ClearCrossfade();
                _image.Opacity = 1;
            }

            _form = nextForm;
            _frames = nextFrames;
            _phase = 0;
            _frame = 0;
            _image.Source = nextFrames.Frames[0];
            _image.Visibility = Visibility.Visible;
            _fallback.Visibility = Visibility.Collapsed;
            _painted = true;
        }

        private void ClearCrossfade()
        {
            _crossfading = false;
            _crossfadeElapsed = 0;
            _prevFrames = null;
            _prevImage.Visibility = Visibility.Collapsed;
            _prevImage.Opacity = 0;
            _image.Opacity = 1;
        }

        internal void SetMotionEnabled(bool enabled)
        {
            if (_animate == enabled)
                return;
            _animate = enabled;
            StopTimer();
            ClearCrossfade();
            if (_running)
                Start();
        }

        /// <summary>
        /// 换墨色：清深浅 / 高对比度切换时重绘。同色重复调用不清空已缓存帧，避免闪烁；
        /// 运行中换色先就绪新帧再原子切换，绝不闪回静态矢量回退。
        /// </summary>
        internal void SetInk(Color ink)
        {
            if (_ink == ink)
            {
                if (_running && !_painted)
                    Paint(_frame);
                return;
            }
            _ink = ink;
            if (_running)
            {
                if (Animated && LoadFrameSet(_form, _ink) is { Frames.Length: > 0 } nextFrames)
                {
                    _frames = nextFrames;
                    _image.Source = nextFrames.Frames[Math.Clamp(_frame, 0, nextFrames.Frames.Length - 1)];
                    _image.Visibility = Visibility.Visible;
                    _fallback.Visibility = Visibility.Collapsed;
                    if (_crossfading && LoadFrameSet(_prevForm, _ink) is { Frames.Length: > 0 } nextPrev)
                    {
                        _prevFrames = nextPrev;
                        _prevImage.Source = nextPrev.Frames[Math.Clamp(_prevFrame, 0, nextPrev.Frames.Length - 1)];
                    }
                    _painted = true;
                    return;
                }
                ClearCrossfade();
                _frames = null;
                _painted = false;
                Paint(_frame);
                return;
            }
            ClearCrossfade();
            _frames = null;
            _painted = false;
        }

        /// <summary>现在能不能逐帧翻：用户没关动效 + 系统没开「减弱动态」。</summary>
        private bool Animated => _animate && MotionEnabled && SystemAnimationsEnabled;

        /// <summary>显示并（在允许动效时）开始按瞬时速度平滑翻帧；不允许动效时切矢量鲸尾，一个定时器都不起。</summary>
        internal void Start()
        {
            _running = true;

            if (!Animated)
            {
                StopTimer();
                ClearCrossfade();
                PaintVector();
                return;
            }

            if (_timer is not null)
                return;

            Paint(_frame);
            if (_frames is not { Frames.Length: > 1 })
            {
                // 合成失败或只有一帧：停在静态画面上，不为它跑定时器。
                StopTimer();
                return;
            }

            DispatcherQueue? queue = _host.DispatcherQueue;
            if (queue is null)
                return;
            try
            {
                _lastTickTimestamp = Stopwatch.GetTimestamp();
                var timer = queue.CreateTimer();
                timer.Interval = TimeSpan.FromMilliseconds(TickIntervalMs);
                timer.IsRepeating = true;
                _tick = (_, _) =>
                {
                    // 用户中途关掉动效时，下一步就停表并切到矢量鲸尾。
                    if (!_animate || !MotionEnabled)
                    {
                        Stop();
                        return;
                    }
                    if (_frames is not { Frames.Length: > 0 } activeSet)
                        return;

                    long nowTs = Stopwatch.GetTimestamp();
                    double dt = _lastTickTimestamp > 0
                        ? (nowTs - _lastTickTimestamp) / (double)Stopwatch.Frequency
                        : TickIntervalMs / 1000.0;
                    _lastTickTimestamp = nowTs;

                    (double nextRate, double nextPhase, int nextFrame) = AdvanceStep(
                        _rate, _targetRate, _phase, dt, activeSet.Frames.Length, activeSet.NativeFps);
                    _rate = nextRate;
                    _phase = nextPhase;
                    if (nextFrame != _frame)
                    {
                        _frame = nextFrame;
                        _image.Source = activeSet.Frames[_frame];
                    }

                    if (_crossfading)
                    {
                        if (_prevFrames is { Frames.Length: > 0 } prevSet)
                        {
                            (_, double prevNextPhase, int prevNextFrame) = AdvanceStep(
                                _rate, _rate, _prevPhase, dt, prevSet.Frames.Length, prevSet.NativeFps);
                            _prevPhase = prevNextPhase;
                            if (prevNextFrame != _prevFrame)
                            {
                                _prevFrame = prevNextFrame;
                                _prevImage.Source = prevSet.Frames[_prevFrame];
                            }
                        }
                        _crossfadeElapsed += Math.Clamp(dt, 0.0, 0.1);
                        double mix = Math.Clamp(_crossfadeElapsed / CrossfadeSeconds, 0.0, 1.0);
                        _image.Opacity = mix;
                        _prevImage.Opacity = 1.0 - mix;
                        if (mix >= 1.0)
                            ClearCrossfade();
                    }
                };
                timer.Tick += _tick;
                timer.Start();
                _timer = timer;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                _ = error;
            }
        }

        /// <summary>
        /// 停止翻帧并回到第一帧（对象留着，下次 <see cref="Start"/> 复用）。
        /// 从未显示过就不画：隐藏 / 折叠态不去白合成 60 帧位图，也不重复触发重绘。
        /// </summary>
        internal void Stop()
        {
            bool wasRunning = _running;
            _running = false;
            StopTimer();
            ClearCrossfade();
            _lastTickTimestamp = 0;
            _phase = 0;
            _frame = 0;
            _rate = _targetRate;
            if (wasRunning && _painted && _image.Visibility == Visibility.Visible && _frames is { Frames.Length: > 0 } activeSet)
                _image.Source = activeSet.Frames[0];
        }

        private void StopTimer()
        {
            if (_timer is null)
                return;
            try
            {
                _timer.Stop();
                if (_tick is not null)
                    _timer.Tick -= _tick;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                _ = error;
            }
            _timer = null;
            _tick = null;
        }

        /// <summary>按当前墨色与动效开关决定通道：允许动效且有帧 → 位图；否则 → 矢量鲸尾（不合成）。</summary>
        private void Paint(int frame)
        {
            if (!Animated)
            {
                ClearCrossfade();
                PaintVector();
                return;
            }

            _frames ??= LoadFrameSet(_form, _ink);
            _painted = true;
            if (_frames is { Frames.Length: > 0 } activeSet)
            {
                _image.Source = activeSet.Frames[Math.Clamp(frame, 0, activeSet.Frames.Length - 1)];
                _image.Visibility = Visibility.Visible;
                _fallback.Visibility = Visibility.Collapsed;
            }
            else
            {
                ClearCrossfade();
                PaintVector();
            }

            if (!_running || _frames is null)
                StopTimer();
        }

        /// <summary>矢量回退：站点同源的 WHALE_PATH，只换 Fill，一个位图都不碰。</summary>
        private void PaintVector()
        {
            _fallback.Data ??= TailGeometry();
            _fallback.Fill = new SolidColorBrush(_ink);
            _fallback.Visibility = _fallback.Data is null ? Visibility.Collapsed : Visibility.Visible;
            _image.Visibility = Visibility.Collapsed;
            _prevImage.Visibility = Visibility.Collapsed;
            _painted = true;
        }
    }
}
