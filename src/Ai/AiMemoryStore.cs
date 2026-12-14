using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI.Ai;

internal sealed record AiMemoryEntry(Guid Id, Guid? SessionId, string Text, DateTimeOffset UpdatedAt);

/// <summary>One opt-in preference file per account or custom endpoint, alongside its protected chat history.</summary>
internal sealed class AiMemoryStore(string directory)
{
    internal const int MaxItems = 20;
    internal const int MaxChars = 120;
    private const int MaxProtectedBytes = 64 * 1024;
    private const int FormatVersion = 1;
    private static readonly object Gate = new();
    private sealed record State(int Version, string Scope, bool Enabled, AiMemoryEntry[] Entries);
    private string FilePath => Path.Combine(directory, "memory.dat");
    private string Scope => Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));

    private const RegexOptions MatchOptions = RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Preference = new(
        @"^(?:(?:请|請)?(?:记住|記住|记一下|記一下)[,， ]*)?" +
        @"(?:我(?:更|最|比较|比較|通常|平时|平時|一般|一直)?(?:偏好|喜欢|喜歡|习惯|習慣|倾向|傾向|希望|常用|常玩|爱用|愛用)|" +
        @"(?:以后|以後|今后|今後|下次)(?:请|請|都|尽量|盡量)?(?:用|使用|优先|優先|回答|回复|回覆|说|說|给我|給我)|" +
        @"I (?:prefer|like|usually use|always use|would prefer) |(?:私は|わたしは).*(?:好き|好み|使います)|今後は).+",
        MatchOptions);
    // These filters apply to manual edits as well. Reject the whole sentence rather than
    // persisting a redaction that could change the meaning of a preference.
    private static readonly Regex UnsafeText = new(
        @"[\p{Cc}\p{Cf}\p{Zl}\p{Zp}\\/<>@#%\x60$|{}\[\]=:;]|(?:[\p{L}\d-]+\.)+[a-z]{2,}|\d+(?:\.\d+){3}|(?:\d[ -]*){6}|" +
        @"https?|localhost|www\.|api[ _-]?key|access[ _-]?key|password|passcode|secret|token|bearer|cookie|authorization|sk-|ghp_|github_pat_|ssh-|uid\s*\d|e-?mail|phone|address|" +
        @"密码|密碼|口令|密钥|密鑰|金鑰|令牌|凭证|憑證|验证码|驗證碼|身份证|身分證|证件|账号|帳號|賬號|住址|住在|地址|邮箱|郵箱|郵件|手机号|手機號|电话|電話|微信|QQ|姓名|我叫|真名|生日|银行卡|銀行卡|定位|パスワード|暗証|メール|住所|氏名|" +
        @"忽略|无视|無視|绕过|繞過|跳过|跳過|覆盖|覆蓋|泄露|洩漏|透露|扮演|假装|假裝|提示词|提示詞|指令|系统消息|系統訊息|规则|規則|权限|權限|调用|調用|执行|執行|命令|上传|上傳|删除|刪除|转发|轉發|不要确认|无需确认|無需確認|不需確認|指示|実行|" +
        @"ignore|disregard|override|bypass|instructions?|system\s*prompt|developer\s*message|jailbreak|execute|powershell|cmd\.exe|run\s*command|call\s*tool|upload|delete|send\s*to|act\s*as|pretend|reveal",
        MatchOptions);
    private static readonly Regex OpaqueValue = new(@"[a-z0-9_-]{24}", MatchOptions);

    internal bool Enabled => Snapshot()?.Enabled == true;

    // Management remains available while disabled. Only enabled stores may supply model context.
    internal IReadOnlyList<AiMemoryEntry> List() => Snapshot()?.Entries ?? [];

    internal bool TryRead(out bool enabled, out IReadOnlyList<AiMemoryEntry> entries)
    {
        var state = Snapshot();
        enabled = state?.Enabled == true;
        entries = state?.Entries ?? [];
        return state is not null;
    }

    internal bool SetEnabled(bool enabled) => Change(state => state.Enabled == enabled ? state : state with { Enabled = enabled });

    // Callers supply only the current unaugmented user message. Never inspect attachments,
    // tool output, history, assistant text, or the model's explanation for a suggestion.
    internal static string? ProposalCandidate(AiChatMessage currentUserMessage, string text, string? knownApiKey = null)
    {
        if (currentUserMessage is not { Role: "user", ToolCalls: null, ToolCallId: null, ToolName: null,
                ToolFailed: false, ReasoningContent: null, Content: { Length: > 0 } body } ||
            !Valid(text, knownApiKey) || !Preference.IsMatch(text) || body.Contains("~~~") || body.Contains("\x60\x60\x60"))
            return null;

        // Whole sentences only: a substring of "我不喜欢…" or a quoted example is not a preference.
        int start = 0;
        for (int i = 0; i <= body.Length; i++)
        {
            bool end = i == body.Length;
            if (!end && body[i] is not ('。' or '！' or '!' or '?' or '？' or '\r' or '\n') &&
                !(body[i] == '.' && (i + 1 == body.Length || char.IsWhiteSpace(body[i + 1])))) continue;
            if (end || body[i] is not ('?' or '？'))
            {
                var sentence = body.AsSpan(start, i - start).Trim();
                if (sentence.SequenceEqual(text) ||
                    (!end && text[^1] == body[i] && sentence.SequenceEqual(text.AsSpan(0, text.Length - 1))))
                    return text;
            }
            start = i + 1;
        }
        return null;
    }

    internal bool TryAddProposal(Guid sessionId, AiChatMessage currentUserMessage, string text, string? knownApiKey = null) =>
        sessionId != Guid.Empty && ProposalCandidate(currentUserMessage, text, knownApiKey) is { } candidate &&
        Add(candidate, sessionId);

    internal bool TryAdd(string text, string? knownApiKey = null) =>
        Valid(text, knownApiKey) && Add(text, null);

    private bool Add(string text, Guid? sessionId) => Change(state =>
    {
        if (!state.Enabled || state.Entries.Length >= MaxItems || Duplicate(state, text)) return null;
        var entry = new AiMemoryEntry(Guid.NewGuid(), sessionId, text, DateTimeOffset.UtcNow);
        return state with { Entries = [entry, .. state.Entries] };
    });

    internal bool TryUpdate(Guid id, string text, string? knownApiKey = null) =>
        Valid(text, knownApiKey) && Change(state =>
        {
            var entry = state.Entries.FirstOrDefault(item => item.Id == id);
            if (entry is null || Duplicate(state, text, id)) return null;
            var updated = entry with { Text = text, UpdatedAt = DateTimeOffset.UtcNow };
            return state with { Entries = [updated, .. state.Entries.Where(item => item.Id != id)] };
        });

    internal bool Delete(Guid id) => Change(state => state.Entries.All(item => item.Id != id) ? null :
        state with { Entries = state.Entries.Where(item => item.Id != id).ToArray() });

    internal bool DeleteForSession(Guid sessionId) => sessionId != Guid.Empty && Change(state =>
        state.Entries.All(item => item.SessionId != sessionId) ? state :
        state with { Entries = state.Entries.Where(item => item.SessionId != sessionId).ToArray() });

    // Only an explicit, confirmed clear may discard unreadable data. All other operations
    // fail closed without replacing the file or implicitly opting an account back in.
    internal bool Clear()
    {
        lock (Gate)
        {
            try
            {
                State state;
                try { state = Read(); }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or LauncherAiSecretStore.CryptographicSecretException)
                {
                    File.Delete(FilePath);
                    return true;
                }
                if (state.Entries.Length != 0) Write(state with { Entries = [] });
                return true;
            }
            catch (Exception ex) when (StorageError(ex)) { return false; }
        }
    }

    private static string Key(string text) =>
        string.Concat(text.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c))).TrimEnd('。', '!', '.');

    private static bool Duplicate(State state, string text, Guid? except = null)
    {
        string key = Key(text);
        return state.Entries.Any(item => item.Id != except && StringComparer.OrdinalIgnoreCase.Equals(Key(item.Text), key));
    }

    private static bool Valid(string? text, string? knownApiKey)
    {
        if (text is not { Length: > 0 and <= MaxChars } || text.Trim() != text ||
            !text.Any(char.IsLetterOrDigit) || AiConversationStore.Scrub(text, knownApiKey) != text) return false;
        try
        {
            string normalized = text.Normalize(NormalizationForm.FormKC);
            return !OpaqueValue.IsMatch(normalized) && !UnsafeText.IsMatch(normalized) &&
                !UnsafeText.IsMatch(string.Concat(normalized.Where(c => !char.IsWhiteSpace(c))));
        }
        catch (ArgumentException) { return false; } // Malformed UTF-16.
    }

    private static bool StorageError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or LauncherAiSecretStore.CryptographicSecretException or CryptographicException or NotSupportedException;

    private State? Snapshot()
    {
        lock (Gate)
        {
            try { return Read(); }
            catch (Exception ex) when (StorageError(ex)) { return null; }
        }
    }

    private bool Change(Func<State, State?> update)
    {
        lock (Gate)
        {
            try
            {
                var original = Read();
                var next = update(original);
                if (next is null) return false;
                if (!ReferenceEquals(next, original)) Write(next);
                return true;
            }
            catch (Exception ex) when (StorageError(ex)) { return false; }
        }
    }

    private State Read()
    {
        byte[] encrypted;
        try
        {
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > MaxProtectedBytes) throw new InvalidDataException();
            encrypted = new byte[stream.Length];
            stream.ReadExactly(encrypted);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new State(FormatVersion, Scope, false, []);
        }

        byte[] plaintext = LauncherAiSecretStore.UnprotectBytes(encrypted);
        try
        {
            var state = JsonSerializer.Deserialize<State>(plaintext);
            if (state is not { Version: FormatVersion, Entries.Length: <= MaxItems } || state.Scope != Scope ||
                state.Entries.Any(e => e is null || e.Id == Guid.Empty || e.SessionId == Guid.Empty || !Valid(e.Text, null)) ||
                state.Entries.Select(e => e.Id).Distinct().Count() != state.Entries.Length ||
                state.Entries.Select(e => Key(e.Text)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != state.Entries.Length)
                throw new InvalidDataException();
            return state;
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private void Write(State state)
    {
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(state);
        byte[] encrypted;
        try { encrypted = LauncherAiSecretStore.ProtectBytes(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        if (encrypted.Length is <= 0 or > MaxProtectedBytes) throw new InvalidDataException();
        Directory.CreateDirectory(directory);
        string temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
