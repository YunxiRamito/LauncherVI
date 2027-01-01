using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// 落盘的登录状态：令牌可能为空（旧部署只回资料），资料本身也要留着。
/// <para>
/// <see cref="ExpiresAt"/> 是令牌的到期时刻（UTC）。有站点下发的 <c>expiresIn</c> 时按它算，
/// 拿不到就按"登录时刻 + 12 小时"估算（站点 <c>_launcher-auth.js</c> 里
/// <c>LAUNCHER_TOKEN_TTL_MS = 12 * 60 * 60_000</c>）。旧版会话文件没有这一项，
/// 反序列化后是 <c>null</c>，调用方按"未知有效期"处理。
/// </para>
/// </summary>
internal sealed record LauncherStoredSession(
    string? Token,
    LauncherAccount Profile,
    DateTimeOffset? ExpiresAt = null,
    string? TokenClearedReason = null);

/// <summary>
/// A login has a stable identity, even when refreshed. Each token change creates a
/// new immutable snapshot, so a late rejection cannot clear a newer credential.
/// Never hold the gate during HTTP. All memory and local file commits use it.
/// </summary>
internal sealed class LauncherSessionState(Action<LauncherStoredSession?> persist)
{
    internal sealed class Snapshot(long uid, string? token, DateTimeOffset? expiresAt, object? login = null)
    {
        internal long Uid { get; } = uid;
        internal string? Token { get; } = string.IsNullOrWhiteSpace(token) ? null : token;
        internal DateTimeOffset? ExpiresAt { get; } = string.IsNullOrWhiteSpace(token) ? null : expiresAt;
        internal object Login { get; } = login ?? new object();
        internal bool SameLogin(Snapshot other) => ReferenceEquals(Login, other.Login);
    }

    private readonly object _gate = new();
    private Snapshot _current = new(0, null, null);
    internal Snapshot Current => Volatile.Read(ref _current);

    // A request may follow a refreshed token on the same login, never a new
    // identity, even if the user signed back into exactly the same UID.
    internal string? TokenFor(Snapshot login)
    {
        var current = Current;
        return login.SameLogin(current) ? current.Token : null;
    }

    internal Snapshot? Activate(Snapshot expected, LauncherStoredSession stored, bool restoring)
    {
        lock (_gate)
        {
            if (!expected.SameLogin(_current)) return null;
            var next = new Snapshot(stored.Profile.Uid, stored.Token, stored.ExpiresAt);
            Volatile.Write(ref _current, next);
            if (!restoring) persist(stored);
            return next;
        }
    }

    internal bool TryRenew(Snapshot expected, LauncherAccount profile, string token, DateTimeOffset expiresAt)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected) || expected.Token is null || expected.Uid != profile.Uid)
                return false;
            Volatile.Write(ref _current, new Snapshot(profile.Uid, token, expiresAt, expected.Login));
            persist(new LauncherStoredSession(token, profile, expiresAt));
            return true;
        }
    }

    internal bool TryExpire(Snapshot expected, LauncherAccount profile, string reason) =>
        ExpireSnapshot(expected, profile, reason) != null;

    internal Snapshot? ExpireSnapshot(Snapshot expected, LauncherAccount profile, string reason)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected) || expected.Uid != profile.Uid) return null;
            var cleared = new Snapshot(0, null, null);
            Volatile.Write(ref _current, cleared);
            persist(new LauncherStoredSession(null, profile, null, reason));
            return cleared;
        }
    }

    internal string? SignOut(Snapshot expected)
    {
        lock (_gate)
        {
            if (!expected.SameLogin(_current)) return null;
            string? token = _current.Token;
            Volatile.Write(ref _current, new Snapshot(0, null, null));
            persist(null);
            return token;
        }
    }
}

/// <summary>
/// 登录状态的本地保存。
/// <para>
/// 以前账号只活在一个静态字段里，关掉启动器就没了；关闭时还会主动 revoke，
/// 所以每次重启（含每次构建后重启）都会退回游客。这里把令牌与账号资料用
/// DPAPI（当前用户）加密后落盘，下次启动直接续用；只有显式「退出登录」才删。
/// </para>
/// <para>
/// 令牌失效或被站点撤掉时只清令牌、**不清资料**：昵称 / 头像 / 徽章留着，
/// 账号页可以说明"需要重新登录"，而不是让用户连自己上次登的是谁都看不到。
/// </para>
/// </summary>
internal static class LauncherAccountSession
{
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("LauncherVI.AccountSession.v1");

    // 站点 `_launcher-auth.js` 的 LAUNCHER_REFRESH_GRACE_MS：令牌过期后 7 天内仍可静默续期。
    internal static readonly TimeSpan RefreshGracePeriod = TimeSpan.FromDays(7);

    /// <summary>
    /// 判断令牌是否仍处在服务端 7 天静默续期宽限期内（未知到期时刻按宽限内处理，交由服务端权威判定）。
    /// </summary>
    internal static bool IsTokenWithinRefreshGrace(DateTimeOffset? expiresAt, DateTimeOffset nowUtc) =>
        expiresAt is null || (expiresAt.Value - nowUtc) >= -RefreshGracePeriod;

    /// <summary>
    /// 启动恢复阶段是否保留当前登录态与本地令牌：
    /// 仅在续期成功，或遭遇临时网络异常且令牌仍处于 7 天可续期宽限期内时保留；
    /// 服务端明确拒绝（401/403/404/405）或已超过 7 天宽限期则不再保留。
    /// </summary>
    internal static bool ShouldKeepSessionOnRestore(
        LauncherRenewalOutcome outcome,
        bool hasToken,
        DateTimeOffset? expiresAt,
        DateTimeOffset nowUtc) =>
        outcome == LauncherRenewalOutcome.Renewed
        || (outcome == LauncherRenewalOutcome.TransientFailure
            && hasToken
            && IsTokenWithinRefreshGrace(expiresAt, nowUtc));

    internal static string DescribeMissingTokenLog(string? clearedReason) =>
        clearedReason is "rejected" or "expired"
            ? "上次登录令牌已失效，已保留账号资料，请重新授权登录"
            : "账号会话里没有令牌，需要重新登录后才能带身份";

    private static string FilePath => Path.Combine(LauncherPaths.DataDir, "account-session.bin");

    internal static string BackupPathFor(string primaryPath) => primaryPath + ".bak";

    internal static LauncherStoredSession? Load() => LoadFrom(FilePath);

    internal static LauncherStoredSession? LoadFrom(string primaryPath)
    {
        if (TryLoadFile(primaryPath) is { } primary)
            return primary;

        string backupPath = BackupPathFor(primaryPath);
        if (File.Exists(backupPath) && TryLoadFile(backupPath) is { } backup)
        {
            LauncherLog.Write("account", "主会话文件读取失败，已从 account-session.bak 恢复");
            return backup;
        }
        return null;
    }

    private static LauncherStoredSession? TryLoadFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            byte[] prot = File.ReadAllBytes(path);
            if (prot.Length is 0 or > 64 * 1024)
                return null;
            byte[] plain = Unprotect(prot);
            var stored = JsonSerializer.Deserialize<LauncherStoredSession>(plain, LauncherData.Json);
            if (stored?.Profile is null || string.IsNullOrWhiteSpace(stored.Profile.Username))
                return null;
            return stored;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or CryptographicException or NotSupportedException)
        {
            return null;
        }
    }

    internal static void Save(string? token, LauncherAccount profile, DateTimeOffset? expiresAt = null,
        string? tokenClearedReason = null) =>
        SaveTo(FilePath, token, profile, expiresAt, tokenClearedReason);

    internal static void SaveTo(string primaryPath, string? token, LauncherAccount profile,
        DateTimeOffset? expiresAt = null, string? tokenClearedReason = null)
    {
        try
        {
            string? dir = Path.GetDirectoryName(primaryPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(
                new LauncherStoredSession(token, profile, expiresAt, tokenClearedReason),
                LauncherData.Json);
            byte[] prot = Protect(plain);
            WriteAtomic(primaryPath, prot);

            // 仅在写入有效令牌时同步更新备份副本；清令牌时不覆盖 .bak，避免瞬态故障或文件损坏丢失最后一次有效会话。
            if (!string.IsNullOrWhiteSpace(token))
                WriteAtomic(BackupPathFor(primaryPath), prot);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException
                                          or NotSupportedException)
        {
            LauncherLog.Write("account", $"登录状态保存失败：{error.Message}");
        }
    }

    private static void WriteAtomic(string destinationPath, byte[] bytes)
    {
        string temporary = destinationPath + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, destinationPath, overwrite: true);
    }

    internal static void Clear() => ClearAt(FilePath);

    internal static void ClearAt(string primaryPath)
    {
        TryDeleteFile(primaryPath);
        TryDeleteFile(BackupPathFor(primaryPath));
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("account", $"登录状态清除失败：{error.Message}");
        }
    }

    // ---------------- DPAPI（当前用户） ----------------

    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr handle);

    private static byte[] Protect(byte[] plain) => Transform(plain, protect: true);

    private static byte[] Unprotect(byte[] prot) => Transform(prot, protect: false);

    private static byte[] Transform(byte[] input, bool protect)
    {
        var source = new DataBlob();
        var entropy = new DataBlob();
        IntPtr sourcePtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        IntPtr outputPtr = IntPtr.Zero;
        try
        {
            sourcePtr = Marshal.AllocHGlobal(input.Length);
            Marshal.Copy(input, 0, sourcePtr, input.Length);
            source.Size = input.Length;
            source.Data = sourcePtr;

            entropyPtr = Marshal.AllocHGlobal(Entropy.Length);
            Marshal.Copy(Entropy, 0, entropyPtr, Entropy.Length);
            entropy.Size = Entropy.Length;
            entropy.Data = entropyPtr;

            bool ok = protect
                ? CryptProtectData(ref source, "LauncherVI account session", ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out DataBlob output)
                : CryptUnprotectData(ref source, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output);
            outputPtr = output.Data;
            if (!ok)
                throw new CryptographicException(Marshal.GetLastWin32Error());

            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            if (outputPtr != IntPtr.Zero)
                LocalFree(outputPtr);
            if (sourcePtr != IntPtr.Zero)
                Marshal.FreeHGlobal(sourcePtr);
            if (entropyPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(entropyPtr);
        }
    }
}
