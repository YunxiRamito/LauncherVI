using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI.Ai;

internal enum AiSavedChatRole { User, Assistant }

internal sealed record AiSavedChatMessage(AiSavedChatRole Role, string Text)
{
    internal AiChatMessage ToChatMessage() => new()
    {
        Role = Role == AiSavedChatRole.User ? "user" : "assistant",
        Content = Text
    };
}

internal sealed record AiChatSession(
    Guid Id, AiServiceMode Mode, string Title, bool IsPinned, DateTimeOffset UpdatedAt,
    AiSavedChatMessage[] Messages);

/// <summary>
/// Stores only projected display text. Each provider mode has its own atomic, current-user-protected
/// file. The encrypted mode tag is verified on every read, so even swapped files cannot cross modes.
/// </summary>
internal sealed class AiConversationStore(string directory)
{
    internal const int MaxSessionsPerMode = 24;
    internal const int MaxTurnsPerSession = AiConversationLimits.MaxTurns;
    internal const int MaxCharsPerMessage = 6_000;
    private const int MaxCharsPerSession = 36_000;
    private const int MaxProtectedBytes = 6 * 1024 * 1024;
    private const int FormatVersion = 1;
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Regex NamedSecret = new(
        "(?i)[\"']?(?:authorization|(?:x[-_])?api[-_ ]?key|access[-_ ]?token|refresh[-_ ]?token|password|secret)[\"']?\\s*[:=]\\s*(?:(?:bearer|basic)\\s+)?(?:\"[^\"\\r\\n]*\"|'[^'\\r\\n]*'|[^\\s,;&}]+)",
        RegexOptions.NonBacktracking);

    private sealed record SavedHistory(int Version, AiServiceMode Mode, AiChatSession[] Sessions);

    internal IReadOnlyList<AiChatSession> List(AiServiceMode mode)
    {
        lock (Gate)
            return Read(mode).OrderByDescending(s => s.IsPinned).ThenByDescending(s => s.UpdatedAt).ToArray();
    }

    internal AiChatSession? Find(AiServiceMode mode, Guid id)
    {
        lock (Gate)
            return Read(mode).Find(s => s.Id == id);
    }

    // Only complete user/assistant text pairs are replayable. The saved schema cannot represent tool messages.
    internal static AiSavedChatMessage[] ProjectTurn(IReadOnlyList<AiChatMessage> history, int turnStart, string? knownApiKey)
    {
        if (turnStart < 0 || turnStart >= history.Count - 1 || history[turnStart] is not
            { Role: "user", ToolCalls: null, ToolCallId: null, ToolName: null } user)
            return [];
        if (history[^1] is not { Role: "assistant", ToolCalls: null, ToolCallId: null, ToolName: null } assistant)
            return [];

        string displayReply = StripLauncherActionPayload(assistant.Content);
        for (int i = turnStart + 1; i < history.Count - 1; i++)
        {
            AiChatMessage intermediate = history[i];
            if (intermediate.Role == "tool")
                displayReply = RedactVerbatimToolPayload(displayReply, intermediate.Content);
            else if (intermediate.Role != "assistant")
                return [];

            if (intermediate.ToolCalls is { } calls)
                foreach (AiToolCall call in calls)
                    displayReply = RedactVerbatimToolPayload(displayReply, call.ArgumentsJson);
        }

        string userText = Scrub(user.Content, knownApiKey);
        if (user.Attachments is { Count: > 0 })
        {
            foreach (var file in user.Attachments)
                if (!file.IsImage && AiComposerAttachments.IsLog(file.FileName))
                    displayReply = RedactVerbatimToolPayload(displayReply, file.Text);
            string names = string.Join(", ", user.Attachments.Select(item => Clip(item.FileName, 100)));
            userText += "\n[附件原件未保存在聊天记录；需要继续分析时请重新附加：" + names + "]";
        }
        string assistantText = Scrub(displayReply, knownApiKey);
        return userText.Length == 0 || assistantText.Length == 0
            ? [] : [new(AiSavedChatRole.User, userText), new(AiSavedChatRole.Assistant, assistantText)];
    }

    // A full collection keeps all saved conversations. Explicit deletion frees space for a new one.
    internal bool AppendTurn(AiServiceMode mode, Guid id, AiSavedChatMessage[] turn)
    {
        if (id == Guid.Empty || turn.Length != 2 || !IsValidTranscript(turn))
            throw new ArgumentException("Expected a conversation ID and one complete text turn.");

        lock (Gate)
        {
            List<AiChatSession> sessions = Read(mode);
            int index = sessions.FindIndex(s => s.Id == id);
            if (index < 0 && sessions.Count >= MaxSessionsPerMode)
                return false;

            AiChatSession updated;
            if (index < 0)
            {
                string firstLine = turn[0].Text.Split(['\r', '\n'], 2)[0].Trim();
                string title = Clip(firstLine, 72);
                updated = new(id, mode, title, false, DateTimeOffset.UtcNow, turn);
                sessions.Add(updated);
            }
            else
            {
                AiChatSession previous = sessions[index];
                AiSavedChatMessage[] combined = [.. previous.Messages, .. turn];
                int drop = Math.Max(0, combined.Length - MaxTurnsPerSession * 2);
                int chars = combined.Skip(drop).Sum(m => m.Text.Length);
                while (chars > MaxCharsPerSession)
                {
                    chars -= combined[drop].Text.Length + combined[drop + 1].Text.Length;
                    drop += 2;
                }
                updated = previous with { UpdatedAt = DateTimeOffset.UtcNow, Messages = combined[drop..] };
                sessions[index] = updated;
            }
            Write(mode, sessions);
            return true;
        }
    }

    internal bool SetPinned(AiServiceMode mode, Guid id, bool pinned)
    {
        lock (Gate)
        {
            List<AiChatSession> sessions = Read(mode);
            int index = sessions.FindIndex(s => s.Id == id);
            if (index < 0)
                return false;
            sessions[index] = sessions[index] with { IsPinned = pinned };
            Write(mode, sessions);
            return true;
        }
    }

    internal void Delete(AiServiceMode mode, Guid id)
    {
        lock (Gate)
        {
            List<AiChatSession> sessions = Read(mode);
            if (sessions.RemoveAll(s => s.Id == id) != 0)
                Write(mode, sessions);
        }
    }

    private string GetPath(AiServiceMode mode) => Path.Combine(directory, mode switch
    {
        AiServiceMode.Official => "official.dat",
        AiServiceMode.Custom => "custom.dat",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    });

    private List<AiChatSession> Read(AiServiceMode mode)
    {
        byte[] encrypted;
        try
        {
            using var stream = new FileStream(GetPath(mode), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > MaxProtectedBytes)
                throw new InvalidDataException("Invalid protected conversation history size.");
            encrypted = new byte[stream.Length];
            stream.ReadExactly(encrypted);
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }

        byte[] plaintext = LauncherAiSecretStore.UnprotectBytes(encrypted);
        try
        {
            SavedHistory? history = JsonSerializer.Deserialize<SavedHistory>(plaintext, JsonOptions);
            if (history is not { Version: FormatVersion, Sessions.Length: <= MaxSessionsPerMode }
                || history.Mode != mode
                || history.Sessions.Any(s => s is null || s.Id == Guid.Empty || s.Mode != mode
                    || s.Title is null || s.Title.Length > 72 || !IsValidTranscript(s.Messages))
                || history.Sessions.Select(s => s.Id).Distinct().Count() != history.Sessions.Length)
                throw new InvalidDataException("Invalid or mismatched conversation history.");
            return [.. history.Sessions];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private void Write(AiServiceMode mode, List<AiChatSession> sessions)
    {
        string path = GetPath(mode);
        if (sessions.Count == 0)
        {
            File.Delete(path);
            return;
        }

        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(new SavedHistory(FormatVersion, mode, sessions.ToArray()), JsonOptions);
        byte[] encrypted;
        try { encrypted = LauncherAiSecretStore.ProtectBytes(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        if (encrypted.Length is <= 0 or > MaxProtectedBytes)
            throw new InvalidDataException("Invalid protected conversation history size.");

        Directory.CreateDirectory(directory);
        string stagingPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }
            File.Move(stagingPath, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(stagingPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsValidTranscript(AiSavedChatMessage[]? messages) =>
        messages is { Length: >= 2 and <= MaxTurnsPerSession * 2 }
        && messages.Length % 2 == 0
        && messages.Select((m, i) => m is not null && m.Text is { Length: > 0 and <= MaxCharsPerMessage }
            && m.Role == (i % 2 == 0 ? AiSavedChatRole.User : AiSavedChatRole.Assistant)).All(valid => valid)
        && messages.Sum(m => m.Text.Length) <= MaxCharsPerSession;

    private static string StripLauncherActionPayload(string text)
    {
        const string open = "[[launcher-actions]]";
        const string close = "[[/launcher-actions]]";
        while (text.IndexOf(open, StringComparison.Ordinal) is int start && start >= 0)
        {
            int end = text.IndexOf(close, start + open.Length, StringComparison.Ordinal);
            if (end < 0)
                return text[..start];
            text = text.Remove(start, end + close.Length - start);
        }
        return text;
    }

    private static string RedactVerbatimToolPayload(string text, string payload)
    {
        // Keep final answers, while omitting raw results or arguments copied verbatim into them.
        if (payload.Length >= 16 || (payload.Length > 0 && string.Equals(text.Trim(), payload.Trim(), StringComparison.Ordinal)))
            return text.Replace(payload, "[REDACTED]", StringComparison.Ordinal);
        return text;
    }

    private static string Scrub(string text, string? knownApiKey)
    {
        // A manually pasted, unrecognizable secret may still be present. Keep all saved text protected at rest.
        if (!string.IsNullOrEmpty(knownApiKey))
            text = text.Replace(knownApiKey, "[REDACTED]", StringComparison.Ordinal);
        text = NamedSecret.Replace(text, "[REDACTED]");
        return Clip(AiErrorContextFormatter.SanitizeText(text, MaxCharsPerMessage + 2), MaxCharsPerMessage);
    }

    private static string Clip(string text, int maxChars)
    {
        if (text.Length <= maxChars)
            return text;
        int end = maxChars - 1;
        if (char.IsHighSurrogate(text[end - 1]))
            end--;
        return text[..end] + "…";
    }
}
