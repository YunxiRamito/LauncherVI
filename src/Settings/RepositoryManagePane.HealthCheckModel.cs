using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// 完整健康检查的展示投影与会话状态机（无 WinUI 依赖，可独立单测）。
/// 负责六大固定分区排序、等级聚合、未知机器码降级以及换仓/换版本/关页防晚到覆盖。
/// </summary>
internal readonly struct HealthCheckScope : IEquatable<HealthCheckScope>
{
    internal string Repo { get; }
    internal string CurrentVersion { get; }
    internal bool IsEnvironmentOnly => Repo.Length == 0;

    internal HealthCheckScope(string? repo, string? currentVersion)
    {
        Repo = (repo ?? string.Empty).Trim();
        CurrentVersion = Repo.Length == 0 ? string.Empty : (currentVersion ?? string.Empty).Trim();
    }

    internal static HealthCheckScope ForEnvironment() => new(string.Empty, string.Empty);

    internal static HealthCheckScope ForRepository(string? repo, string? currentVersion) =>
        new(repo, currentVersion);

    public bool Equals(HealthCheckScope other) =>
        string.Equals(Repo, other.Repo, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(CurrentVersion, other.CurrentVersion, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => obj is HealthCheckScope other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(
        StringComparer.OrdinalIgnoreCase.GetHashCode(Repo),
        StringComparer.OrdinalIgnoreCase.GetHashCode(CurrentVersion));

    public static bool operator ==(HealthCheckScope left, HealthCheckScope right) => left.Equals(right);
    public static bool operator !=(HealthCheckScope left, HealthCheckScope right) => !left.Equals(right);
}

internal enum HealthCheckRunState
{
    Idle,
    Running,
    Completed,
    Cancelled,
    Failed,
}

internal enum HealthCheckActionKind
{
    None,
    OpenGameDirSettings,
    OpenGameDirFolder,
    OpenPortDirFolder,
    OpenRepositoryPicker,
}

internal sealed record HealthCheckResolvedItem(
    string AreaKey,
    LauncherHealthLevel Level,
    string LevelLocKey,
    string Code,
    string Message,
    string? Advice,
    bool IsUnknownCode,
    HealthCheckActionKind ActionKind = HealthCheckActionKind.None,
    string? ActionLocKey = null);

internal sealed record HealthCheckAreaGroup(
    string AreaKey,
    string AreaLocKey,
    LauncherHealthLevel WorstLevel,
    IReadOnlyList<HealthCheckResolvedItem> Items);

internal sealed record HealthCheckSummary(
    int PassCount,
    int WarningCount,
    int ErrorCount,
    int UnknownCount,
    LauncherHealthLevel OverallLevel,
    string AdviceLocKey,
    IReadOnlyList<HealthCheckAreaGroup> Groups);

internal static class RepositoryHealthCheckModel
{
    internal static readonly string[] CanonicalAreas =
    [
        "environment",
        "game",
        "port",
        "contract",
        "dependencies",
        "storage",
    ];

    private static readonly Dictionary<string, string> AreaLookup =
        CanonicalAreas.ToDictionary(area => area, area => area, StringComparer.OrdinalIgnoreCase);

    internal static string NormalizeArea(string? area)
    {
        if (string.IsNullOrWhiteSpace(area))
            return "unknown";
        return AreaLookup.TryGetValue(area.Trim(), out string? canonical) ? canonical : "unknown";
    }

    internal static string AreaLocKey(string normalizedArea) => $"healthArea_{normalizedArea}";

    internal static string LevelLocKey(LauncherHealthLevel level) => level switch
    {
        LauncherHealthLevel.Pass => "healthLevel_Pass",
        LauncherHealthLevel.Warning => "healthLevel_Warning",
        LauncherHealthLevel.Error => "healthLevel_Error",
        _ => "healthLevel_Unknown",
    };

    internal static int SeverityRank(LauncherHealthLevel level) => level switch
    {
        LauncherHealthLevel.Error => 3,
        LauncherHealthLevel.Warning => 2,
        LauncherHealthLevel.Unknown => 1,
        LauncherHealthLevel.Pass => 0,
        _ => 1,
    };

    internal static (string Message, bool IsUnknownCode) ResolveResultMessage(Func<string, string> loc, string? code)
    {
        ArgumentNullException.ThrowIfNull(loc);
        string trimmed = (code ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return (loc("healthResultUnknown"), true);

        string key = "healthResult_" + trimmed;
        string value = loc(key);
        if (string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal))
            return (loc("healthResultUnknown"), true);

        return (value, false);
    }

    internal static (HealthCheckActionKind ActionKind, string? ActionLocKey) ResolveAction(string? code, LauncherHealthLevel level)
    {
        if (level is not (LauncherHealthLevel.Error or LauncherHealthLevel.Warning))
            return (HealthCheckActionKind.None, null);
        return (code ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "game.not_configured" or "game.dir_missing" or "game.unreadable" or "game.exe_missing"
                or "game.nested_directory" or "game.ambiguous_directory" or "game.reparse_point"
                => (HealthCheckActionKind.OpenGameDirSettings, "healthActionOpenGameDirSettings"),
            "game.archives_missing" or "game.archives_elsewhere" or "dependencies.title_dlls_missing"
                => (HealthCheckActionKind.OpenGameDirFolder, "healthActionOpenGameFolder"),
            "port.not_installed" or "port.dir_missing" or "port.exe_missing" or "port.exe_invalid"
                or "port.exe_changed" or "port.build_record_missing" or "dependencies.required_missing"
                or "dependencies.required_integrity" or "contract.installed_missing" or "contract.build_mismatch"
                => (HealthCheckActionKind.OpenRepositoryPicker, "healthActionOpenRepositoryPicker"),
            "port.reparse_point" or "port.unreadable"
                => (HealthCheckActionKind.OpenPortDirFolder, "healthActionOpenPortFolder"),
            "storage.disk_low" or "storage.cache_large" or "storage.reparse_point"
                => (HealthCheckActionKind.OpenGameDirSettings, "healthActionOpenStorage"),
            _ => (HealthCheckActionKind.None, null),
        };
    }

    internal static string? ResolveOptionalAdvice(Func<string, string> loc, string? code, string locale = "zh-CN")
    {
        ArgumentNullException.ThrowIfNull(loc);
        string trimmed = (code ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return null;

        string key = "healthAdvice_" + trimmed;
        string value = loc(key);
        if (!string.IsNullOrWhiteSpace(value) && !string.Equals(value, key, StringComparison.Ordinal))
            return value;

        (string Zh, string Hant, string En, string Ja)? fallback = trimmed.ToLowerInvariant() switch
        {
            "game.not_configured" or "game.dir_missing" or "game.exe_missing" => (
                "前往「目录与存储」重新选择包含 game_scarlett_master.exe 的目录，或点击自动扫描定位。",
                "前往「目錄與儲存」重新選擇包含 game_scarlett_master.exe 的目錄，或點擊自動掃描定位。",
                "Open Storage & paths to pick the folder containing game_scarlett_master.exe, or run auto-scan.",
                "「ストレージとパス」で game_scarlett_master.exe を含むフォルダーを選び直すか、自動スキャンを実行してください。"),
            "game.nested_directory" or "game.ambiguous_directory" => (
                "在「目录与存储」中直接指向游戏主程序所在的确切子目录。",
                "在「目錄與儲存」中直接指向遊戲主程式所在的確切子目錄。",
                "In Storage & paths, point directly to the exact subfolder containing the game executable.",
                "「ストレージとパス」で実行ファイル直下のサブフォルダーを直接指定してください。"),
            "game.archives_missing" or "game.archives_elsewhere" or "dependencies.title_dlls_missing" => (
                "打开游戏目录，核对原始游戏包的 .rpf 归档与随附 DLL 是否位于主程序同级目录。",
                "開啟遊戲目錄，核對原始遊戲包的 .rpf 歸檔與隨附 DLL 是否位於主程式同層目錄。",
                "Open the game folder and verify original .rpf archives and bundled DLLs sit alongside the executable.",
                "ゲームフォルダーを開き、元の .rpf と付属 DLL が実行ファイルと同じ階層にあるか確認してください。"),
            "port.not_installed" or "port.dir_missing" or "port.exe_missing" or "port.exe_invalid" or "port.exe_changed" => (
                "前往仓库选择器重新部署当前版本，或核对杀毒软件是否误删/隔离了端口文件。",
                "前往倉庫選擇器重新部署目前版本，或核對防毒軟體是否誤刪/隔離了連接埠檔案。",
                "Redeploy this version from the repository picker, and check if antivirus quarantined port files.",
                "リポジトリ選択からこのバージョンを再展開し、ウイルス対策ソフトによる隔離がないか確認してください。"),
            "dependencies.required_missing" or "dependencies.required_integrity" => (
                "前往仓库选择器重新校验并补齐此版本所需的运行库/依赖组件。",
                "前往倉庫選擇器重新校驗並補齊此版本所需的執行庫/相依元件。",
                "Open the repository picker to verify and install the missing required components for this build.",
                "リポジトリ選択から不足している必須コンポーネントを再検証・インストールしてください。"),
            "storage.disk_low" or "storage.cache_large" => (
                "前往「目录与存储」运行存储分析，清理旧版本安装包或过大的着色器缓存。",
                "前往「目錄與儲存」執行儲存分析，清理舊版本安裝包或過大的著色器快取。",
                "Open Storage & paths and run Storage analysis to clean old packages or oversized shader caches.",
                "「ストレージとパス」のストレージ分析から古いパッケージや肥大化したキャッシュを削除してください。"),
            _ => null,
        };
        if (fallback is not { } fb)
            return null;
        return locale switch
        {
            "zh-Hant" => fb.Hant,
            "en" => fb.En,
            "ja" => fb.Ja,
            _ => fb.Zh,
        };
    }

    internal static HealthCheckSummary BuildSummary(
        IReadOnlyList<LauncherHealthItem>? items,
        Func<string, string> loc,
        string locale = "zh-CN")
    {
        ArgumentNullException.ThrowIfNull(loc);
        var buckets = new Dictionary<string, List<HealthCheckResolvedItem>>(StringComparer.Ordinal);
        int passCount = 0;
        int warningCount = 0;
        int errorCount = 0;
        int unknownCount = 0;

        if (items is not null)
        {
            foreach (var item in items)
            {
                if (item is null)
                    continue;

                string area = NormalizeArea(item.Area);
                var level = Enum.IsDefined(item.Level) ? item.Level : LauncherHealthLevel.Unknown;
                switch (level)
                {
                    case LauncherHealthLevel.Pass:
                        passCount++;
                        break;
                    case LauncherHealthLevel.Warning:
                        warningCount++;
                        break;
                    case LauncherHealthLevel.Error:
                        errorCount++;
                        break;
                    default:
                        unknownCount++;
                        level = LauncherHealthLevel.Unknown;
                        break;
                }

                var (message, isUnknownCode) = ResolveResultMessage(loc, item.Code);
                string? advice = ResolveOptionalAdvice(loc, item.Code, locale);
                var (actionKind, actionLocKey) = ResolveAction(item.Code, level);
                var resolved = new HealthCheckResolvedItem(
                    area,
                    level,
                    LevelLocKey(level),
                    (item.Code ?? string.Empty).Trim(),
                    message,
                    advice,
                    isUnknownCode,
                    actionKind,
                    actionLocKey);

                if (!buckets.TryGetValue(area, out var list))
                {
                    list = [];
                    buckets[area] = list;
                }
                list.Add(resolved);
            }
        }

        var groups = new List<HealthCheckAreaGroup>();
        void AppendGroup(string areaKey)
        {
            if (!buckets.TryGetValue(areaKey, out var list) || list.Count == 0)
                return;
            var worst = LauncherHealthLevel.Pass;
            int worstRank = -1;
            foreach (var entry in list)
            {
                int rank = SeverityRank(entry.Level);
                if (rank > worstRank)
                {
                    worstRank = rank;
                    worst = entry.Level;
                }
            }
            groups.Add(new HealthCheckAreaGroup(areaKey, AreaLocKey(areaKey), worst, list));
        }

        foreach (string area in CanonicalAreas)
            AppendGroup(area);
        AppendGroup("unknown");

        LauncherHealthLevel overall;
        string adviceKey;
        if (errorCount > 0)
        {
            overall = LauncherHealthLevel.Error;
            adviceKey = "healthCheckAdviceError";
        }
        else if (warningCount > 0)
        {
            overall = LauncherHealthLevel.Warning;
            adviceKey = "healthCheckAdviceWarning";
        }
        else if (unknownCount > 0)
        {
            overall = LauncherHealthLevel.Unknown;
            adviceKey = "healthCheckAdviceUnknown";
        }
        else if (passCount > 0)
        {
            overall = LauncherHealthLevel.Pass;
            adviceKey = "healthCheckAdvicePass";
        }
        else
        {
            overall = LauncherHealthLevel.Unknown;
            adviceKey = "healthCheckEmptyResults";
        }

        return new HealthCheckSummary(
            passCount,
            warningCount,
            errorCount,
            unknownCount,
            overall,
            adviceKey,
            groups);
    }
}

/// <summary>
/// 完整健康检查的运行代次、取消令牌与作用域防串台追踪器。
/// 保证换仓、换当前版本、取消、关页、卸载占用或再次触发检查时，早先未完成的结果永不回写界面。
/// </summary>
internal sealed class HealthCheckRunTracker
{
    private CancellationTokenSource? _activeCts;
    private int _generation;
    private HealthCheckScope _scope = HealthCheckScope.ForEnvironment();
    private HealthCheckRunState _state = HealthCheckRunState.Idle;
    private IReadOnlyList<LauncherHealthItem> _items = [];
    private DateTimeOffset? _completedAt;

    internal int Generation => _generation;
    internal HealthCheckScope Scope => _scope;
    internal HealthCheckRunState State => _state;
    internal IReadOnlyList<LauncherHealthItem> Items => _items;
    internal DateTimeOffset? CompletedAt => _completedAt;
    internal bool IsRunning => _state == HealthCheckRunState.Running;

    internal (int Generation, CancellationToken Token) BeginRun(HealthCheckScope scope)
    {
        CancelAndDisposeActive();
        _generation++;
        _scope = scope;
        _state = HealthCheckRunState.Running;
        _items = [];
        _completedAt = null;
        _activeCts = new CancellationTokenSource();
        return (_generation, _activeCts.Token);
    }

    internal bool SyncScope(HealthCheckScope nextScope)
    {
        if (nextScope.Equals(_scope))
            return false;

        CancelAndDisposeActive();
        _generation++;
        _scope = nextScope;
        _state = HealthCheckRunState.Idle;
        _items = [];
        _completedAt = null;
        return true;
    }

    internal bool CancelByUser()
    {
        if (_state != HealthCheckRunState.Running)
            return false;

        CancelAndDisposeActive();
        _generation++;
        _state = HealthCheckRunState.Cancelled;
        _items = [];
        _completedAt = null;
        return true;
    }

    internal void Deactivate()
    {
        CancelAndDisposeActive();
        _generation++;
        if (_state == HealthCheckRunState.Running)
        {
            _state = HealthCheckRunState.Idle;
            _items = [];
            _completedAt = null;
        }
    }

    internal bool IsCurrent(int generation, HealthCheckScope expectedScope, CancellationToken token) =>
        generation == _generation &&
        !token.IsCancellationRequested &&
        _state == HealthCheckRunState.Running &&
        _scope.Equals(expectedScope);

    internal bool TryComplete(
        int generation,
        HealthCheckScope expectedScope,
        CancellationToken token,
        IReadOnlyList<LauncherHealthItem>? items,
        DateTimeOffset completedAt)
    {
        if (!IsCurrent(generation, expectedScope, token))
            return false;

        DisposeActiveWithoutCancel();
        _items = items is null ? [] : items.ToArray();
        _completedAt = completedAt;
        _state = HealthCheckRunState.Completed;
        return true;
    }

    internal bool TryFail(int generation, HealthCheckScope expectedScope, CancellationToken token)
    {
        if (!IsCurrent(generation, expectedScope, token))
            return false;

        DisposeActiveWithoutCancel();
        _items = [];
        _completedAt = null;
        _state = HealthCheckRunState.Failed;
        return true;
    }

    private void CancelAndDisposeActive()
    {
        var cts = _activeCts;
        _activeCts = null;
        if (cts is null)
            return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { cts.Dispose(); }
    }

    private void DisposeActiveWithoutCancel()
    {
        var cts = _activeCts;
        _activeCts = null;
        cts?.Dispose();
    }
}
