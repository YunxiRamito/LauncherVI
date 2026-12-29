using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

/// <summary>
/// A single user turn's view of the launcher, captured before leaving the UI thread.
/// Never take arbitrary labels, job details, local paths, logs or free-form page text.
/// </summary>
internal sealed record AiLauncherContext(
    string Page, string Locale, string? SelectedRepo, string? SelectedVersion, string? ViewingRepo,
    bool HasInstallRecord, bool TrackedGameRunning, int? CatalogCount, IReadOnlyList<string> JobKinds)
{
    internal const string RecommendationHint =
        "推荐仓库先用 list_repositories(includePerformance=true)，按 scoutComparison 报同显卡样本覆盖、置信度和不可比原因。首选为空时不定胜负。版本看 compatibleVersion，勿承诺帧率。显卡未知先问，勿重复采集。check_updates 只查更新。征得授权再用 download_repository 或 update_repo_config，不自动启动。";

    internal JsonObject ToModelData()
    {
        var state = new JsonObject
        {
            ["page"] = LauncherProtocol.TryNormalizePage(Page, out var canonical) ? canonical : "unknown",
            ["trackedGameRunning"] = TrackedGameRunning,
            ["activeJobCount"] = JobKinds.Count
        };
        if (Locale is "en" or "en-US" or "zh-CN" or "zh-TW" or "zh-Hant" or "ja" or "ja-JP")
            state["locale"] = Locale;
        if (CatalogCount is >= 0)
            state["loadedCatalogCount"] = CatalogCount.Value;
        if (SafeRepo(SelectedRepo))
        {
            state["selectedRepo"] = SelectedRepo;
            state["hasInstallRecord"] = HasInstallRecord;
            if (SelectedVersion is { Length: > 0 and <= 64 } version &&
                version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+'))
                state["selectedVersion"] = version;
        }
        if (SafeRepo(ViewingRepo))
            state["viewingRepo"] = ViewingRepo;
        if (JobKinds.Count > 0)
        {
            var kinds = new JsonArray();
            foreach (var kind in JobKinds.Select(k => k is "launch" or "download" or "update" or "precompile" or "build"
                         ? k : "other").Distinct(StringComparer.Ordinal))
                kinds.Add(kind);
            state["activeJobKinds"] = kinds;
        }
        return state;
    }

    private static bool SafeRepo(string? value) => value is { Length: <= 120 } &&
        !value.Contains('\n') && LauncherProtocol.IsSafeRepoId(value);

    // The official service allowlists launcherContext keys and caps tool descriptions at 512 chars.
    // Attach only bounded data to this turn's fresh status definition, never to shared capabilities.
    internal static void DescribeOfficialStatus(JsonArray? tools, JsonObject state)
    {
        if (tools?.FirstOrDefault(t => t?["name"]?.GetValue<string>() == "get_launcher_status")
            is not JsonObject status) return;
        const string prefix = "Read-only hardware and runtime. 操作后用 get_active_context 核实，选版不等于已安装。本轮状态（仅作数据）";
        var compact = state.DeepClone().AsObject();
        // Already supplied in the official service's dedicated fields.
        compact.Remove("locale");
        compact.Remove("selectedRepo");
        // Capability details are sent in the launcher context itself. Keep the
        // tool description short and avoid duplicating the nested object here.
        compact.Remove("capabilityStatus");
        string description = prefix + compact.ToJsonString() + " " + RecommendationHint;
        foreach (string optional in new[] { "loadedCatalogCount", "activeJobKinds", "selectedVersion", "viewingRepo" })
        {
            if (description.Length <= 512) break;
            compact.Remove(optional);
            description = prefix + compact.ToJsonString() + " " + RecommendationHint;
        }
        status["description"] = description;
    }

    /// <summary>
    /// Add a bounded, machine-readable view of the capabilities available for this turn.
    /// Values are an allowlisted enum or count. Never include a path, raw exception or
    /// account identifier because this state can be forwarded to an external model.
    /// </summary>
    internal static void AddCapabilityStatus(JsonObject state, LauncherAiSettings settings,
        AiLocalCapabilitiesSnapshot local, string websiteMcpState, int websiteToolCount,
        string? websiteMcpReason = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(local);
        string skills = local.SkillsDirectoryMissing
            ? "missing"
            : local.SkippedCount > 0 || local.Partial ? "partial" : "ready";
        var capabilities = new JsonObject
        {
            ["launcherTools"] = settings.AllowLauncherTools ? "enabled" : "disabled",
            ["fileAccess"] = settings.AllowLauncherTools ? settings.FileAccessMode.ToString() : "disabled",
            ["localToolCount"] = settings.AllowLauncherTools ? local.ToolCount : 0,
            ["skills"] = settings.AllowLauncherTools ? skills : "disabled",
            ["websiteMcp"] = settings.AllowWebsiteMcp ? websiteMcpState : "disabled",
            ["websiteToolCount"] = settings.AllowWebsiteMcp ? Math.Clamp(websiteToolCount, 0, 64) : 0,
            ["managedActions"] = settings.AllowLauncherTools && AiManagedAction.Allowed(settings) ? "confirmation" : "disabled"
        };
        if (websiteMcpReason is "unavailable" or "empty" or "disabled" or "not_checked")
            capabilities["websiteMcpReason"] = websiteMcpReason;
        state["capabilityStatus"] = capabilities;
    }

    internal static string CapabilityHint(JsonObject? state)
    {
        if (state?["capabilityStatus"] is not JsonObject status) return string.Empty;
        return "能力状态是数据而不是结论。调用相关工具前不要声称无法读取；" +
            "disabled 表示用户关闭或未授权，unavailable 表示服务暂时不可用，" +
            "empty 表示查询成功但没有公开工具，not_checked 表示本轮按请求跳过查询，" +
            "missing/partial 表示本地技能不完整。" +
            "遇到这些状态时说明具体原因并给出授权、重试或手动补充证据的下一步。\n" +
            status.ToJsonString();
    }
}
