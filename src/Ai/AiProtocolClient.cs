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
    private const string MirrorSiteOrigin = "https://vix.ramirinko.top";

    private static readonly object ClientGate = new();
    private static HttpClient? _httpClient;
    private static string _httpSignature = string.Empty;

    /// <summary>Optional hook wired by MainWindow to silently renew an expired Bearer token once on HTTP 401.</summary>
    internal static Func<CancellationToken, Task<bool>>? TryRenewTokenAsync { get; set; }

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
                var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
                client.DefaultRequestHeaders.UserAgent.ParseAdd(LauncherNet.UserAgent);
                _httpClient = client;
                _httpSignature = sig;
            }
            return _httpClient;
        }
    }

    private static IReadOnlyList<Uri> ResolveOfficialOrigins()
    {
        string? explicitAi = Environment.GetEnvironmentVariable("LAUNCHER_AI_ORIGIN");
        if (!string.IsNullOrWhiteSpace(explicitAi) && Uri.TryCreate(explicitAi.Trim(), UriKind.Absolute, out var aiUri) && AiOfficialOriginPolicy.IsAllowed(aiUri))
            return [aiUri];

        Uri configuredPrimary = LauncherData.ServiceOrigin("LAUNCHER_SITE_ORIGIN", PrimarySiteOrigin);
        Uri primary = AiOfficialOriginPolicy.IsAllowed(configuredPrimary) ? configuredPrimary : new Uri(PrimarySiteOrigin);
        var list = new List<Uri>(2) { primary };
        if (string.Equals(primary.Host, "vi.ramirinko.top", StringComparison.OrdinalIgnoreCase))
            list.Add(new Uri(MirrorSiteOrigin));
        return list;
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

    internal static async Task<AiQuotaStatus> GetOfficialQuotaAsync(CancellationToken ct)
    {
        string? token = LauncherAuth.AccessToken;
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
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    req.Headers.TryAddWithoutValidation("X-Launcher-Machine-Id", LauncherAiMachineId.GetMachineId());

                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
                    if ((int)resp.StatusCode == 401 && !renewedOnce && TryRenewTokenAsync is not null)
                    {
                        renewedOnce = true;
                        if (await TryRenewTokenAsync(ct).ConfigureAwait(false))
                        {
                            string? fresh = LauncherAuth.AccessToken;
                            if (!string.IsNullOrWhiteSpace(fresh))
                            {
                                token = fresh;
                                continue;
                            }
                        }
                    }
                    string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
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
        string? token = LauncherAuth.AccessToken;
        if (string.IsNullOrWhiteSpace(token))
            throw new AiApiException(401, "auth_required", "请先登录启动器账号以使用官方 AI（哦鲸鲸）。");

        var payload = new JsonObject
        {
            ["messages"] = BuildOpenAiMessages(systemPrompt: null, messages),
            ["stream"] = true
        };
        if (reasoningEffort is "none" or "low" or "high" or "max")
            payload["reasoningEffort"] = reasoningEffort;
        if (!string.IsNullOrWhiteSpace(sessionId))
            payload["sessionId"] = sessionId;
        if (openAiTools is { Count: > 0 })
            payload["tools"] = openAiTools.DeepClone();
        if (launcherContext is not null)
            payload["launcherContext"] = launcherContext.DeepClone();

        string jsonBody = payload.ToJsonString();
        var client = GetHttpClient();
        Exception? lastNetworkError = null;
        bool renewedOnce = false;

        foreach (Uri origin in ResolveOfficialOrigins())
        {
            while (true)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/api/launcher-ai/chat"))
                    {
                        Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
                    };
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    req.Headers.TryAddWithoutValidation("X-Launcher-Machine-Id", LauncherAiMachineId.GetMachineId());
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if ((int)resp.StatusCode == 401 && !renewedOnce && TryRenewTokenAsync is not null)
                    {
                        renewedOnce = true;
                        if (await TryRenewTokenAsync(ct).ConfigureAwait(false))
                        {
                            string? fresh = LauncherAuth.AccessToken;
                            if (!string.IsNullOrWhiteSpace(fresh))
                            {
                                token = fresh;
                                continue;
                            }
                        }
                    }
                    if (!resp.IsSuccessStatusCode)
                    {
                        string errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        throw AiProtocolParsers.ParseErrorPayload((int)resp.StatusCode, errBody);
                    }

                    string? contentType = resp.Content.Headers.ContentType?.MediaType;
                    if (string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase))
                    {
                        string raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        EmitOfficialJsonResponse(raw, onEvent);
                        return;
                    }

                    await ReadSseStreamAsync(resp, (evtName, data) =>
                    {
                        var parsed = AiProtocolParsers.ParseOfficialSseEvent(evtName, data);
                        if (parsed is not null)
                            onEvent(parsed);
                    }, ct).ConfigureAwait(false);
                    return;
                }
                catch (AiApiException)
                {
                    throw;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    lastNetworkError = ex;
                    break;
                }
            }
        }

        throw new AiApiException(0, "network_error", lastNetworkError?.Message ?? "连接官方 AI 服务失败。");
    }

    private static void EmitOfficialJsonResponse(string rawJson, Action<AiStreamEvent> onEvent)
    {
        if (JsonNode.Parse(rawJson) is not JsonObject obj)
            return;
        if (obj["content"] is JsonValue cv && cv.TryGetValue(out string? content) && !string.IsNullOrEmpty(content))
            onEvent(new AiStreamEvent(AiStreamEventKind.Delta, DeltaText: content));
        if (obj["usage"] is JsonObject usage)
            onEvent(new AiStreamEvent(AiStreamEventKind.Usage, PromptTokens: usage["prompt_tokens"]?.GetValue<long>(), CompletionTokens: usage["completion_tokens"]?.GetValue<long>()));
        if (obj["tool_calls"] is JsonArray)
        {
            var tcEvt = AiProtocolParsers.ParseOfficialSseEvent("tool_calls", rawJson);
            if (tcEvt is not null)
                onEvent(tcEvt);
        }
        if (obj["quota"] is JsonObject qObj)
            onEvent(new AiStreamEvent(AiStreamEventKind.Quota, Quota: AiProtocolParsers.ParseQuotaObject(qObj, 200)));
        onEvent(AiProtocolParsers.ParseOfficialSseEvent("done", rawJson) ?? new AiStreamEvent(AiStreamEventKind.Done, FinishReason: "stop"));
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
        IReadOnlyList<AiComposerAttachment>? attachments = null)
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
                await StreamAnthropicAsync(baseUrl, apiKey, model, systemPrompt, messages, mcpTools, onEvent, ct, attachments).ConfigureAwait(false);
                break;
            case AiCustomProtocol.Gemini:
                await StreamGeminiAsync(baseUrl, apiKey, model, systemPrompt, messages, mcpTools, onEvent, ct, attachments).ConfigureAwait(false);
                break;
            default:
                await StreamOpenAiAsync(baseUrl, apiKey, model, systemPrompt, messages, mcpTools, onEvent, ct, attachments).ConfigureAwait(false);
                break;
        }
    }

    private static async Task StreamOpenAiAsync(
        string baseUrl, string apiKey, string model, string systemPrompt,
        IReadOnlyList<AiChatMessage> messages, JsonArray? mcpTools,
        Action<AiStreamEvent> onEvent, CancellationToken ct,
        IReadOnlyList<AiComposerAttachment>? attachments)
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
            string err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw AiProtocolParsers.ParseErrorPayload((int)resp.StatusCode, err);
        }

        var accumulators = new Dictionary<int, AiToolCallAccumulator>();
        var reasoning = new StringBuilder();
        await ReadSseStreamAsync(resp, (_, data) =>
        {
            foreach (var ev in AiProtocolParsers.ParseOpenAiSseData(data, accumulators, reasoning))
                onEvent(ev);
        }, ct, allowJson: true).ConfigureAwait(false);
    }

    private static async Task StreamAnthropicAsync(
        string baseUrl, string apiKey, string model, string systemPrompt,
        IReadOnlyList<AiChatMessage> messages, JsonArray? mcpTools,
        Action<AiStreamEvent> onEvent, CancellationToken ct,
        IReadOnlyList<AiComposerAttachment>? attachments)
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
            string err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw AiProtocolParsers.ParseErrorPayload((int)resp.StatusCode, err);
        }

        var accumulators = new Dictionary<int, AiToolCallAccumulator>();
        await ReadSseStreamAsync(resp, (evtName, data) =>
        {
            foreach (var ev in AiProtocolParsers.ParseAnthropicSseEvent(evtName, data, accumulators))
                onEvent(ev);
        }, ct, allowJson: true).ConfigureAwait(false);
    }

    private static async Task StreamGeminiAsync(
        string baseUrl, string apiKey, string model, string systemPrompt,
        IReadOnlyList<AiChatMessage> messages, JsonArray? mcpTools,
        Action<AiStreamEvent> onEvent, CancellationToken ct,
        IReadOnlyList<AiComposerAttachment>? attachments)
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
            string err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw AiProtocolParsers.ParseErrorPayload((int)resp.StatusCode, err);
        }

        int callCounter = 0;
        await ReadSseStreamAsync(resp, (_, data) =>
        {
            foreach (var ev in AiProtocolParsers.ParseGeminiSseData(data, ref callCounter))
                onEvent(ev);
        }, ct, allowJson: true).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<string>> FetchModelsAsync(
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
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw AiProtocolParsers.ParseErrorPayload((int)resp.StatusCode, body);

        var models = new List<string>();
        if (JsonNode.Parse(body) is JsonObject root)
        {
            if (root["data"] is JsonArray dataArr)
            {
                foreach (var item in dataArr)
                {
                    if (item is JsonObject m && m["id"] is JsonValue idv && idv.TryGetValue(out string? id) && !string.IsNullOrWhiteSpace(id))
                        models.Add(id);
                }
            }
            else if (root["models"] is JsonArray gemArr)
            {
                foreach (var item in gemArr)
                {
                    if (item is JsonObject m && m["name"] is JsonValue nv && nv.TryGetValue(out string? name) && !string.IsNullOrWhiteSpace(name))
                    {
                        string clean = name.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? name["models/".Length..] : name;
                        models.Add(clean);
                    }
                }
            }
        }

        return models.Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToArray();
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

    private static IReadOnlyList<AiWebsiteToolDef>? _cachedWebsiteTools;
    private static DateTimeOffset _websiteToolsCachedAt;

    internal static async Task<IReadOnlyList<AiWebsiteToolDef>> ListWebsiteMcpToolsAsync(CancellationToken ct)
    {
        if (_cachedWebsiteTools is not null && DateTimeOffset.UtcNow - _websiteToolsCachedAt < TimeSpan.FromMinutes(15))
            return _cachedWebsiteTools;

        var rpcBody = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/list",
            ["params"] = new JsonObject()
        }.ToJsonString();

        JsonObject? response = await SendWebsiteMcpRpcAsync(rpcBody, ct).ConfigureAwait(false);
        var list = new List<AiWebsiteToolDef>();
        if (response?["result"] is JsonObject res && res["tools"] is JsonArray arr)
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

        _cachedWebsiteTools = list;
        _websiteToolsCachedAt = DateTimeOffset.UtcNow;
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

    private static async Task<JsonObject?> SendWebsiteMcpRpcAsync(string rpcBody, CancellationToken ct)
    {
        var client = GetHttpClient();
        foreach (Uri origin in ResolveOfficialOrigins())
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

                using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/mcp"))
                {
                    Content = new StringContent(rpcBody, Encoding.UTF8, "application/json")
                };
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    continue;
                string raw = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                if (JsonNode.Parse(raw) is JsonObject obj)
                    return obj;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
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

    private static async Task ReadSseStreamAsync(
        HttpResponseMessage response,
        Action<string, string> onEvent,
        CancellationToken ct, bool allowJson = false)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string currentEvent = string.Empty;
        var dataLines = new StringBuilder();

        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                if (dataLines.Length > 0)
                    onEvent(currentEvent, dataLines.ToString());
                break;
            }

            if (line.Length == 0)
            {
                if (dataLines.Length > 0)
                {
                    onEvent(currentEvent, dataLines.ToString());
                    dataLines.Clear();
                }
                currentEvent = string.Empty;
                continue;
            }

            // Detect by body, as some gateways label SSE as JSON and vice versa.
            if (allowJson && dataLines.Length == 0 && line.TrimStart().StartsWith('{'))
            {
                onEvent(string.Empty, line + "\n" + await reader.ReadToEndAsync(ct).ConfigureAwait(false));
                return;
            }

            if (line.StartsWith(':'))
                continue;

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                currentEvent = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                string payload = line["data:".Length..];
                if (payload.StartsWith(' '))
                    payload = payload[1..];
                if (dataLines.Length > 0)
                    dataLines.Append('\n');
                dataLines.Append(payload);
            }
        }
    }
}
