using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LauncherVI.Engine;

namespace LauncherVI.Ai;

/// <summary>
/// Keeps a bounded, local watch list for issues the user opened from an AI draft.
/// The launcher never submits an issue and never sends a comment. It only checks
/// public GitHub comment metadata after the user has opened the prefilled form.
/// </summary>
internal static class AiIssueFollowUpStore
{
    private const int FormatVersion = 1;
    private const int MaxWatches = 12;
    private const int MaxPreviewChars = 1200;
    private static readonly string FilePath = Path.Combine(LauncherPaths.DataDir, "ai-issue-followups.json");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
    };

    internal sealed record Watch(
        Guid Id,
        AiServiceMode Mode,
        string ConversationScope,
        Guid ConversationId,
        string Source,
        string Repo,
        string Title,
        string BodyFingerprint,
        DateTimeOffset SubmittedAt,
        int? IssueNumber,
        string? IssueUrl,
        long LastCommentId,
        DateTimeOffset? LastCommentAt,
        string? LatestPreview,
        bool FollowUpEnabled,
        bool Unread,
        DateTimeOffset LastChecked);

    internal sealed record Reply(
        Guid WatchId,
        Guid ConversationId,
        string ConversationScope,
        int IssueNumber,
        string Title,
        string Preview,
        DateTimeOffset CreatedAt);

    private sealed record State(int FormatVersion, Watch[] Watches);

    internal static IReadOnlyList<Watch> List()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(FilePath), Json);
            return state?.FormatVersion == FormatVersion && state.Watches is { Length: > 0 }
                ? state.Watches.Where(IsValid).OrderByDescending(x => x.SubmittedAt).Take(MaxWatches).ToArray()
                : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    internal static Watch TrackGitHub(AiServiceMode mode, string conversationScope, Guid conversationId, string title, string body)
    {
        if (string.IsNullOrWhiteSpace(conversationScope)) throw new ArgumentException("Conversation scope is required.", nameof(conversationScope));
        title = AiReplyPresentation.Limit(AiReplyPresentation.Draft(title).ReplaceLineEndings(" ").Trim(), AiReplyPresentation.TitleLimit);
        body = AiReplyPresentation.Limit(AiReplyPresentation.Draft(body), AiReplyPresentation.BodyLimit);
        if (title.Length < 3) throw new ArgumentException("Issue title is too short.", nameof(title));
        var watches = List().Where(x => !(x.ConversationId == conversationId &&
            x.Title.Equals(title, StringComparison.OrdinalIgnoreCase))).ToList();
        var watch = new Watch(Guid.NewGuid(), mode,
            AiReplyPresentation.Limit(conversationScope, 160), conversationId, "github", "YunxiRamito/LauncherVI", title,
            Fingerprint(title + "\n" + body), DateTimeOffset.UtcNow, null, null, 0, null, null, false, false, DateTimeOffset.MinValue);
        watches.Insert(0, watch);
        Save(watches);
        return watch;
    }

    internal static bool TryParseFollowUpRequest(string text, out string source, out int issueNumber)
    {
        source = "github";
        issueNumber = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        Match match = Regex.Match(text, @"(?:(github|网站|網站|site)\s*)?#\s*(\d{1,7})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out issueNumber) || issueNumber <= 0) return false;
        bool explicitSite = match.Groups[1].Success &&
            (match.Groups[1].Value.StartsWith("网", StringComparison.OrdinalIgnoreCase) ||
             match.Groups[1].Value.Equals("site", StringComparison.OrdinalIgnoreCase));
        if (!explicitSite && !Regex.IsMatch(text, "(?:跟进|跟進|follow|追踪|追蹤)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return false;
        if (explicitSite) source = "site";
        return true;
    }

    internal static Watch? TrackKnownIssue(AiServiceMode mode, string conversationScope, Guid conversationId,
        string source, int issueNumber, string title = "")
    {
        if (source is not ("github" or "site") || issueNumber is <= 0 or > 9_999_999 || string.IsNullOrWhiteSpace(conversationScope)) return null;
        title = AiReplyPresentation.Limit(AiReplyPresentation.Draft(title).ReplaceLineEndings(" ").Trim(), AiReplyPresentation.TitleLimit);
        if (title.Length == 0) title = $"Issue #{issueNumber}";
        var watches = List().Where(x => !(x.ConversationId == conversationId && x.Source == source && x.IssueNumber == issueNumber)).ToList();
        string repo = source == "github" ? "YunxiRamito/LauncherVI" : "";
        string? url = source == "github" ? $"https://github.com/YunxiRamito/LauncherVI/issues/{issueNumber}" : null;
        var watch = new Watch(Guid.NewGuid(), mode, AiReplyPresentation.Limit(conversationScope, 160), conversationId,
            source, repo, title, "", DateTimeOffset.UtcNow, issueNumber, url, 0, null, null, true, false, DateTimeOffset.MinValue);
        watches.Insert(0, watch);
        Save(watches);
        return watch;
    }

    internal static bool Cancel(Guid id)
    {
        var watches = List().ToList();
        int index = watches.FindIndex(x => x.Id == id);
        if (index < 0) return false;
        watches[index] = watches[index] with { FollowUpEnabled = false, Unread = false };
        Save(watches);
        return true;
    }

    internal static bool SetFollowUp(Guid id, bool enabled, bool markRead = true)
    {
        var watches = List().ToList();
        int index = watches.FindIndex(x => x.Id == id);
        if (index < 0) return false;
        var current = watches[index];
        watches[index] = current with { FollowUpEnabled = enabled, Unread = markRead ? false : current.Unread };
        Save(watches);
        return true;
    }

    internal static bool MarkRead(Guid id)
    {
        var watches = List().ToList();
        int index = watches.FindIndex(x => x.Id == id);
        if (index < 0 || !watches[index].Unread) return index >= 0;
        watches[index] = watches[index] with { Unread = false };
        Save(watches);
        return true;
    }

    internal static async Task<IReadOnlyList<Reply>> CheckAsync(CancellationToken cancellation)
    {
        var watches = List().ToList();
        if (watches.Count == 0) return [];
        var replies = new List<Reply>();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        for (int i = 0; i < watches.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var watch = watches[i];
            if (!watch.FollowUpEnabled || watch.Source is not ("github" or "site") ||
                watch.Source == "github" && !watch.Repo.Equals("YunxiRamito/LauncherVI", StringComparison.OrdinalIgnoreCase) ||
                now - watch.LastChecked < TimeSpan.FromMinutes(20)) continue;
            try
            {
                var found = watch.IssueNumber is > 0
                    ? (watch.IssueNumber.Value, watch.IssueUrl)
                    : await FindIssueAsync(watch, cancellation).ConfigureAwait(false);
                int issueNumber = found.Item1;
                if (issueNumber <= 0)
                {
                    watches[i] = watch with { LastChecked = now };
                    continue;
                }
                JsonNode? comments = watch.Source == "github"
                    ? await GithubApi.GetAsync($"/repos/{watch.Repo}/issues/{issueNumber}/comments?per_page=100", "", cancellation).ConfigureAwait(false)
                    : await ReadSiteCommentsAsync(issueNumber, cancellation).ConfigureAwait(false);
                var newComments = ReadNewComments(comments, watch).OrderBy(x => x.CreatedAt).ToArray();
                var updated = watch with { IssueNumber = issueNumber, IssueUrl = found.Item2, LastChecked = now };
                if (newComments.Length > 0)
                {
                    var latest = newComments[^1];
                    updated = updated with
                    {
                        LastCommentId = latest.Id,
                        LastCommentAt = latest.CreatedAt,
                        LatestPreview = latest.Preview,
                        Unread = true
                    };
                    replies.Add(new Reply(watch.Id, watch.ConversationId, watch.ConversationScope, issueNumber,
                        watch.Title, latest.Preview, latest.CreatedAt));
                }
                watches[i] = updated;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException)
            {
                watches[i] = watch with { LastChecked = now };
            }
        }
        Save(watches);
        return replies;
    }

    internal static string Fingerprint(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..24].ToLowerInvariant();

    internal static IReadOnlyList<(long Id, DateTimeOffset CreatedAt, string Preview)> ReadNewComments(JsonNode? comments, Watch watch)
    {
        JsonArray? rows = comments as JsonArray ?? (comments as JsonObject)?["comments"] as JsonArray;
        if (rows is null) return [];
        var result = new List<(long, DateTimeOffset, string)>();
        foreach (JsonNode? row in rows)
        {
            try
            {
                if (row is not JsonObject item) continue;
                long id = 0;
                if (item["id"] is JsonValue idValue)
                {
                    if (!idValue.TryGetValue(out id) && idValue.TryGetValue<string>(out string? textId) && textId.Length > 0)
                        id = BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes(textId)), 0) & long.MaxValue;
                }
                if (id <= 0) continue;
                if (!DateTimeOffset.TryParse(item["created_at"]?.GetValue<string>(), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out DateTimeOffset created) &&
                    !DateTimeOffset.TryParse(item["createdAt"]?.GetValue<string>(), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out created)) continue;
                if (created <= watch.SubmittedAt || watch.LastCommentAt is { } last && created <= last) continue;
                string preview = AiReplyPresentation.NotificationPreview(item["body"]?.GetValue<string>() ?? string.Empty);
                if (preview.Length == 0) continue;
                result.Add((id, created, preview[..Math.Min(preview.Length, MaxPreviewChars)]));
            }
            catch (Exception error) when (error is InvalidOperationException or FormatException or ArgumentException)
            {
                // Treat malformed public comments as untrusted external data.
            }
        }
        return result;
    }

    private static async Task<(int Number, string? Url)> FindIssueAsync(Watch watch, CancellationToken cancellation)
    {
        string escapedTitle = watch.Title
            .Replace("\\", " ", StringComparison.Ordinal)
            .Replace("\"", " ", StringComparison.Ordinal);
        string query = $"repo:{watch.Repo} in:title \"{escapedTitle}\"";
        JsonNode? result = await GithubApi.GetAsync($"/search/issues?q={Uri.EscapeDataString(query)}&per_page=10&sort=created&order=desc", "", cancellation).ConfigureAwait(false);
        if (result?["items"] is not JsonArray items) return (0, null);
        foreach (JsonNode? node in items)
        {
            if (node is not JsonObject item || item["number"]?.GetValue<int>() is not int number || number <= 0) continue;
            if (item["pull_request"] is not null) continue;
            if (!string.Equals(item["title"]?.GetValue<string>(), watch.Title, StringComparison.Ordinal)) continue;
            if (!DateTimeOffset.TryParse(item["created_at"]?.GetValue<string>(), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out DateTimeOffset created) || created < watch.SubmittedAt.AddMinutes(-10)) continue;
            string? url = item["html_url"]?.GetValue<string>();
            if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) ||
                !parsed.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                parsed.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is not ["YunxiRamito", "LauncherVI", "issues", var issue]) continue;
            return (number, $"https://github.com/YunxiRamito/LauncherVI/issues/{issue}");
        }
        return (0, null);
    }

    private static async Task<JsonNode?> ReadSiteCommentsAsync(int issueNumber, CancellationToken cancellation)
    {
        if (issueNumber is <= 0 or > 9_999_999) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await LauncherHttpAccess.Client.GetAsync(
            new Uri($"https://vi.ramirinko.top/api/qa/issues/{issueNumber}"),
            HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"QA 返回 HTTP {(int)response.StatusCode}");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        return await JsonNode.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
    }

    private static bool IsValid(Watch watch) => watch.Id != Guid.Empty && watch.ConversationId != Guid.Empty &&
        watch.ConversationScope.Length is > 0 and <= 160 && watch.Source is ("github" or "site") &&
        (watch.Source != "github" || watch.Repo == "YunxiRamito/LauncherVI") &&
        watch.Title.Length is >= 3 and <= AiReplyPresentation.TitleLimit && watch.SubmittedAt > DateTimeOffset.UnixEpoch;

    private static void Save(IEnumerable<Watch> watches)
    {
        try
        {
            var state = new State(FormatVersion, watches.Where(IsValid).OrderByDescending(x => x.SubmittedAt).Take(MaxWatches).ToArray());
            LauncherPaths.WriteAllTextAtomic(FilePath, JsonSerializer.Serialize(state, Json));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("ai-issue-followup", error.GetType().Name);
        }
    }
}
