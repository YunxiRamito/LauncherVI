using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Engine;

namespace LauncherVI.Ai;

/// <summary>
/// HTTP + SSE streaming client for Official Launcher AI (哦鲸鲸),
/// BYOK providers (OpenAI-compatible / Anthropic / Google Gemini),
/// and Website Public Read-Only Remote MCP (<c>/mcp</c>).
/// Always respects <see cref="LauncherConnectionHttp"/> proxy settings.
/// </summary>
internal static class AiProtocolClient
{
    private const string PrimarySiteOrigin = "https://vi.ramirinko.top";

    private static readonly JsonSerializerOptions RelaxedJson = new(JsonSerializerOptions.Default)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly object ClientGate = new();
    private static HttpClient? _httpClient;
    private static string _httpSignature = string.Empty;

    /// <summary>Optional hook wired by MainWindow to silently renew an expired Bearer token once on HTTP 401.</summary>
    internal static Func<LauncherSessionState.Snapshot, CancellationToken, Task<bool>>? TryRenewTokenAsync { get; set; }

    private static HttpClient GetHttpClient()
    {
        var conn = LauncherConnectionRuntime.Settings;
        var (mode, address) = conn.ProxyFor(LauncherNetworkScope.PublicWebsite);
        string sig = $"{mode}|{address}";
        lock (ClientGate)
        {
            if (_httpClient is null || !string.Equals(_httpSignature, sig, StringComparison.Ordinal))
            {
                var handler = LauncherConnectionHttp.CreateHandler(conn, LauncherNetworkScope.PublicWebsite);
                handler.AllowAutoRedirect = false;
                handler.ConnectTimeout = TimeSpan.FromSeconds(15);
                var client = new HttpClient(OnlineOperation.Guard(handler)) { Timeout = Timeout.InfiniteTimeSpan };
                client.DefaultRequestHeaders.UserAgent.ParseAdd(LauncherNet.UserAgent);
                _httpClient = client;
                _httpSignature = sig;
            }
            return _httpClient;
        }
    }

    private static IReadOnlyList<Uri> ResolveOfficialOrigins()
    {
        var site = LauncherConnectionRuntime.SiteRouteDecision;
        var primary = LauncherData.ServiceOrigin("LAUNCHER_SITE_ORIGIN", PrimarySiteOrigin);
        return AiOfficialOriginPolicy.Resolve(
            LauncherOnlineStatus.AccountsDisabled || site.EffectiveSource == LauncherSiteSource.IpDirect,
            !site.Automatic && site.EffectiveSource == LauncherSiteSource.ViCc,
            LauncherSiteRoutes.Get(LauncherSiteSource.ViCc).SiteOrigin,
            LauncherSiteRoutes.OrderedSiteOrigins(primary), Environment.GetEnvironmentVariable("LAUNCHER_AI_ORIGIN"));
    }


    internal sealed record AiSkillBundleManifest(
        int SchemaVersion,
        string BundleId,
        string Version,
        string Sha256,
        long Size,
        string DownloadPath,
        IReadOnlyList<AiSkillBundleManifestEntry> Skills);

    internal sealed record AiSkillBundleManifestEntry(string Id, string Path);

    internal static async Task<(AiSkillBundleManifest? Manifest, string? ETag)> GetOfficialSkillManifestAsync(string? etag, CancellationToken ct)
    {
        using var online = new OnlineOperation(OnlineFeature.Ai, ct);
        Exception? lastError = null;
        foreach (Uri origin in ResolveOfficialOrigins())
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "/api/qa/skills/manifest.json"));
                if (!string.IsNullOrWhiteSpace(etag))
                    request.Headers.TryAddWithoutValidation("If-None-Match", etag);
                using HttpResponseMessage response = await GetHttpClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
                    return (null, etag);
                if (!response.IsSuccessStatusCode)
                {
                    lastError = new HttpRequestException($"Skill manifest returned {(int)response.StatusCode}.");
                    continue;
                }
                byte[] manifestBytes = await ReadBoundedContentAsync(response.Content, 64 * 1024, ct).ConfigureAwait(false);
                JsonObject body = JsonNode.Parse(manifestBytes) as JsonObject
                    ?? throw new InvalidDataException("Skill manifest was not an object.");
                JsonObject bundle = body["bundle"] as JsonObject ?? throw new InvalidDataException("Skill manifest has no bundle.");
                string downloadPath = bundle["downloadPath"]?.GetValue<string>() ?? throw new InvalidDataException("Skill manifest has no download path.");
                if (!string.Equals(downloadPath, "/api/qa/skills/launcher-vi-skills.zip", StringComparison.Ordinal))
                    throw new InvalidDataException("Skill manifest download path is invalid.");
                var skills = new List<AiSkillBundleManifestEntry>();
                if (body["skills"] is JsonArray skillArray)
                    foreach (JsonNode? item in skillArray)
                        if (item is JsonObject obj && obj["id"]?.GetValue<string>() is string id && obj["path"]?.GetValue<string>() is string path)
                            skills.Add(new AiSkillBundleManifestEntry(id, path));
                return (new AiSkillBundleManifest(
                    body["schemaVersion"]?.GetValue<int>() ?? 0,
                    bundle["id"]?.GetValue<string>() ?? string.Empty,
                    bundle["version"]?.GetValue<string>() ?? string.Empty,
                    bundle["sha256"]?.GetValue<string>() ?? string.Empty,
                    bundle["size"]?.GetValue<long>() ?? 0,
                    downloadPath,
                    skills), response.Headers.ETag?.Tag);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or InvalidOperationException or FormatException or ArgumentException)
            {
                lastError = ex;
            }
        }
        throw lastError ?? new HttpRequestException("Unable to fetch the official Skill manifest.");
    }

    internal static async Task<byte[]> DownloadOfficialSkillBundleAsync(AiSkillBundleManifest manifest, CancellationToken ct)
    {
        using var online = new OnlineOperation(OnlineFeature.Ai, ct);
        Exception? lastError = null;
        foreach (Uri origin in ResolveOfficialOrigins())
        {
            try
            {
                using var response = await GetHttpClient().GetAsync(new Uri(origin, manifest.DownloadPath), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (manifest.Size is <= 0 or > 1_048_576) throw new InvalidDataException("Skill bundle is too large.");
                byte[] bytes = await ReadBoundedContentAsync(response.Content, (int)manifest.Size, ct).ConfigureAwait(false);
                if (bytes.LongLength != manifest.Size) throw new InvalidDataException("Skill bundle size does not match its manifest.");
                return bytes;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
            {
                lastError = ex;
            }
        }
        throw lastError ?? new HttpRequestException("Unable to download the official Skill bundle.");
    }

    private static async Task<byte[]> ReadBoundedContentAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is long declared && declared > maxBytes)
            throw new InvalidDataException("Remote response exceeds its permitted size.");
        await using Stream input = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream(Math.Min(maxBytes, 16 * 1024));
        byte[] chunk = new byte[16 * 1024];
        while (true)
        {
            int read = await input.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > maxBytes)
                throw new InvalidDataException("Remote response exceeds its permitted size.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    // ── Official AI (哦鲸鲸) ───────────────────────────────────────────────

    // Best-effort lifecycle metadata only. Never renew credentials, retry or submit model input.
    internal static async Task<bool> ReportTurnAsync(AiTurnRecovery turn, string status, bool offered = false,
        Task<bool>? afterCompletion = null)
    {
        try
        {
            if (LauncherOnlineStatus.AccountsDisabled || LauncherOnlineStatus.ManualOffline ||
                LauncherAuth.AccessToken is not { Length: > 0 } token || ResolveOfficialOrigins().FirstOrDefault() is not { } origin)
                return false;
            // A fast click can otherwise reach the server before it commits the
            // completed turn. Do not carry a delayed post across account changes.
            if (afterCompletion is not null)
            {
                await afterCompletion.ConfigureAwait(false);
                if (LauncherOnlineStatus.AccountsDisabled || LauncherOnlineStatus.ManualOffline ||
                    LauncherAuth.AccessToken != token) return false;
            }
            var payload = new JsonObject
            {
                ["sessionId"] = turn.SessionId, ["operationId"] = turn.OperationId, ["attempt"] = turn.Attempt,
                ["attemptIndex"] = turn.AttemptIndex, ["status"] = status
            };
            if (status == "feedback") payload["retest"] = turn.Retest;
            if (status == "completed") payload["retestOffered"] = offered;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(LauncherOnlineStatus.NetworkToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/api/launcher-ai/turn"))
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.TryAddWithoutValidation("X-Launcher-Machine-Id", LauncherAiMachineId.GetMachineId());
            using var response = await GetHttpClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK) return false;
            byte[] body = await ReadBoundedContentAsync(response.Content, 4096, timeout.Token).ConfigureAwait(false);
            return AiTurnRecovery.ReceiptAccepted((int)response.StatusCode, body);
        }
        catch (Exception) { return false; } // Never repeat a model or tool call for missing metadata.
    }

    internal static async Task<AiQuotaStatus> GetOfficialQuotaAsync(CancellationToken ct)
    {
        if (LauncherOnlineStatus.AccountsDisabled) return new AiQuotaStatus { Ok = false, ErrorCode = "ip_direct" };
        using var online = new OnlineOperation(OnlineFeature.Ai, ct);
        var login = LauncherAccountClient.CurrentSession;
        string? token = LauncherAccountClient.AccessTokenFor(login);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new AiQuotaStatus
            {
                Ok = false,
                ErrorCode = "auth_required",
                ErrorMessage = "请先登录启动器账号以使用官方 AI（哦鲸鲸）。"
            };
        }

        var client = GetHttpClient();
        Exception? lastNetworkError = null;
        bool renewedOnce = false;

        foreach (Uri origin in ResolveOfficialOrigins())
        {
            while (true)
            {
                try
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

                    using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "/api/launcher-ai/quota"));
                    if (LauncherOnlineStatus.AccountsDisabled) return new AiQuotaStatus { Ok = false, ErrorCode = "ip_direct" };
                    if (!login.SameLogin(LauncherAccountClient.CurrentSession))
                        return new AiQuotaStatus { Ok = false, ErrorCode = "auth_required" };
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    req.Headers.TryAddWithoutValidation("X-Launcher-Machine-Id", LauncherAiMachineId.GetMachineId());

                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                    if ((int)resp.StatusCode == 401 && !renewedOnce && TryRenewTokenAsync is { } renew)
                    {
                        renewedOnce = true;
                        if (await renew(login, ct).ConfigureAwait(false))
                        {
                            string? fresh = LauncherAccountClient.AccessTokenFor(login);
                            if (!string.IsNullOrWhiteSpace(fresh))
                            {
                                token = fresh;
                                continue;
                            }
                        }
                    }
                    string body = await AiResponseReader.ReadTextAsync(resp.Content, timeoutCts.Token).ConfigureAwait(false);
                    return AiProtocolParsers.ParseQuotaJson(body, (int)resp.StatusCode);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    lastNetworkError = ex;
                    break;
                }
            }
        }

        return new AiQuotaStatus
        {
            Ok = false,
            ErrorCode = "network_error",
            ErrorMessage = lastNetworkError?.Message ?? "无法连接官网 AI 服务。"
        };
    }

    internal static async Task StreamOfficialChatAsync(
        IReadOnlyList<AiChatMessage> messages,
        JsonArray? openAiTools,
        JsonObject? launcherContext,
        string? sessionId,
        Action<AiStreamEvent> onEvent,
        CancellationToken ct,
        string? reasoningEffort = null)
    {
        if (LauncherOnlineStatus.AccountsDisabled) throw new OperationCanceledException(ct);
        using var online = new OnlineOperation(OnlineFeature.Ai, ct);
        var login = LauncherAccountClient.CurrentSession;
        string? token = LauncherAccountClient.AccessTokenFor(login);
        if (string.IsNullOrWhiteSpace(token))
            throw new AiApiException(401, "auth_required", "请先登录启动器账号以使用官方 AI（哦鲸鲸）。");

        var payload = new JsonObject
        {
            ["messages"] = BuildOpenAiMessages(systemPrompt: null, messages),
            ["stream"] = true
        };
        payload["reasoningEffort"] = AiReasoningPolicy.Official;
        if (!string.IsNullOrWhiteSpace(sessionId))
            payload["sessionId"] = sessionId;
        if (openAiTools is { Count: > 0 })
            payload["tools"] = openAiTools.DeepClone();
        if (launcherContext is not null)
            payload["launcherContext"] = launcherContext.DeepClone();

        string jsonBody = payload.ToJsonString(RelaxedJson);
        if (Encoding.UTF8.GetByteCount(jsonBody) > AiConversationLimits.OfficialRequestBytes)
            throw new AiApiException(413, "context_too_large", "本轮内容过长，请精简后重试。");
        var client = GetHttpClient();
        bool renewedOnce = false;
        await AiResponseReader.RunOfficialAsync(ResolveOfficialOrigins(), async (origin, emit) =>
        {
            while (true)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/api/launcher-ai/chat"))
                {
                    Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.TryAddWithoutValidation("X-Launcher-Machine-Id", LauncherAiMachineId.GetMachineId());
                req.Headers.TryAddWithoutValidation("X-Launcher-Context", AiConversationLimits.OfficialTokens.ToString(System.Globalization.CultureInfo.InvariantCulture));
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

                using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (LauncherOnlineStatus.AccountsDisabled || !login.SameLogin(LauncherAccountClient.CurrentSession))
                    throw new OperationCanceledException(ct);
                headers.CancelAfter(TimeSpan.FromSeconds(15));
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headers.Token).ConfigureAwait(false);
                headers.CancelAfter(Timeout.InfiniteTimeSpan);
                if ((int)resp.StatusCode == 401 && !renewedOnce && TryRenewTokenAsync is { } renew)
                {
                    renewedOnce = true;
                    if (await renew(login, ct).ConfigureAwait(false))
                    {
                        string? fresh = LauncherAccountClient.AccessTokenFor(login);
                        if (!string.IsNullOrWhiteSpace(fresh))
                        {
                            token = fresh;
                            continue;
                        }
                    }
                }
                if (!resp.IsSuccessStatusCode)
                {
                    string errBody = await AiResponseReader.ReadTextAsync(resp.Content, ct, AiResponseReader.OfficialIdleTimeout).ConfigureAwait(false);
                    throw AiProtocolParsers.ParseErrorPayload((int)resp.StatusCode, errBody);
                }

                string? contentType = resp.Content.Headers.ContentType?.MediaType;
                if (string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase))
                {
                    string raw = await AiResponseReader.ReadTextAsync(resp.Content, ct, AiResponseReader.OfficialIdleTimeout).ConfigureAwait(false);
                    EmitOfficialJsonResponse(raw, emit);
                    return;
                }
                await AiResponseReader.ReadOfficialEventsAsync(resp.Content, emit, ct).ConfigureAwait(false);
                return;
            }
        }, onEvent, ct).ConfigureAwait(false);
    }

    private static void EmitOfficialJsonResponse(string rawJson, Action<AiStreamEvent> onEvent)
    {
        JsonObject? obj;
        try { obj = JsonNode.Parse(rawJson) as JsonObject; }
        catch (JsonException) { throw AiResponseReader.IncompleteStream(); }
        // A complete non-streamed response declares success and its terminal reason.
        if (obj is null || obj["ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out var success) || !success ||
            obj["finishReason"] is not JsonValue reason || !reason.TryGetValue<string>(out var finish) || string.IsNullOrWhiteSpace(finish))
            throw AiResponseReader.IncompleteStream();
        if (obj["content"] is JsonValue cv && cv.TryGetValue(out string? content) && !string.IsNullOrEmpty(content))
            onEvent(new AiStreamEvent(AiStreamEventKind.Delta, DeltaText: content));
        if (obj["usage"] is JsonObject usage)
            onEvent(new AiStreamEvent(AiStreamEventKind.Usage, PromptTokens: usage["prompt_tokens"]?.GetValue<long>(), CompletionTokens: usage["completion_tokens"]?.GetValue<long>()));
        if (obj["tool_calls"] is not null and not JsonArray { Count: 0 })
        {
            var tcEvt = AiProtocolParsers.ParseOfficialSseEvent("tool_calls", rawJson);
            if (tcEvt is not null)
                onEvent(tcEvt);
        }
        if (obj["quota"] is JsonObject qObj)
            onEvent(new AiStreamEvent(AiStreamEventKind.Quota, Quota: AiProtocolParsers.ParseQuotaObject(qObj, 200)));
        onEvent(AiProtocolParsers.ParseOfficialSseEvent("done", rawJson) ?? throw AiResponseReader.IncompleteStream());
    }

    // ── BYOK Custom API (OpenAI / Anthropic / Gemini) ─────────────────────

    internal static async Task StreamCustomChatAsync(
        LauncherAiSettings settings,
        string apiKey,
        string systemPrompt,
        IReadOnlyList<AiChatMessage> messages,
        JsonArray? mcpTools,
        Action<AiStreamEvent> onEvent,
        CancellationToken ct,
        IReadOnlyList<AiComposerAttachment>? attachments = null,
        string? reasoningEffort = null)
    {
        string baseUrl = ValidateCustomBaseUrl(settings.CustomBaseUrl);
        string model = settings.CustomModel.Trim();
        if (string.IsNullOrWhiteSpace(model))
            throw new AiApiException(400, "missing_model", "请先填写或拉取模型名称。");
        if (attachments is { Count: > 0 })
            AiComposerAttachments.ValidateBatch(attachments, supportsImages: true);

        switch (settings.CustomProtocol)
        {
            case AiCustomProtocol.Anthropic:
                await StreamAnthropicAsync(baseUrl, apiKey, model, systemPrompt, messages, mcpTools, onEvent, ct, attachments, reasoningEffort).ConfigureAwait(false);
                break;
            case AiCustomProtocol.Gemini:
                await StreamGeminiAsync(baseUrl, apiKey, model, systemPrompt, messages, mcpTools, onEvent, ct, attachments, reasoningEffort).ConfigureAwait(false);
                break;
            default:
                await StreamOpenAiAsync(baseUrl, apiKey, model, systemPrompt, messages, mcpTools, onEvent, ct, attachments, reasoningEffort).ConfigureAwait(false);
                break;
        }
    }

    private static async Task StreamOpenAiAsync(
        string baseUrl, string apiKey, string model, string systemPrompt,
        IReadOnlyList<AiChatMessage> messages, JsonArray? mcpTools,
        Action<AiStreamEvent> onEvent, CancellationToken ct,
        IReadOnlyList<AiComposerAttachment>? attachments, string? reasoningEffort)
    {
        string url = BuildOpenAiEndpoint(baseUrl, "chat/completions");
        var payload = new JsonObject
        {
            ["model"] = model,
            ["messages"] = BuildOpenAiMessages(systemPrompt, messages, attachments),
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true }
        };
        if (mcpTools is { Count: > 0 })
            payload["tools"] = AiProtocolParsers.ConvertMcpToolsToOpenAi(mcpTools);
        AiReasoningPolicy.ApplyCustom(payload, AiCustomProtocol.OpenAi, model, reasoningEffort);

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var client = GetHttpClient();
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string err = await AiResponseReader.ReadTextAsync(resp.Content, ct).ConfigureAwait(false);
            throw AiProtocolParsers.ParseErrorPayload((int)resp.StatusCode, err);
        }

        var accumulators = new Dictionary<int, AiToolCallAccumulator>();
        var reasoning = new StringBuilder();
        await AiResponseReader.ReadEventsAsync(resp.Content, (_, data) =>
        {
            foreach (var ev in AiProtocolParsers.ParseOpenAiSseData(data, accumulators, reasoning))
                onEvent(ev);
        }, ct, allowJson: true).ConfigureAwait(false);
    }

    private static async Task StreamAnthropicAsync(
        string baseUrl, string apiKey, string model, string systemPrompt,
        IReadOnlyList<AiChatMessage> messages, JsonArray? mcpTools,
        Action<AiStreamEvent> onEvent, CancellationToken ct,
        IReadOnlyList<AiComposerAttachment>? attachments, string? reasoningEffort)
    {
        string url = BuildAnthropicEndpoint(baseUrl, "messages");
        var payload = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = 2048,
            ["system"] = systemPrompt,
            ["messages"] = BuildAnthropicMessages(messages, attachments),
            ["stream"] = true
        };
        if (mcpTools is { Count: > 0 })
            payload["tools"] = AiProtocolParsers.ConvertMcpToolsToAnthropic(mcpTools);
        AiReasoningPolicy.ApplyCustom(payload, AiCustomProtocol.Anthropic, model, reasoningEffort);

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var client = GetHttpClient();
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string err = await AiResponseReader.ReadTextAsync(resp.Content, ct).ConfigureAwait(false);
            throw AiProtocolParsers.ParseErrorPayload((int)resp.StatusCode, err);
        }

        var accumulators = new Dictionary<int, AiToolCallAccumulator>();
        await AiResponseReader.ReadEventsAsync(resp.Content, (evtName, data) =>
        {
            foreach (var ev in AiProtocolParsers.ParseAnthropicSseEvent(evtName, data, accumulators))
                onEvent(ev);
        }, ct, allowJson: true).ConfigureAwait(false);
    }

    private static async Task StreamGeminiAsync(
        string baseUrl, string apiKey, string model, string systemPrompt,
        IReadOnlyList<AiChatMessage> messages, JsonArray? mcpTools,
        Action<AiStreamEvent> onEvent, CancellationToken ct,
        IReadOnlyList<AiComposerAttachment>? attachments, string? reasoningEffort)
    {
        string cleanModel = model.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? model["models/".Length..]
            : model;
        string url = $"{baseUrl.TrimEnd('/')}/v1beta/models/{Uri.EscapeDataString(cleanModel)}:streamGenerateContent?alt=sse";

        var payload = new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray { new JsonObject { ["text"] = systemPrompt } }
            },
            ["contents"] = BuildGeminiContents(messages, attachments)
        };
        if (mcpTools is { Count: > 0 })
            payload["tools"] = AiProtocolParsers.ConvertMcpToolsToGemini(mcpTools);
        AiReasoningPolicy.ApplyCustom(payload, AiCustomProtocol.Gemini, model, reasoningEffort);

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
        var client = GetHttpClient();
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string err = await AiResponseReader.ReadTextAsync(resp.Content, ct).ConfigureAwait(false);
            throw AiProtocolParsers.ParseErrorPayload((int)resp.StatusCode, err);
        }

        int callCounter = 0;
        await AiResponseReader.ReadEventsAsync(resp.Content, (_, data) =>
        {
            foreach (var ev in AiProtocolParsers.ParseGeminiSseData(data, ref callCounter))
                onEvent(ev);
        }, ct, allowJson: true).ConfigureAwait(false);
    }

    private static readonly AiModelCatalogClient CustomModels = new(RequestModelsAsync);

    internal static Task<AiReasoningCapabilities> FetchReasoningCapabilitiesAsync(
        LauncherAiSettings settings, CancellationToken ct) =>
        CustomModels.FetchReasoningCapabilitiesAsync(settings, ct);

    internal static Task<IReadOnlyList<string>> FetchModelsAsync(
        LauncherAiSettings settings, string apiKey, CancellationToken ct) =>
        CustomModels.FetchModelsAsync(settings, apiKey, ct);

    private static async Task<string> RequestModelsAsync(
        LauncherAiSettings settings,
        string apiKey,
        CancellationToken ct)
    {
        string baseUrl = ValidateCustomBaseUrl(settings.CustomBaseUrl);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        string url = settings.CustomProtocol switch
        {
            AiCustomProtocol.Anthropic => BuildAnthropicEndpoint(baseUrl, "models"),
            AiCustomProtocol.Gemini => $"{baseUrl.TrimEnd('/')}/v1beta/models",
            _ => BuildOpenAiEndpoint(baseUrl, "models")
        };

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            if (settings.CustomProtocol == AiCustomProtocol.Anthropic)
            {
                req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            }
            else if (settings.CustomProtocol == AiCustomProtocol.Gemini)
            {
                req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
            }
            else
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }
        }

        var client = GetHttpClient();
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        string body = await AiResponseReader.ReadTextAsync(resp.Content, timeoutCts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw AiProtocolParsers.ParseErrorPayload((int)resp.StatusCode, body);

        return body;
    }

    internal static async Task<AiConnectionTestResult> TestConnectionAsync(
        LauncherAiSettings settings,
        string apiKey,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(18));

            var reply = new StringBuilder();
            var testMessages = new[] { new AiChatMessage { Role = "user", Content = "Reply with OK only." } };
            await StreamCustomChatAsync(
                settings,
                apiKey,
                "You are a connectivity test. Reply with OK.",
                testMessages,
                mcpTools: null,
                ev =>
                {
                    if (ev.Kind == AiStreamEventKind.Delta && !string.IsNullOrEmpty(ev.DeltaText))
                        reply.Append(ev.DeltaText);
                    else if (ev.Kind == AiStreamEventKind.Error)
                        throw new AiApiException(500, ev.ErrorCode ?? "stream_error", ev.ErrorMessage ?? "Stream error");
                },
                timeoutCts.Token).ConfigureAwait(false);

            sw.Stop();
            string preview = reply.ToString().Trim();
            if (preview.Length > 48)
                preview = preview[..48] + "…";
            return new AiConnectionTestResult(true, (int)sw.ElapsedMilliseconds, string.IsNullOrEmpty(preview) ? "OK" : preview);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            sw.Stop();
            return new AiConnectionTestResult(false, (int)sw.ElapsedMilliseconds, ex.Message);
        }
    }

    // ── Website Public Read-Only Remote MCP (/mcp) ────────────────────────

    private static readonly AiWebsiteToolCache WebsiteTools = new();

    internal static Task<IReadOnlyList<AiWebsiteToolDef>> ListWebsiteMcpToolsAsync(CancellationToken ct) =>
        WebsiteTools.GetAsync(FetchWebsiteToolsAsync, ct);

    private static async Task<IReadOnlyList<AiWebsiteToolDef>> FetchWebsiteToolsAsync(CancellationToken ct)
    {
        var rpcBody = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/list",
            ["params"] = new JsonObject()
        }.ToJsonString();

        JsonObject? response = await SendWebsiteMcpRpcAsync(rpcBody, ct, timeoutSeconds: 4).ConfigureAwait(false);
        var list = new List<AiWebsiteToolDef>();
        if (response?["error"] is null && response?["result"] is JsonObject res && res["tools"] is JsonArray arr)
        {
            foreach (var node in arr)
            {
                if (node is not JsonObject tool)
                    continue;
                string? remoteName = tool["name"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(remoteName))
                    continue;
                string desc = tool["description"]?.GetValue<string>() ?? "Website public read-only MCP tool.";
                var schema = tool["inputSchema"] as JsonObject ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
                list.Add(new AiWebsiteToolDef("site_" + remoteName, remoteName, "[官网公开资料] " + desc, (JsonObject)schema.DeepClone()));
            }
        }

        return list;
    }

    internal static async Task<string> CallWebsiteMcpAsync(string remoteToolName, JsonObject args, CancellationToken ct)
    {
        var rpcBody = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = remoteToolName,
                ["arguments"] = args.DeepClone()
            }
        }.ToJsonString();

        JsonObject? response = await SendWebsiteMcpRpcAsync(rpcBody, ct).ConfigureAwait(false);
        if (response is null)
            return "{\"ok\":false,\"error\":\"website_mcp_unreachable\"}";

        if (response["result"] is JsonObject res)
        {
            if (res["content"] is JsonArray content && content.Count > 0 && content[0] is JsonObject first &&
                first["text"] is JsonValue tv && tv.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
                return text;
            return res.ToJsonString();
        }

        return response.ToJsonString();
    }

    private static async Task<JsonObject?> SendWebsiteMcpRpcAsync(string rpcBody, CancellationToken ct, int timeoutSeconds = 12)
    {
        using var online = new OnlineOperation(OnlineFeature.Ai, ct);
        var client = GetHttpClient();
        foreach (Uri origin in ResolveOfficialOrigins())
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

                using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/mcp"))
                {
                    Content = new StringContent(rpcBody, Encoding.UTF8, "application/json")
                };
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    continue;
                string raw = await AiResponseReader.ReadTextAsync(resp.Content, timeoutCts.Token).ConfigureAwait(false);
                if (JsonNode.Parse(raw) is JsonObject obj)
                    return obj;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (AiApiException) { throw; }
            catch
            {
                // Try mirror fallback.
            }
        }
        return null;
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static string ValidateCustomBaseUrl(string raw)
    {
        string trimmed = (raw ?? string.Empty).Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new AiApiException(400, "invalid_base_url", "自定义 API Base URL 格式无效（需以 http:// 或 https:// 开头）。");
        return trimmed;
    }

    private static string BuildOpenAiEndpoint(string baseUrl, string suffix)
    {
        string clean = baseUrl.TrimEnd('/');
        if (clean.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return $"{clean}/{suffix}";
        return $"{clean}/v1/{suffix}";
    }

    private static string BuildAnthropicEndpoint(string baseUrl, string suffix)
    {
        string clean = baseUrl.TrimEnd('/');
        if (clean.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return $"{clean}/{suffix}";
        return $"{clean}/v1/{suffix}";
    }

    private static JsonArray BuildOpenAiMessages(string? systemPrompt, IReadOnlyList<AiChatMessage> messages,
        IReadOnlyList<AiComposerAttachment>? attachments = null)
    {
        var arr = new JsonArray();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            arr.Add(new JsonObject { ["role"] = "system", ["content"] = systemPrompt });

        int attachmentIndex = LastUserMessageIndex(messages);
        for (int i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            if (msg.Role == "tool")
            {
                arr.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = msg.ToolCallId ?? "call_0", ["content"] = msg.Content });
                continue;
            }

            IReadOnlyList<AiComposerAttachment>? messageAttachments = msg.Attachments ?? (i == attachmentIndex ? attachments : null);
            JsonNode content = messageAttachments is { Count: > 0 }
                ? BuildOpenAiUserContent(msg.Content, messageAttachments)
                : JsonValue.Create(msg.Content)!;
            var obj = new JsonObject { ["role"] = msg.Role, ["content"] = content };
            if (msg.Role == "assistant" && msg.ToolCalls is { Count: > 0 })
            {
                if (!string.IsNullOrWhiteSpace(msg.ReasoningContent)) obj["reasoning_content"] = msg.ReasoningContent;
                var calls = new JsonArray();
                foreach (var tc in msg.ToolCalls)
                    calls.Add(new JsonObject { ["id"] = tc.Id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = tc.Name, ["arguments"] = tc.ArgumentsJson } });
                obj["tool_calls"] = calls;
            }
            arr.Add(obj);
        }
        return arr;
    }

    private static JsonNode BuildOpenAiUserContent(string text, IReadOnlyList<AiComposerAttachment> attachments)
    {
        // Keep text-only turns as a plain string for OpenAI-compatible services that do not
        // implement the newer content-block form; switch to standard multimodal blocks for images.
        if (!attachments.Any(item => item.IsImage))
            return JsonValue.Create(text + string.Concat(attachments.Select(AiComposerAttachments.FormatTextForPrompt)))!;

        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } };
        foreach (var attachment in attachments)
        {
            if (attachment.IsImage)
                content.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{attachment.MediaType};base64,{attachment.Base64}" } });
            else
                content.Add(new JsonObject { ["type"] = "text", ["text"] = AiComposerAttachments.FormatTextForPrompt(attachment) });
        }
        return content;
    }

    private static JsonArray BuildAnthropicMessages(IReadOnlyList<AiChatMessage> messages,
        IReadOnlyList<AiComposerAttachment>? attachments = null)
    {
        var arr = new JsonArray();
        int attachmentIndex = LastUserMessageIndex(messages);
        for (int i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            if (msg.Role == "assistant" && msg.ToolCalls is { Count: > 0 })
            {
                var blocks = new JsonArray();
                if (!string.IsNullOrEmpty(msg.Content)) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = msg.Content });
                foreach (var tc in msg.ToolCalls)
                {
                    JsonNode input;
                    try { input = JsonNode.Parse(tc.ArgumentsJson) ?? new JsonObject(); }
                    catch { input = new JsonObject(); }
                    blocks.Add(new JsonObject { ["type"] = "tool_use", ["id"] = tc.Id, ["name"] = tc.Name, ["input"] = input });
                }
                arr.Add(new JsonObject { ["role"] = "assistant", ["content"] = blocks });
            }
            else if (msg.Role == "tool")
            {
                arr.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray { new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = msg.ToolCallId ?? "toolu_0", ["content"] = msg.Content } } });
            }
            else
            {
                IReadOnlyList<AiComposerAttachment>? messageAttachments = msg.Attachments ?? (i == attachmentIndex ? attachments : null);
                JsonNode content = messageAttachments is { Count: > 0 }
                    ? BuildAnthropicUserContent(msg.Content, messageAttachments)
                    : JsonValue.Create(msg.Content)!;
                arr.Add(new JsonObject { ["role"] = msg.Role == "assistant" ? "assistant" : "user", ["content"] = content });
            }
        }
        return arr;
    }

    private static JsonArray BuildAnthropicUserContent(string text, IReadOnlyList<AiComposerAttachment> attachments)
    {
        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } };
        foreach (var attachment in attachments)
        {
            if (attachment.IsImage)
                content.Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = attachment.MediaType, ["data"] = attachment.Base64 } });
            else
                content.Add(new JsonObject { ["type"] = "text", ["text"] = AiComposerAttachments.FormatTextForPrompt(attachment) });
        }
        return content;
    }

    private static JsonArray BuildGeminiContents(IReadOnlyList<AiChatMessage> messages,
        IReadOnlyList<AiComposerAttachment>? attachments = null)
    {
        var arr = new JsonArray();
        int attachmentIndex = LastUserMessageIndex(messages);
        for (int i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            if (msg.Role == "assistant")
            {
                var parts = new JsonArray();
                if (!string.IsNullOrEmpty(msg.Content)) parts.Add(new JsonObject { ["text"] = msg.Content });
                if (msg.ToolCalls is { Count: > 0 })
                {
                    foreach (var tc in msg.ToolCalls)
                    {
                        JsonNode args;
                        try { args = JsonNode.Parse(tc.ArgumentsJson) ?? new JsonObject(); }
                        catch { args = new JsonObject(); }
                        parts.Add(new JsonObject { ["functionCall"] = new JsonObject { ["name"] = tc.Name, ["args"] = args } });
                    }
                }
                arr.Add(new JsonObject { ["role"] = "model", ["parts"] = parts });
            }
            else if (msg.Role == "tool")
            {
                arr.Add(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray { new JsonObject { ["functionResponse"] = new JsonObject { ["name"] = msg.ToolName ?? "tool", ["response"] = new JsonObject { ["result"] = msg.Content } } } } });
            }
            else
            {
                var parts = new JsonArray { new JsonObject { ["text"] = msg.Content } };
                IReadOnlyList<AiComposerAttachment>? messageAttachments = msg.Attachments ?? (i == attachmentIndex ? attachments : null);
                if (messageAttachments is { Count: > 0 })
                {
                    foreach (var attachment in messageAttachments)
                    {
                        if (attachment.IsImage)
                            parts.Add(new JsonObject { ["inline_data"] = new JsonObject { ["mime_type"] = attachment.MediaType, ["data"] = attachment.Base64 } });
                        else
                            parts.Add(new JsonObject { ["text"] = AiComposerAttachments.FormatTextForPrompt(attachment) });
                    }
                }
                arr.Add(new JsonObject { ["role"] = "user", ["parts"] = parts });
            }
        }
        return arr;
    }

    private static int LastUserMessageIndex(IReadOnlyList<AiChatMessage> messages)
    {
        for (int i = messages.Count - 1; i >= 0; i--)
            if (messages[i].Role == "user") return i;
        return -1;
    }
}
