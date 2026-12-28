using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Engine;
using LauncherVI.Updates;

namespace LauncherVI.Mcp;

internal static partial class McpToolExecutor
{
    private static readonly LocalHardwareReader HardwareReader = new(LauncherBuildInfo.DisplayVersion, LauncherBuildInfo.Version);
    private static readonly McpFileSession StdioFileSession = new(McpFileAccessMode.Ask, approveSave: McpStdioSaveApproval.ConfirmAsync);
    private static readonly McpFileSession StdioReadOnlySession = new(McpFileAccessMode.ReadOnly);

    // A running external client must honor a downgrade, but never inherit FullAccess
    // or a grant from an in-app conversation.
    private static McpFileSession CurrentStdioSession =>
        LauncherAiSettingsStore.Load().FileAccessMode == McpFileAccessMode.ReadOnly ? StdioReadOnlySession : StdioFileSession;

    internal static JsonArray ListStdioTools()
    {
        var tools = McpToolDefinitions.BuildToolsArray();
        if (CurrentStdioSession.Mode == McpFileAccessMode.ReadOnly)
            McpToolDefinitions.RestrictToReadOnly(tools);
        return tools;
    }

    internal static Task<McpToolResult> ExecuteAsync(string toolName, JsonObject args, CancellationToken cancellation) =>
        ExecuteAsync(toolName, args, CurrentStdioSession, cancellation);

    internal static async Task<McpToolResult> ExecuteAsync(
        string toolName,
        JsonObject args,
        McpFileSession fileSession,
        CancellationToken cancellation)
    {
        if (fileSession.Mode == McpFileAccessMode.ReadOnly && !McpToolDefinitions.IsReadOnlyCall(toolName, args))
            return McpToolResult.Fail("read_only", "The current session permits only read-only operations.");

        if (McpFileTools.TryGetOperation(toolName, out McpFileOperation operation))
            return await McpFileTools.ExecuteAsync(operation, args, fileSession, McpLauncherFilePolicy.Load, cancellation).ConfigureAwait(false);

        return toolName switch
        {
            "get_launcher_status" => await GetLauncherStatusAsync(cancellation).ConfigureAwait(false),
            "get_active_context" => await ActiveContextAsync(args, cancellation).ConfigureAwait(false),
            "get_local_hardware" => McpToolResult.Ok(await GetLocalHardwareAsync(cancellation).ConfigureAwait(false)),
            "get_all_settings" => GetAllSettings(),
            "list_repositories" => await ListRepositoriesAsync(args, cancellation).ConfigureAwait(false),
            "get_diagnostics" => GetDiagnostics(args, cancellation),
            "list_saves_and_mods" => ListSavesAndMods(cancellation),
            "scan_saves_directory" => McpSaveTools.Scan(args, cancellation),
            "import_saves_from_directory" => await McpSaveTools.ImportAsync(args, fileSession, cancellation).ConfigureAwait(false),
            "check_updates" => await CheckUpdatesAsync(args, cancellation).ConfigureAwait(false),
            "update_settings" when args["directories"] is JsonObject dirs && dirs.ContainsKey("savesDir")
                => await McpSaveTools.ChangeDirectoryAsync(args, fileSession, cancellation).ConfigureAwait(false),
            "update_settings" => UpdateSettings(args),
            "update_repo_config" => UpdateRepoConfig(args),
            "manage_shader_cache" => ManageShaderCache(args),
            "backup_saves" => await BackupSavesAsync(args, cancellation).ConfigureAwait(false),
            "download_repository" => DownloadRepository(args),
            "delete_repository" => DeleteRepository(args),
            "open_launcher_page" => OpenLauncherPage(args),
            _ => McpToolResult.Fail("unknown_tool", $"Unknown tool: {toolName}")
        };
    }

    // ── 1. get_launcher_status ────────────────────────────────────────────

    private static async Task<JsonObject> GetLocalHardwareAsync(CancellationToken cancellation)
    {
        var load = McpMachineLoad.ReadAsync(cancellation);
        var hardware = await HardwareReader.ReadAsync(cancellation).ConfigureAwait(false);
        hardware["livePerformance"] = await load.ConfigureAwait(false);
        return hardware;
    }

    private static async Task<McpToolResult> GetLauncherStatusAsync(CancellationToken cancellation)
    {
        var hardware = await GetLocalHardwareAsync(cancellation).ConfigureAwait(false);
        var settings = LauncherSettingsStore.ReadSnapshot();
        string activeSavesDir = McpSaveTools.ActiveRoot(settings);
        var (gameRunning, gameProcs) = McpToolHelpers.DetectRunningGameProcesses(settings);
        var activeInstalled = settings.FindInstalled(settings.Ui.SelectedRepo);
        var installedBuilds = LauncherInstalledBuilds.Load();
        string selectedVersion = settings.Ui.SelectedVersion;
        bool selectedBuildPresent = !string.IsNullOrWhiteSpace(selectedVersion) &&
            LauncherInstalledBuilds.IsVersionInstalled(settings.Ui.SelectedRepo, selectedVersion);
        bool matchingPortPresent = activeInstalled is not null &&
            (string.IsNullOrWhiteSpace(selectedVersion) || string.Equals(activeInstalled.Version, selectedVersion, StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrWhiteSpace(activeInstalled.PortDir) && !string.IsNullOrWhiteSpace(activeInstalled.Exe) &&
            File.Exists(Path.Combine(activeInstalled.PortDir, activeInstalled.Exe));

        var uniqueInstalledRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string r in settings.Installed.Keys)
            uniqueInstalledRepos.Add(r);
        foreach (var b in installedBuilds)
            uniqueInstalledRepos.Add(b.Repo);

        var result = new JsonObject
        {
            ["ok"] = true,
            ["hardwareSummary"] = LocalHardwareReader.Summarize(hardware),
            ["livePerformance"] = hardware["livePerformance"]?.DeepClone(),
            ["launcherVersion"] = LauncherBuildInfo.DisplayVersion,
            ["fileVersion"] = LauncherBuildInfo.Version,
            ["os"] = new JsonObject
            {
                ["description"] = RuntimeInformation.OSDescription,
                ["architecture"] = RuntimeInformation.OSArchitecture.ToString(),
                ["framework"] = RuntimeInformation.FrameworkDescription,
                ["integrityLevel"] = LauncherIntegrity.Current.ToString(),
                ["isLowIntegrity"] = LauncherIntegrity.IsLow
            },
            ["activeRepository"] = new JsonObject
            {
                ["repoId"] = settings.Ui.SelectedRepo,
                ["selectedVersion"] = settings.Ui.SelectedVersion,
                ["installedVersion"] = selectedBuildPresent ? selectedVersion : matchingPortPresent ? activeInstalled!.Version : string.Empty,
                ["registeredPortVersion"] = activeInstalled?.Version ?? string.Empty,
                ["selectedEntryPresent"] = selectedBuildPresent || matchingPortPresent,
                ["buildBranch"] = activeInstalled?.BuildBranch ?? string.Empty,
                ["source"] = activeInstalled?.Source ?? string.Empty
            },
            ["directories"] = new JsonObject
            {
                ["dataDir"] = LauncherPaths.DataDir,
                ["dataDirOrigin"] = LauncherPaths.Origin.ToString(),
                ["deployRoot"] = settings.DeployRoot,
                ["effectivePortsDir"] = settings.EffectivePortsDir,
                ["shaderRoot"] = settings.ShaderRoot,
                ["effectiveShaderDir"] = settings.EffectiveShaderDir,
                ["gameDir"] = settings.GameDir,
                ["gameReady"] = LauncherRuntime.GameReady(),
                ["savesDir"] = activeSavesDir,
                ["effectiveSavesDir"] = activeSavesDir,
                ["effectiveSaveBackupDir"] = LauncherSaves.BackupDirOf(settings),
                ["savesDirOverride"] = settings.Saves.Dir,
                ["saveBackupDirOverride"] = settings.Saves.BackupDir,
                ["saveBackupDir"] = LauncherSaves.BackupDirOf(settings),
                ["logDir"] = LauncherPaths.LogDir
            },
            ["processes"] = new JsonObject
            {
                ["launcherGuiRunning"] = McpToolHelpers.IsLauncherGuiRunning(includeSelf: true),
                ["gameProcessRunning"] = gameRunning,
                ["runningGameProcesses"] = gameProcs
            },
            ["installedPortsCount"] = uniqueInstalledRepos.Count
        };
        return McpToolResult.Ok(result);
    }

    // ── 2. get_all_settings ───────────────────────────────────────────────

    private static McpToolResult GetAllSettings()
    {
        var settings = LauncherSettingsStore.ReadSnapshot();
        var appearance = LauncherAppearanceFile.Load();
        var connection = LauncherConnectionFile.Load();
        var activeParams = settings.EffectiveParamsFor(settings.Ui.SelectedRepo);

        var pinnedPages = new JsonArray();
        foreach (string p in appearance.PinnedSettingsPages)
            pinnedPages.Add(p);

        var precompileExtraArgs = new JsonArray();
        foreach (string a in settings.Precompile.ExtraArgs)
            precompileExtraArgs.Add(a);

        var repoOverrides = new JsonArray();
        foreach (string key in settings.RepoParams.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            repoOverrides.Add(key);

        var result = new JsonObject
        {
            ["ok"] = true,
            ["language"] = settings.Ui.Language,
            ["uiLabels"] = AppearanceUiLabels(appearance, settings.Ui.Language),
            ["appearance"] = new JsonObject
            {
                ["theme"] = appearance.Theme.ToString(),
                ["windowStyle"] = appearance.WindowStyle.ToString(),
                ["material"] = appearance.Material.ToString(),
                ["effectiveMaterial"] = appearance.EffectiveMaterial.ToString(),
                ["motionEffects"] = appearance.MotionEffects.ToString(),
                ["uiScale"] = appearance.UiScale,
                ["scaleMode"] = appearance.ScaleMode.ToString(),
                ["windowRatio"] = appearance.WindowRatio.ToString(),
                ["activeThemePackId"] = appearance.ActiveThemePackId,
                ["useLauncherIntro"] = appearance.UseLauncherIntro,
                ["useGameLoadingScreen"] = appearance.UseGameLoadingScreen,
                ["enableSettingsRail"] = appearance.EnableSettingsRail,
                ["pinnedSettingsPages"] = pinnedPages,
                ["canCustomizeBackgroundAccent"] = appearance.CanCustomizeBackgroundAccent,
                ["accentMode"] = appearance.EffectiveLauncherAccentId is null ? "wallpaper" : "custom",
                ["launcherAccentId"] = appearance.EffectiveLauncherAccentId,
                ["rememberWindowBounds"] = appearance.RememberWindowBounds
            },
            ["connection"] = new JsonObject
            {
                ["manualSource"] = connection.ManualSource == LauncherConnectionSource.Cc ? "CC" : "R2",
                ["automaticSource"] = connection.AutomaticSource,
                ["proxyMode"] = connection.ProxyMode.ToString(),
                ["proxyProtocol"] = connection.ProxyProtocol.ToString(),
                ["proxyHost"] = connection.ProxyHost,
                ["proxyPort"] = connection.ProxyPort,
                ["proxyDownloads"] = connection.ProxyDownloads,
                ["proxyWebsite"] = connection.ProxyWebsite
            },
            ["directories"] = new JsonObject
            {
                ["dataDir"] = LauncherPaths.DataDir,
                ["gameDir"] = settings.GameDir,
                ["gameExe"] = settings.GameExe,
                ["deployRoot"] = settings.DeployRoot,
                ["effectivePortsDir"] = settings.EffectivePortsDir,
                ["shaderRoot"] = settings.ShaderRoot,
                ["effectiveShaderDir"] = settings.EffectiveShaderDir,
                ["savesDir"] = settings.Saves.Dir,
                ["effectiveSavesDir"] = McpSaveTools.ActiveRoot(settings),
                ["effectiveSaveBackupDir"] = LauncherSaves.BackupDirOf(settings),
                ["savesDirOverride"] = settings.Saves.Dir,
                ["saveBackupDirOverride"] = settings.Saves.BackupDir,
                ["saveBackupDir"] = settings.Saves.BackupDir
            },
            ["precompile"] = new JsonObject
            {
                ["onLaunch"] = settings.Precompile.OnLaunch,
                ["cacheMode"] = settings.Precompile.CacheMode,
                ["versionIsolation"] = string.Equals(settings.Precompile.CacheMode, "perPort", StringComparison.Ordinal),
                ["jobs"] = settings.Precompile.Jobs,
                ["mode"] = settings.Precompile.Mode,
                ["extraArgs"] = precompileExtraArgs,
                ["clearOnVersionChange"] = settings.Precompile.ClearOnVersionChange,
                ["autoPruneCache"] = settings.Precompile.AutoPruneCache,
                ["autoPruneMaxGb"] = settings.Precompile.AutoPruneMaxGb
            },
            ["telemetry"] = new JsonObject
            {
                ["consentState"] = settings.Telemetry.ConsentState,
                ["consentVersion"] = settings.Telemetry.ConsentVersion,
                ["starScoutSynced"] = settings.Telemetry.StarScoutSynced
            },
            ["build"] = new JsonObject
            {
                ["sourceMode"] = settings.Build.SourceMode,
                ["jobs"] = settings.Build.Jobs,
                ["targetDir"] = settings.Build.TargetDir,
                ["keepSource"] = settings.Build.KeepSource,
                ["rustflags"] = settings.Build.Rustflags,
                ["autoUpdate"] = settings.Build.AutoUpdate
            },
            ["updates"] = new JsonObject
            {
                ["effectiveMode"] = settings.Updates.EffectiveMode(),
                ["autoCheck"] = settings.Updates.AutoCheck,
                ["intervalMinutes"] = settings.Updates.IntervalMinutes,
                ["autoApply"] = settings.Updates.AutoApply,
                ["skippedTag"] = settings.Updates.SkippedTag,
                ["skippedTags"] = string.IsNullOrWhiteSpace(settings.Updates.SkippedTag)
                    ? new JsonArray() : new JsonArray(settings.Updates.SkippedTag),
                ["notesRepo"] = settings.Updates.NotesRepo,
                ["autoProbeSource"] = settings.Updates.AutoProbeSource,
                ["preferredSource"] = settings.Updates.PreferredSource,
                ["lastCheckAt"] = settings.Updates.LastCheckAt
            },
            ["launch"] = new JsonObject
            {
                ["silent"] = settings.Launch.Silent,
                ["singleInstance"] = settings.Launch.SingleInstance,
                ["autoRetrySeriesS"] = settings.Launch.AutoRetrySeriesS,
                ["dismissNvidiaProfilePrompt"] = settings.Launch.DismissNvidiaProfilePrompt
            },
            ["saves"] = new JsonObject
            {
                ["dir"] = settings.Saves.Dir,
                ["backupDir"] = settings.Saves.BackupDir,
                ["autoBackup"] = settings.Saves.AutoBackup,
                ["keepBackups"] = settings.Saves.KeepBackups,
                ["activeSlot"] = settings.Saves.ActiveSlot,
                ["applyOnLaunch"] = settings.Saves.ApplyOnLaunch
            },
            ["ui"] = new JsonObject
            {
                ["selectedRepo"] = settings.Ui.SelectedRepo,
                ["selectedVersion"] = settings.Ui.SelectedVersion,
                ["logMode"] = settings.Ui.LogMode,
                ["scale"] = settings.Ui.Scale
            },
            ["activeRepoLaunchParams"] = SerializeLaunchParams(activeParams),
            ["globalLaunchParams"] = SerializeLaunchParams(settings.Params),
            ["repoParamsOverrides"] = repoOverrides,
            ["ai"] = LauncherAiSettingsStore.Load().ToSanitizedJson()
        };

        return McpToolResult.Ok(result);
    }

    private static JsonObject AppearanceUiLabels(LauncherAppearanceSettings appearance, string language)
    {
        // Use the same embedded resources, language override and accent lookup as SettingsPane.
        var text = new LauncherText(CultureInfo.CurrentUICulture, language);
        string? Label(string key)
        {
            string value = text.Get(key);
            return string.IsNullOrWhiteSpace(value) || value == key ? null : value;
        }
        string? accent = appearance.EffectiveLauncherAccentId;
        return new JsonObject
        {
            ["language"] = text.Language,
            ["theme"] = Label("appearance" + appearance.Theme),
            ["launcherAccentId"] = accent is null ? Label("themeColorFollowWallpaper") :
                accent.StartsWith('#') ? accent : Label(LauncherPreferenceLabels.Color(accent)),
            ["material"] = Label("appearance" + appearance.Material),
            ["effectiveMaterial"] = Label("appearance" + appearance.EffectiveMaterial),
            ["motionEffects"] = Label("appearanceMotion" + appearance.MotionEffects),
            ["scaleMode"] = Label("appearance" + appearance.ScaleMode),
            ["windowStyle"] = appearance.WindowStyle switch
            {
                AppearanceWindowStyle.Windows10 => "Windows 10", AppearanceWindowStyle.Windows11 => "Windows 11", _ => null
            },
            ["windowRatio"] = appearance.WindowRatio switch
            {
                AppearanceAspectRatio.Ratio16x9 => "16:9", AppearanceAspectRatio.Ratio16x10 => "16:10",
                AppearanceAspectRatio.Free => Label("appearanceWindowRatioFree"), _ => null
            }
        };
    }

    // ── 3. list_repositories ──────────────────────────────────────────────

    private static async Task<McpToolResult> ListRepositoriesAsync(JsonObject args, CancellationToken cancellation)
    {
        TryGetString(args, "repoId", out string filter);
        filter = filter.Trim();
        bool allBrands = true;
        int offset = 0, limit = filter.Length > 0 ? 20 : 3;
        if (args.ContainsKey("includeAllBrands") && !TryGetBool(args, "includeAllBrands", out allBrands) ||
            args.ContainsKey("versionOffset") && (!TryGetInt(args, "versionOffset", out offset) || offset is < 0 or > 100000) ||
            args.ContainsKey("versionLimit") && (!TryGetInt(args, "versionLimit", out limit) || limit is < 1 or > 50))
            return McpToolResult.Fail("invalid_arguments", "Expected includeAllBrands boolean, versionOffset 0–100000, versionLimit 1–50.");
        bool performance = TryGetBool(args, "includePerformance", out bool include) && include;
        var refresh = await McpRepositoryCatalog.RefreshAsync(cancellation).ConfigureAwait(false);
        var hardware = performance
            ? await HardwareReader.ReadAsync(cancellation).ConfigureAwait(false)
            : null;
        cancellation.ThrowIfCancellationRequested();

        var settings = LauncherSettingsStore.ReadSnapshot();
        var builds = LauncherInstalledBuilds.Load();

        var buildsByRepo = builds
            .GroupBy(b => b.Repo, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var allInstalledKeys = new HashSet<string>(settings.Installed.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (string key in buildsByRepo.Keys)
            allInstalledKeys.Add(key);

        var installedArray = new JsonArray();
        foreach (string repoId in allInstalledKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            cancellation.ThrowIfCancellationRequested();
            if (filter.Length > 0 && !LauncherRepositoryInstall.Same(filter, repoId))
                continue;
            settings.Installed.TryGetValue(repoId, out var port);
            buildsByRepo.TryGetValue(repoId, out var repoBuilds);
            string installPath = port?.PortDir ?? repoBuilds?.FirstOrDefault()?.Directory ?? string.Empty;
            string version = port?.Version ?? repoBuilds?.FirstOrDefault()?.Version ?? string.Empty;
            long diskBytes = !string.IsNullOrWhiteSpace(installPath) && Directory.Exists(installPath)
                ? LauncherPaths.DirSize(installPath, maxEntries: 30_000)
                : port?.SizeBytes ?? repoBuilds?.Sum(b => b.SizeBytes) ?? 0;

            var versionsArr = new JsonArray();
            if (repoBuilds is not null)
            {
                foreach (string v in repoBuilds.Select(b => b.Version).Distinct(StringComparer.OrdinalIgnoreCase))
                    versionsArr.Add(v);
            }
            else if (!string.IsNullOrWhiteSpace(version))
            {
                versionsArr.Add(version);
            }

            string name = repoId.Contains('/') ? repoId.Split('/')[^1] : repoId;
            installedArray.Add(new JsonObject
            {
                ["repoId"] = repoId,
                ["name"] = name,
                ["version"] = version,
                ["installPath"] = installPath,
                ["diskSizeBytes"] = diskBytes,
                ["diskSizeFormatted"] = LauncherPaths.FormatBytes(diskBytes),
                ["isActive"] = string.Equals(settings.Ui.SelectedRepo, repoId, StringComparison.OrdinalIgnoreCase),
                ["source"] = port?.Source ?? "repository",
                ["deployedAt"] = port?.DeployedAt ?? repoBuilds?.FirstOrDefault()?.InstalledAt ?? string.Empty,
                ["installedVersions"] = versionsArr
            });
        }

        return McpRepositoryCatalog.Describe(refresh, settings.Ui.Language, settings.Ui.SelectedRepo,
            allInstalledKeys, installedArray, filter, hardware, allBrands, offset, limit);
    }

    // ── 4. get_diagnostics ────────────────────────────────────────────────

    // The official assistant needs a count, never artifact names, log text, or a scan
    // of every shader cache. Keep this separate from the public get_diagnostics contract.
    internal static JsonObject CrashEvidence(JsonObject args, CancellationToken cancellation)
    {
        if (!McpDiagnosticLog.TryParse(args, out var query) || query.Keyword.Length == 0)
            throw new ArgumentException("Expected a crash log filter.", nameof(args));
        var settings = LauncherSettingsStore.ReadSnapshot();
        query.Read(LauncherPaths.LogFile, 0, line => LauncherDiagnostics.SanitizeText(line, settings.GameDir),
            out var page, cancellation);
        return new JsonObject { ["launcherPage"] = page, ["runtimeHealth"] = McpToolHelpers.CheckRuntimeHealth() };
    }

    private static McpToolResult GetDiagnostics(JsonObject args, CancellationToken cancellation)
    {
        if (args.ContainsKey("gameAssetsOnly"))
        {
            if (!TryGetBool(args, "gameAssetsOnly", out bool only) || (only && args.Count != 1))
                return McpToolResult.Fail("invalid_arguments", "Use gameAssetsOnly=true alone, without a path or log filters.");
            if (only)
            {
                cancellation.ThrowIfCancellationRequested();
                var current = LauncherSettingsStore.ReadSnapshot();
                string repo = current.Ui.SelectedRepo;
                string selected = string.IsNullOrWhiteSpace(current.Ui.SelectedVersion)
                    ? current.FindInstalled(repo)?.Version ?? "" : current.Ui.SelectedVersion;
                var contract = LauncherRuntime.RepositoryCatalog?.Find(repo)?.Versions.FirstOrDefault(v =>
                    string.Equals(v.Name, selected, StringComparison.OrdinalIgnoreCase));
                bool? needsGame = repo == LauncherLocalRepository.Id ? false :
                    contract is null ? null : LauncherVersionContract.NeedsGamePath(contract);
                bool disabled = LauncherLaunch.EnabledSets(current.Params.ExtraSets).Any(item =>
                    item.Name.Equals("DARNER_ARCHIVE_CHECK", StringComparison.OrdinalIgnoreCase) && item.Value.Trim() == "0") ||
                    current.Params.ExtraArgs.Any(arg => arg.Trim().Equals("DARNER_ARCHIVE_CHECK=0", StringComparison.OrdinalIgnoreCase));
                var policy = McpLauncherFilePolicy.ProtectedPaths();
                var assets = McpGameAssets.Inspect(current.GameDir, current.GameExe, needsGame, disabled,
                    path => policy.Blocks(path) || McpLauncherFilePolicy.IsBroadRoot(path), cancellation);
                return McpToolResult.Ok(new JsonObject { ["ok"] = true, ["gameAssets"] = assets });
            }
        }
        int logLines = 80;
        if (TryGetInt(args, "logLines", out int requestedLines))
            logLines = Math.Clamp(requestedLines, 1, 500);

        var settings = LauncherSettingsStore.ReadSnapshot();
        string Sanitize(string line) => LauncherDiagnostics.SanitizeText(line, settings.GameDir);

        if (!McpDiagnosticLog.TryParse(args, out var query))
            return McpToolResult.Fail("invalid_log_filter", "Check keyword, offset and the since/until time range.");
        var launcherLogTail = query.Read(LauncherPaths.LogFile, logLines, Sanitize, out var launcherPage, cancellation);

        // Check watchdog.log or update-helper.log
        string watchdogPath = Path.Combine(LauncherPaths.LogDir, "watchdog.log");
        if (!File.Exists(watchdogPath))
        {
            string? installDir = UpdateWatchdog.TryGetCurrentInstallDirectory();
            if (installDir is not null)
            {
                string helperLog = UpdateWatchdog.GetUpdateHelperLogPath(installDir);
                if (File.Exists(helperLog))
                    watchdogPath = helperLog;
            }
        }

        var watchdogLogTail = query.Read(watchdogPath, logLines, Sanitize, out var watchdogPage, cancellation);

        // Crash dumps & crash receipts (filenames only)
        var crashFiles = new JsonArray();
        void CollectCrashFiles(string dir)
        {
            if (!Directory.Exists(dir))
                return;
            try
            {
                foreach (var file in new DirectoryInfo(dir).EnumerateFiles()
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(50))
                {
                    string name = file.Name;
                    if (name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("crash", StringComparison.OrdinalIgnoreCase) ||
                        dir.Equals(LauncherPaths.CrashQueueDir, StringComparison.OrdinalIgnoreCase))
                    {
                        crashFiles.Add(new JsonObject
                        {
                            ["fileName"] = name,
                            ["sizeBytes"] = file.Length,
                            ["modifiedUtc"] = file.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture)
                        });
                    }
                }
            }
            catch
            {
            }
        }
        CollectCrashFiles(LauncherPaths.CrashQueueDir);
        CollectCrashFiles(LauncherPaths.LogDir);

        // Shader cache breakdown
        var shaderRoots = new JsonArray();
        long totalShaderBytes = 0;
        foreach (var (root, bytes) in LauncherShaderCleanup.MeasureRoots(LauncherPrecompile.ManagedShaderCacheRoots(settings)))
        {
            totalShaderBytes += bytes;
            shaderRoots.Add(new JsonObject
            {
                ["path"] = Sanitize(root),
                ["sizeBytes"] = bytes,
                ["sizeFormatted"] = LauncherPaths.FormatBytes(bytes)
            });
        }

        return McpToolResult.Ok(new JsonObject
        {
            ["ok"] = true,
            ["launcherLogTail"] = launcherLogTail,
            ["watchdogLogTail"] = watchdogLogTail,
            ["logPages"] = new JsonObject { ["launcher"] = launcherPage, ["watchdog"] = watchdogPage },
            ["crashArtifacts"] = crashFiles,
            ["shaderCache"] = new JsonObject
            {
                ["totalBytes"] = totalShaderBytes,
                ["totalFormatted"] = LauncherPaths.FormatBytes(totalShaderBytes),
                ["roots"] = shaderRoots
            },
            ["runtimeHealth"] = McpToolHelpers.CheckRuntimeHealth()
        });
    }

    // ── 5. list_saves_and_mods ────────────────────────────────────────────

    private static McpToolResult ListSavesAndMods(CancellationToken cancellation)
    {
        LauncherSettings settings;
        try { settings = McpSaveTools.ReadSettings(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return McpToolResult.Fail("settings_unavailable", "Cannot verify the current save settings.");
        }

        // Workshop mods & plugins
        var workshopRecords = LauncherWorkshopRegistry.Default().Load();
        var modsArray = new JsonArray();
        foreach (var rec in workshopRecords)
        {
            modsArray.Add(new JsonObject
            {
                ["id"] = rec.Id,
                ["kind"] = rec.Kind,
                ["sourceType"] = rec.SourceType,
                ["displayName"] = rec.EffectiveDisplayName,
                ["version"] = rec.Version,
                ["targetRepo"] = rec.TargetRepo,
                ["targetVersion"] = rec.TargetVersion,
                ["enabled"] = rec.Enabled,
                ["installLayout"] = rec.InstallLayout,
                ["installedPath"] = rec.InstalledPath,
                ["installedAt"] = rec.InstalledAt
            });
        }

        // Save slots & roots
        var saves = McpSaveTools.Describe(settings, LauncherSaves.DiscoverRoots(settings), cancellation);

        // Save backups
        string backupDir = LauncherSaves.BackupDirOf(settings);
        var backupsArray = new JsonArray();
        foreach (var (file, name, bytes, at) in LauncherSaves.ListBackups(backupDir))
        {
            var info = LauncherSaves.InspectBackup(file);
            backupsArray.Add(new JsonObject
            {
                ["name"] = name,
                ["path"] = file,
                ["sizeBytes"] = bytes,
                ["sizeFormatted"] = LauncherPaths.FormatBytes(bytes),
                ["fileCount"] = info.FileCount,
                ["slotCount"] = info.SlotCount,
                ["totalUncompressedBytes"] = info.TotalUncompressedBytes,
                ["status"] = info.Status,
                ["suspiciouslyEmpty"] = info.SuspiciouslyEmpty,
                ["createdUtc"] = at.ToString("o", CultureInfo.InvariantCulture)
            });
        }

        saves["backupDir"] = backupDir;
        saves["backups"] = backupsArray;
        return McpToolResult.Ok(new JsonObject
        {
            ["ok"] = true,
            ["workshopItems"] = modsArray,
            ["saves"] = saves
        });
    }

    // ── 6. check_updates ──────────────────────────────────────────────────

    private static async Task<McpToolResult> CheckUpdatesAsync(JsonObject args, CancellationToken cancellation)
    {
        int timeoutSeconds = 15;
        if (TryGetInt(args, "timeoutSeconds", out int reqTimeout))
            timeoutSeconds = Math.Clamp(reqTimeout, 3, 30);

        var settings = LauncherSettingsStore.ReadSnapshot();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        // 1) Launcher self-update check (read-only)
        var launcherUpdateObj = new JsonObject
        {
            ["currentVersion"] = LauncherBuildInfo.DisplayVersion,
            ["configured"] = UpdateTrustConfiguration.Compiled.IsConfigured,
            ["hasUpdate"] = false
        };

        if (UpdateTrustConfiguration.Compiled.IsConfigured)
        {
            try
            {
                using var online = new OnlineOperation(OnlineFeature.Updates, cts.Token);
                using var feed = new UpdateFeedClient(OnlineOperation.Guard(LauncherConnectionHttp.CreateHandler(
                    LauncherConnectionRuntime.Settings, LauncherNetworkScope.Download)));
                var release = await feed.CheckAsync(
                    LauncherBuildInfo.Version,
                    autoProbe: settings.Updates.AutoProbeSource,
                    preferredSourceLabel: string.IsNullOrWhiteSpace(settings.Updates.PreferredSource) ? null : settings.Updates.PreferredSource,
                    cancellationToken: cts.Token).ConfigureAwait(false);
                online.Complete(true);
                if (release is not null)
                {
                    launcherUpdateObj["hasUpdate"] = true;
                    launcherUpdateObj["latestVersion"] = release.Version;
                    launcherUpdateObj["channel"] = release.Channel;
                    launcherUpdateObj["packageFile"] = release.PackageFile;
                    launcherUpdateObj["packageSizeBytes"] = release.SizeBytes;
                }
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested && error is not OutOfMemoryException)
            {
                launcherUpdateObj["error"] = error is OperationCanceledException ? "timeout" : "launcher_check_failed";
                launcherUpdateObj["hasUpdate"] = null;
            }
        }

        // 2) Repository updates check (read-only — never mutates settings.json)
        var repoUpdatesArr = new JsonArray();
        string? repoCheckError = null;
        int checkedCount = 0;

        try
        {
            var installedByRepo = new Dictionary<string, List<InstalledBuild>>(StringComparer.OrdinalIgnoreCase);
            foreach (var build in LauncherInstalledBuilds.Load())
            {
                if (string.IsNullOrWhiteSpace(build.Repo) || string.IsNullOrWhiteSpace(build.Version))
                    continue;
                if (LauncherInstalledBuilds.Find(build.Repo, build.Version, build.BuildId) is null)
                    continue;
                if (!installedByRepo.TryGetValue(build.Repo, out var list))
                    installedByRepo[build.Repo] = list = [];
                list.Add(build);
            }
            foreach (var (repo, entry) in settings.Installed)
            {
                if (entry.IsAdopted || entry.IsBuilt || string.IsNullOrWhiteSpace(entry.Version))
                    continue;
                if (!installedByRepo.ContainsKey(repo))
                    installedByRepo[repo] = [new InstalledBuild { Repo = repo, Version = entry.Version }];
            }

            // A stale or retired-only snapshot cannot establish that a build is up to date.
            var refresh = installedByRepo.Count > 0
                ? await McpRepositoryCatalog.RefreshAsync(cts.Token).ConfigureAwait(false)
                : default;
            if (refresh.UsedFallback)
                repoCheckError = "catalog_unavailable";
            var adapters = LauncherGpuInventory.Detect();
            foreach (var (repo, builds) in installedByRepo)
            {
                if (refresh.UsedFallback || refresh.Catalog is null)
                    break;
                checkedCount++;
                var repository = refresh.Catalog.Find(repo);
                if (repository is null)
                    continue;
                var target = LauncherUpdates.FindCatalogUpdate(repository, builds, adapters);
                if (target is null)
                    continue;
                repoUpdatesArr.Add(new JsonObject
                {
                    ["repoId"] = repository.Repo,
                    ["currentVersion"] = target.Current.Name,
                    ["currentLabel"] = target.Current.DisplayName,
                    ["latestVersion"] = target.Latest.Name,
                    ["latestLabel"] = target.Latest.DisplayName,
                    ["publishedAt"] = target.Latest.BuiltAt
                });
            }
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested && error is not OutOfMemoryException)
        {
            repoCheckError = error is OperationCanceledException ? "timeout" : "catalog_check_failed";
        }

        var repoSection = new JsonObject
        {
            ["checkedCount"] = checkedCount,
            ["updates"] = repoUpdatesArr
        };
        if (repoCheckError is not null)
            repoSection["error"] = repoCheckError;

        cancellation.ThrowIfCancellationRequested();
        bool launcherFailed = launcherUpdateObj.ContainsKey("error");
        bool failed = repoCheckError is not null && (launcherFailed || !UpdateTrustConfiguration.Compiled.IsConfigured);
        var result = new JsonObject
        {
            ["ok"] = !failed,
            ["scope"] = "launcher_and_installed_repositories",
            ["status"] = failed ? "failed" : launcherFailed || repoCheckError is not null ? "partial" : "ready",
            ["checkedAtUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            ["launcherUpdate"] = launcherUpdateObj,
            ["repositoryUpdates"] = repoSection
        };
        if (failed)
            result["message"] = "Update checks failed. Use list_repositories to discover available repositories.";
        return new McpToolResult(result, IsError: failed);
    }

    // ── 7. update_settings ────────────────────────────────────────────────

    private static McpToolResult UpdateSettings(JsonObject args)
    {
        if (args.ContainsKey("telemetry"))
            return McpToolResult.Fail("user_consent_required", "Only the user can change telemetry consent in Launcher account settings.");

        // Validate on an unpublished copy. Reload() would expose partial changes to the GUI.
        var settings = LauncherSettingsStore.Load(persistMigration: false);
        var appearance = LauncherAppearanceFile.Load();
        var connection = LauncherConnectionFile.Load();

        bool settingsChanged = false;
        bool appearanceChanged = false;
        bool connectionChanged = false;
        var updatedFields = new JsonArray();

        // Language
        if (args.TryGetPropertyValue("language", out JsonNode? langNode) && langNode is not null)
        {
            if (langNode is not JsonValue lv || !lv.TryGetValue(out string? rawLang))
                return McpToolResult.Fail("invalid_language", "'language' must be a string.");
            string trimmed = rawLang.Trim();
            if (trimmed.Length > 0 && string.IsNullOrEmpty(LauncherText.NormalizeLanguage(trimmed)))
                return McpToolResult.Fail("invalid_language", $"Unsupported language '{trimmed}'. Allowed: \"\", \"zh-CN\", \"zh-Hant\", \"en\", \"ja\".");
            settings.Ui.Language = LauncherText.NormalizeLanguage(trimmed);
            settingsChanged = true;
            updatedFields.Add("language");
        }

        // Appearance
        if (args.TryGetPropertyValue("appearance", out JsonNode? appNode) && appNode is not null)
        {
            if (appNode is not JsonObject appObj)
                return McpToolResult.Fail("invalid_appearance", "'appearance' must be an object.");
            if (appObj.ContainsKey("useThemeColorOverride"))
                return McpToolResult.Fail("unsupported_setting", "useThemeColorOverride was removed. The launcher accent follows the background.");

            if (TryGetString(appObj, "theme", out string? themeStr))
            {
                if (!Enum.TryParse<AppearanceTheme>(themeStr, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                    return McpToolResult.Fail("invalid_theme", $"Invalid theme '{themeStr}'. Allowed: Light, Dark, System.");
                appearance = appearance with { Theme = parsed };
                appearanceChanged = true;
                updatedFields.Add("appearance.theme");
            }
            if (TryGetString(appObj, "windowStyle", out string? wsStr))
            {
                if (!Enum.TryParse<AppearanceWindowStyle>(wsStr, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                    return McpToolResult.Fail("invalid_window_style", $"Invalid windowStyle '{wsStr}'. Allowed: Windows10, Windows11.");
                appearance = appearance with { WindowStyle = parsed };
                appearanceChanged = true;
                updatedFields.Add("appearance.windowStyle");
            }
            if (TryGetString(appObj, "material", out string? matStr) || TryGetString(appObj, "backdrop", out matStr))
            {
                if (!Enum.TryParse<AppearanceMaterial>(matStr, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                    return McpToolResult.Fail("invalid_material", $"Invalid material '{matStr}'. Allowed: Solid, Mica, MicaAlt, AcrylicThin, AcrylicBase.");
                appearance = appearance with { Material = parsed };
                appearanceChanged = true;
                updatedFields.Add("appearance.material");
            }
            if (TryGetString(appObj, "motionEffects", out string? motStr))
            {
                if (!Enum.TryParse<AppearanceMotionEffects>(motStr, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                    return McpToolResult.Fail("invalid_motion_effects", $"Invalid motionEffects '{motStr}'. Allowed: Full, Speed.");
                appearance = appearance with { MotionEffects = parsed };
                appearanceChanged = true;
                updatedFields.Add("appearance.motionEffects");
            }
            if (TryGetInt(appObj, "uiScale", out int uiScale))
            {
                if (uiScale < LauncherAppearanceSettings.MinimumUiScale || uiScale > LauncherAppearanceSettings.MaximumUiScale)
                    return McpToolResult.Fail("invalid_ui_scale", $"uiScale must be between {LauncherAppearanceSettings.MinimumUiScale} and {LauncherAppearanceSettings.MaximumUiScale}.");
                appearance = appearance with { UiScale = uiScale, ScaleMode = AppearanceScaleMode.Custom };
                appearanceChanged = true;
                updatedFields.Add("appearance.uiScale");
            }
            if (TryGetString(appObj, "scaleMode", out string? scaleModeStr))
            {
                if (!Enum.TryParse<AppearanceScaleMode>(scaleModeStr, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                    return McpToolResult.Fail("invalid_scale_mode", $"Invalid scaleMode '{scaleModeStr}'. Allowed: System, Adaptive, Custom.");
                appearance = appearance with { ScaleMode = parsed };
                appearanceChanged = true;
                updatedFields.Add("appearance.scaleMode");
            }
            if (TryGetString(appObj, "windowRatio", out string? ratioStr))
            {
                if (!Enum.TryParse<AppearanceAspectRatio>(ratioStr, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                    return McpToolResult.Fail("invalid_window_ratio", $"Invalid windowRatio '{ratioStr}'. Allowed: Ratio16x9, Ratio16x10, Free.");
                appearance = appearance with { WindowRatio = parsed };
                appearanceChanged = true;
                updatedFields.Add("appearance.windowRatio");
            }
            if ((TryGetBool(appObj, "useLauncherIntro", out bool enableIntro) && enableIntro ||
                 TryGetBool(appObj, "useGameLoadingScreen", out bool enableLoading) && enableLoading) &&
                !LauncherThemeSupport.IsSupported)
                return McpToolResult.Fail("theme_unavailable", "Install or update WebView2 Runtime and restart Launcher VI to enable themes.");
            if (TryGetBool(appObj, "useLauncherIntro", out bool intro))
            {
                appearance = appearance with { UseLauncherIntro = intro };
                appearanceChanged = true;
                updatedFields.Add("appearance.useLauncherIntro");
            }
            if (TryGetBool(appObj, "useGameLoadingScreen", out bool loadingScreen))
            {
                appearance = appearance with { UseGameLoadingScreen = loadingScreen };
                appearanceChanged = true;
                updatedFields.Add("appearance.useGameLoadingScreen");
            }
            if (TryGetBool(appObj, "enableSettingsRail", out bool rail))
            {
                appearance = appearance with { EnableSettingsRail = rail };
                appearanceChanged = true;
                updatedFields.Add("appearance.enableSettingsRail");
            }
            if (TryGetBool(appObj, "rememberWindowBounds", out bool remBounds))
            {
                appearance = appearance with { RememberWindowBounds = remBounds };
                appearanceChanged = true;
                updatedFields.Add("appearance.rememberWindowBounds");
            }
            bool hasAccentId = appObj.TryGetPropertyValue("launcherAccentId", out JsonNode? accentNode);
            if (hasAccentId || appObj.ContainsKey("accentMode"))
            {
                string? accentId = appearance.EffectiveLauncherAccentId;
                if (hasAccentId)
                {
                    if (accentNode is not null && accentNode.GetValueKind() != JsonValueKind.String)
                        return McpToolResult.Fail("invalid_accent", "launcherAccentId must be a preset ID, an empty string or null.");
                    accentId = accentNode?.GetValue<string>().Trim();
                    if (string.IsNullOrEmpty(accentId))
                        accentId = null;
                    else if (!LauncherPalette.IsValidAccentPreset(accentId))
                    {
                        var presets = LauncherPalette.AccentPresetIds;
                        return McpToolResult.Fail("invalid_accent", $"Invalid launcherAccentId. Allowed: {string.Join(", ", presets)}.");
                    }
                }
                string mode = accentId is null ? "wallpaper" : "custom";
                if (appObj.ContainsKey("accentMode"))
                {
                    if (!TryGetString(appObj, "accentMode", out var requestedMode) ||
                        requestedMode is not ("wallpaper" or "custom") || (hasAccentId && requestedMode != mode))
                        return McpToolResult.Fail("invalid_accent", "Use wallpaper or custom with a matching launcherAccentId.");
                    mode = requestedMode;
                }
                if (mode == "custom" && !appearance.CanCustomizeBackgroundAccent)
                    return McpToolResult.Fail("custom_background_required", "A custom accent requires a custom background.");
                if (mode == "custom" && accentId is null)
                    return McpToolResult.Fail("invalid_accent", "Custom mode requires a launcherAccentId preset.");
                appearance = appearance with { AccentMode = mode, LauncherAccentId = mode == "custom" ? accentId : null };
                appearanceChanged = true;
                updatedFields.Add("appearance.launcherAccentId");
                updatedFields.Add("appearance.accentMode");
            }
            if (appObj.TryGetPropertyValue("pinnedSettingsPages", out JsonNode? pinnedNode) && pinnedNode is JsonArray pinnedArr)
            {
                var pages = pinnedArr.Select(n => n?.GetValue<string>() ?? string.Empty).Where(s => s.Length > 0).ToArray();
                appearance = appearance with { PinnedSettingsPages = LauncherAppearanceSettings.NormalizePinnedSettingsPages(pages) };
                appearanceChanged = true;
                updatedFields.Add("appearance.pinnedSettingsPages");
            }
        }

        // Connection
        if (args.TryGetPropertyValue("connection", out JsonNode? connNode) && connNode is not null)
        {
            if (connNode is not JsonObject connObj)
                return McpToolResult.Fail("invalid_connection", "'connection' must be an object.");

            if (TryGetString(connObj, "manualSource", out string? srcStr) || TryGetString(connObj, "downloadSource", out srcStr))
            {
                if (!Enum.TryParse<LauncherConnectionSource>(srcStr, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                    return McpToolResult.Fail("invalid_source", $"Invalid manualSource '{srcStr}'. Allowed: R2, CC.");
                connection = connection with { ManualSource = parsed };
                connectionChanged = true;
                updatedFields.Add("connection.manualSource");
            }
            if (TryGetBool(connObj, "automaticSource", out bool autoSrc))
            {
                connection = connection with { AutomaticSource = autoSrc };
                connectionChanged = true;
                updatedFields.Add("connection.automaticSource");
            }
            if (TryGetString(connObj, "proxyMode", out string? pmStr))
            {
                if (!Enum.TryParse<LauncherProxyMode>(pmStr, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                    return McpToolResult.Fail("invalid_proxy_mode", $"Invalid proxyMode '{pmStr}'. Allowed: Disabled, System, Custom.");
                connection = connection with { ProxyMode = parsed };
                connectionChanged = true;
                updatedFields.Add("connection.proxyMode");
            }
            if (TryGetString(connObj, "proxyUrl", out string? proxyUrl) && !string.IsNullOrWhiteSpace(proxyUrl))
            {
                if (!Uri.TryCreate(proxyUrl.Trim(), UriKind.Absolute, out var uri) ||
                    uri.UserInfo.Length != 0 ||
                    uri.Port is < 1 or > 65535 ||
                    !LauncherConnectionSettings.TryNormalizeHost(uri.Host, out string normalizedHost))
                    return McpToolResult.Fail("invalid_proxy_url", $"Invalid proxyUrl '{proxyUrl}'. Expected http(s)/socks5://host:port without credentials.");

                LauncherProxyProtocol proto = uri.Scheme.ToLowerInvariant() switch
                {
                    "http" => LauncherProxyProtocol.Http,
                    "https" => LauncherProxyProtocol.Https,
                    "socks5" => LauncherProxyProtocol.Socks5,
                    _ => (LauncherProxyProtocol)(-1)
                };
                if (!Enum.IsDefined(proto))
                    return McpToolResult.Fail("invalid_proxy_protocol", $"Unsupported proxy scheme '{uri.Scheme}'. Allowed: http, https, socks5.");

                connection = connection with
                {
                    ProxyMode = LauncherProxyMode.Custom,
                    ProxyProtocol = proto,
                    ProxyHost = normalizedHost,
                    ProxyPort = uri.Port
                };
                connectionChanged = true;
                updatedFields.Add("connection.proxyUrl");
            }
            if (TryGetString(connObj, "proxyProtocol", out string? ppStr))
            {
                if (!Enum.TryParse<LauncherProxyProtocol>(ppStr, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                    return McpToolResult.Fail("invalid_proxy_protocol", $"Invalid proxyProtocol '{ppStr}'. Allowed: Http, Https, Socks5.");
                connection = connection with { ProxyProtocol = parsed };
                connectionChanged = true;
                updatedFields.Add("connection.proxyProtocol");
            }
            if (TryGetString(connObj, "proxyHost", out string? phStr))
            {
                if (!LauncherConnectionSettings.TryNormalizeHost(phStr, out string host))
                    return McpToolResult.Fail("invalid_proxy_host", $"Invalid proxyHost '{phStr}'.");
                connection = connection with { ProxyHost = host };
                connectionChanged = true;
                updatedFields.Add("connection.proxyHost");
            }
            if (TryGetInt(connObj, "proxyPort", out int proxyPort))
            {
                if (proxyPort is < 1 or > 65535)
                    return McpToolResult.Fail("invalid_proxy_port", "proxyPort must be between 1 and 65535.");
                connection = connection with { ProxyPort = proxyPort };
                connectionChanged = true;
                updatedFields.Add("connection.proxyPort");
            }
            if (TryGetBool(connObj, "proxyDownloads", out bool pd))
            {
                connection = connection with { ProxyDownloads = pd };
                connectionChanged = true;
                updatedFields.Add("connection.proxyDownloads");
            }
            if (TryGetBool(connObj, "proxyWebsite", out bool pw))
            {
                connection = connection with { ProxyWebsite = pw };
                connectionChanged = true;
                updatedFields.Add("connection.proxyWebsite");
            }
        }

        // Directories (guarded against Low-IL / Program Files / System / Drive Root / Traversal)
        if (args.TryGetPropertyValue("directories", out JsonNode? dirNode) && dirNode is not null)
        {
            if (dirNode is not JsonObject dirObj)
                return McpToolResult.Fail("invalid_directories", "'directories' must be an object.");

            if (TryGetString(dirObj, "gameDir", out string? gameDir))
            {
                if (!McpToolHelpers.TryValidateDirectoryPath(gameDir, "gameDir", out string norm, out string err))
                    return McpToolResult.Fail("unsafe_directory", err);
                settings.SetGameDirectory(norm);
                settingsChanged = true;
                updatedFields.Add("directories.gameDir");
            }
            if (TryGetString(dirObj, "deployRoot", out string? deployRoot))
            {
                if (!McpToolHelpers.TryValidateDirectoryPath(deployRoot, "deployRoot", out string norm, out string err))
                    return McpToolResult.Fail("unsafe_directory", err);
                settings.DeployRoot = norm;
                settingsChanged = true;
                updatedFields.Add("directories.deployRoot");
            }
            if (TryGetString(dirObj, "shaderRoot", out string? shaderRoot))
            {
                if (!McpToolHelpers.TryValidateDirectoryPath(shaderRoot, "shaderRoot", out string norm, out string err))
                    return McpToolResult.Fail("unsafe_directory", err);
                if (!string.Equals(settings.ShaderRoot, norm, StringComparison.OrdinalIgnoreCase))
                    settings.ResetCacheProgress();
                settings.ShaderRoot = norm;
                settingsChanged = true;
                updatedFields.Add("directories.shaderRoot");
            }
            // savesDir is handled exclusively by McpSaveTools.ChangeDirectoryAsync,
            // with a dedicated confirmation and a fresh settings snapshot.
            if (TryGetString(dirObj, "saveBackupDir", out string? saveBackupDir))
            {
                if (!McpToolHelpers.TryValidateDirectoryPath(saveBackupDir, "saveBackupDir", out string norm, out string err))
                    return McpToolResult.Fail("unsafe_directory", err);
                settings.Saves.BackupDir = norm;
                settingsChanged = true;
                updatedFields.Add("directories.saveBackupDir");
            }
        }

        // Precompile & shader cache
        if (args.TryGetPropertyValue("precompile", out JsonNode? preNode) && preNode is not null)
        {
            if (preNode is not JsonObject preObj)
                return McpToolResult.Fail("invalid_precompile", "'precompile' must be an object.");

            if (TryGetBool(preObj, "onLaunch", out bool onLaunch))
            {
                settings.Precompile.OnLaunch = onLaunch;
                settingsChanged = true;
                updatedFields.Add("precompile.onLaunch");
            }
            if (TryGetString(preObj, "cacheMode", out string? cacheMode))
            {
                if (cacheMode is not ("perPort" or "shared"))
                    return McpToolResult.Fail("invalid_cache_mode", "cacheMode must be 'perPort' or 'shared'.");
                if (!string.Equals(settings.Precompile.CacheMode, cacheMode, StringComparison.Ordinal))
                    settings.ResetCacheProgress();
                settings.Precompile.CacheMode = cacheMode;
                settingsChanged = true;
                updatedFields.Add("precompile.cacheMode");
            }
            if (TryGetInt(preObj, "jobs", out int jobs))
            {
                if (jobs is < 0 or > 256)
                    return McpToolResult.Fail("invalid_jobs", "precompile.jobs must be between 0 and 256.");
                settings.Precompile.Jobs = jobs;
                settingsChanged = true;
                updatedFields.Add("precompile.jobs");
            }
            if (TryGetString(preObj, "mode", out string? mode))
            {
                if (!LauncherOptionSets.PrecompileModeValues.Contains(mode, StringComparer.Ordinal))
                    return McpToolResult.Fail("invalid_precompile_mode", $"precompile.mode must be one of: {string.Join(", ", LauncherOptionSets.PrecompileModeValues)}.");
                settings.Precompile.Mode = mode;
                settingsChanged = true;
                updatedFields.Add("precompile.mode");
            }
            if (TryGetBool(preObj, "clearOnVersionChange", out bool covc))
            {
                settings.Precompile.ClearOnVersionChange = covc;
                settingsChanged = true;
                updatedFields.Add("precompile.clearOnVersionChange");
            }
            if (TryGetBool(preObj, "autoPruneCache", out bool apc))
            {
                settings.Precompile.AutoPruneCache = apc;
                settingsChanged = true;
                updatedFields.Add("precompile.autoPruneCache");
            }
            if (TryGetInt(preObj, "autoPruneMaxGb", out int apMaxGb))
            {
                if (apMaxGb is < 1 or > 200)
                    return McpToolResult.Fail("invalid_auto_prune_max_gb", "precompile.autoPruneMaxGb must be between 1 and 200.");
                settings.Precompile.AutoPruneMaxGb = apMaxGb;
                settingsChanged = true;
                updatedFields.Add("precompile.autoPruneMaxGb");
            }
            if (preObj.TryGetPropertyValue("extraArgs", out JsonNode? extraArgsNode) && extraArgsNode is JsonArray extraArr)
            {
                settings.Precompile.ExtraArgs = extraArr
                    .Select(n => n?.GetValue<string>()?.Trim() ?? string.Empty)
                    .Where(s => s.Length > 0)
                    .Take(64)
                    .ToList();
                settingsChanged = true;
                updatedFields.Add("precompile.extraArgs");
            }
        }

        // Build
        if (args.TryGetPropertyValue("build", out JsonNode? buildNode) && buildNode is not null)
        {
            if (buildNode is not JsonObject buildObj)
                return McpToolResult.Fail("invalid_build", "'build' must be an object.");
            if (TryGetString(buildObj, "sourceMode", out string? sm))
            {
                if (sm is not ("auto" or "git" or "zip"))
                    return McpToolResult.Fail("invalid_source_mode", "build.sourceMode must be 'auto', 'git', or 'zip'.");
                settings.Build.SourceMode = sm;
                settingsChanged = true;
                updatedFields.Add("build.sourceMode");
            }
            if (TryGetInt(buildObj, "jobs", out int bJobs))
            {
                if (bJobs is < 0 or > 256)
                    return McpToolResult.Fail("invalid_jobs", "build.jobs must be between 0 and 256.");
                settings.Build.Jobs = bJobs;
                settingsChanged = true;
                updatedFields.Add("build.jobs");
            }
            if (TryGetString(buildObj, "targetDir", out string? td))
            {
                if (!McpToolHelpers.TryValidateDirectoryPath(td, "build.targetDir", out string norm, out string err))
                    return McpToolResult.Fail("unsafe_directory", err);
                settings.Build.TargetDir = norm;
                settingsChanged = true;
                updatedFields.Add("build.targetDir");
            }
            if (TryGetBool(buildObj, "keepSource", out bool ks))
            {
                settings.Build.KeepSource = ks;
                settingsChanged = true;
                updatedFields.Add("build.keepSource");
            }
            if (TryGetString(buildObj, "rustflags", out string? rf))
            {
                settings.Build.Rustflags = rf.Trim();
                settingsChanged = true;
                updatedFields.Add("build.rustflags");
            }
            if (TryGetBool(buildObj, "autoUpdate", out bool au))
            {
                settings.Build.AutoUpdate = au;
                settingsChanged = true;
                updatedFields.Add("build.autoUpdate");
            }
        }

        // Updates
        if (args.TryGetPropertyValue("updates", out JsonNode? updNode) && updNode is not null)
        {
            if (updNode is not JsonObject updObj)
                return McpToolResult.Fail("invalid_updates", "'updates' must be an object.");
            if (updObj.ContainsKey("skippedTags"))
            {
                if (updObj["skippedTags"] is not JsonArray tags || tags.Count > 1 ||
                    (tags.Count == 1 && (tags[0] is not JsonValue tag || !tag.TryGetValue<string>(out var name) ||
                        name.Length > 80 || !LauncherProtocol.IsSafeValue(name) || name.Trim() != name)))
                    return McpToolResult.Fail("invalid_skipped_tags", "Use [] to clear the skipped release or supply a single release tag.");
                settings.Updates.SkippedTag = tags.Count == 0 ? string.Empty : tags[0]!.GetValue<string>();
                settingsChanged = true;
                updatedFields.Add("updates.skippedTags");
            }
            if (TryGetBool(updObj, "autoCheck", out bool ac))
            {
                settings.Updates.AutoCheck = ac;
                settingsChanged = true;
                updatedFields.Add("updates.autoCheck");
            }
            if (TryGetInt(updObj, "intervalMinutes", out int im))
            {
                if (im is < 5 or > 1440)
                    return McpToolResult.Fail("invalid_interval", "updates.intervalMinutes must be between 5 and 1440.");
                settings.Updates.IntervalMinutes = im;
                settingsChanged = true;
                updatedFields.Add("updates.intervalMinutes");
            }
            if (TryGetBool(updObj, "autoApply", out bool aa))
            {
                settings.Updates.AutoApply = aa;
                settingsChanged = true;
                updatedFields.Add("updates.autoApply");
            }
            if (TryGetBool(updObj, "autoProbeSource", out bool aps))
            {
                settings.Updates.AutoProbeSource = aps;
                settingsChanged = true;
                updatedFields.Add("updates.autoProbeSource");
            }
            if (TryGetString(updObj, "preferredSource", out string? ps))
            {
                string trimmed = ps.Trim();
                string normalized = Engine.UpdateSettings.NormalizePreferredSource(trimmed);
                if (trimmed.Length > 0 && normalized.Length == 0)
                    return McpToolResult.Fail("invalid_preferred_source", $"updates.preferredSource must be empty or one of {string.Join(", ", Engine.UpdateSettings.SourceLabels)}.");
                settings.Updates.PreferredSource = normalized;
                settingsChanged = true;
                updatedFields.Add("updates.preferredSource");
            }
        }

        // Launch
        if (args.TryGetPropertyValue("launch", out JsonNode? launchNode) && launchNode is not null)
        {
            if (launchNode is not JsonObject launchObj)
                return McpToolResult.Fail("invalid_launch", "'launch' must be an object.");
            if (TryGetBool(launchObj, "silent", out bool silent))
            {
                settings.Launch.Silent = silent;
                settingsChanged = true;
                updatedFields.Add("launch.silent");
            }
            if (TryGetBool(launchObj, "singleInstance", out bool si))
            {
                settings.Launch.SingleInstance = si;
                settingsChanged = true;
                updatedFields.Add("launch.singleInstance");
            }
            if (TryGetBool(launchObj, "autoRetrySeriesS", out bool ar))
            {
                settings.Launch.AutoRetrySeriesS = ar;
                settingsChanged = true;
                updatedFields.Add("launch.autoRetrySeriesS");
            }
            if (TryGetBool(launchObj, "dismissNvidiaProfilePrompt", out bool dnp))
            {
                settings.Launch.DismissNvidiaProfilePrompt = dnp;
                settingsChanged = true;
                updatedFields.Add("launch.dismissNvidiaProfilePrompt");
            }
        }

        // Saves
        if (args.TryGetPropertyValue("saves", out JsonNode? savesNode) && savesNode is not null)
        {
            if (savesNode is not JsonObject savesObj)
                return McpToolResult.Fail("invalid_saves", "'saves' must be an object.");
            if (TryGetBool(savesObj, "autoBackup", out bool ab))
            {
                settings.Saves.AutoBackup = ab;
                settingsChanged = true;
                updatedFields.Add("saves.autoBackup");
            }
            if (TryGetInt(savesObj, "keepBackups", out int kb))
            {
                if (kb is < 0 or > 200)
                    return McpToolResult.Fail("invalid_keep_backups", "saves.keepBackups must be between 0 and 200.");
                settings.Saves.KeepBackups = kb;
                settingsChanged = true;
                updatedFields.Add("saves.keepBackups");
            }
            if (TryGetBool(savesObj, "applyOnLaunch", out bool aol))
            {
                settings.Saves.ApplyOnLaunch = aol;
                settingsChanged = true;
                updatedFields.Add("saves.applyOnLaunch");
            }
        }

        // UI flags
        if (args.TryGetPropertyValue("ui", out JsonNode? uiNode) && uiNode is not null)
        {
            if (uiNode is not JsonObject uiObj)
                return McpToolResult.Fail("invalid_ui", "'ui' must be an object.");
            if (TryGetBool(uiObj, "logMode", out bool lm))
            {
                settings.Ui.LogMode = lm;
                settingsChanged = true;
                updatedFields.Add("ui.logMode");
            }
            if (TryGetDouble(uiObj, "scale", out double sc))
            {
                if (!double.IsFinite(sc) || sc < 0.8 || sc > 1.25)
                    return McpToolResult.Fail("invalid_ui_scale", "ui.scale must be between 0.8 and 1.25.");
                settings.Ui.Scale = sc;
                settingsChanged = true;
                updatedFields.Add("ui.scale");
            }
        }

        if (!settingsChanged && !appearanceChanged && !connectionChanged)
            return McpToolResult.Fail("no_changes", "No recognized settings fields were provided.");

        var verifiedFiles = new JsonArray();
        McpToolResult SaveFailed(string file) => McpToolResult.Fail("save_failed",
            $"Could not save and verify {file}. Check current settings before retrying.",
            new JsonObject { ["unverifiedFile"] = file, ["verifiedFiles"] = verifiedFiles });
        if (settingsChanged)
        {
            if (!McpToolHelpers.SaveSettingsWithBackup(settings)) return SaveFailed("settings.json");
            verifiedFiles.Add("settings.json");
        }
        if (appearanceChanged)
        {
            if (!McpToolHelpers.SaveAppearanceVerified(appearance)) return SaveFailed("appearance.json");
            if (args["appearance"] is JsonObject patch && (patch.ContainsKey("launcherAccentId") || patch.ContainsKey("accentMode")))
            {
                var saved = LauncherAppearanceFile.Load();
                if (saved.LauncherAccentId != appearance.LauncherAccentId || saved.AccentMode != appearance.AccentMode)
                    return SaveFailed("appearance.json");
            }
            verifiedFiles.Add("appearance.json");
        }
        if (connectionChanged)
        {
            if (!McpToolHelpers.SaveConnectionVerified(connection)) return SaveFailed("connection.json");
            verifiedFiles.Add("connection.json");
        }

        bool guiNotified = McpToolHelpers.NotifyRunningGuiReloadSettings();

        return McpToolResult.Ok(new JsonObject
        {
            ["ok"] = true,
            ["updatedFields"] = updatedFields,
            ["persistedVerified"] = true,
            ["verifiedFiles"] = verifiedFiles,
            ["guiReloadVerified"] = false,
            ["settingsBackupPath"] = settingsChanged ? McpToolHelpers.ExistingBackup("settings.json") : null,
            ["appearanceBackupPath"] = appearanceChanged ? McpToolHelpers.ExistingBackup("appearance.json", "LAUNCHER_APPEARANCE_DIR") : null,
            ["connectionBackupPath"] = connectionChanged ? McpToolHelpers.ExistingBackup("connection.json", "LAUNCHER_CONNECTION_DIR") : null,
            ["guiReloadNotified"] = guiNotified
        });
    }

    // ── 8. update_repo_config ─────────────────────────────────────────────

    private static McpToolResult UpdateRepoConfig(JsonObject args)
    {
        var settings = LauncherSettingsStore.Load(persistMigration: false);
        bool changed = false;

        string targetRepo = settings.Ui.SelectedRepo;
        if (TryGetString(args, "repoId", out string? requestedRepo) && !string.IsNullOrWhiteSpace(requestedRepo))
        {
            string trimmedRepo = requestedRepo.Trim();
            if (!LauncherProtocol.IsSafeRepoId(trimmedRepo))
                return McpToolResult.Fail("invalid_repo_id", $"Invalid repoId '{trimmedRepo}'. Expected 'owner/name'.");
            targetRepo = trimmedRepo;
        }

        if (TryGetBool(args, "selectRepository", out bool selectRepo) && selectRepo)
        {
            if (string.IsNullOrWhiteSpace(targetRepo))
                return McpToolResult.Fail("missing_repo_id", "repoId is required when selectRepository=true.");
            if (!string.Equals(settings.Ui.SelectedRepo, targetRepo, StringComparison.OrdinalIgnoreCase))
                settings.Ui.SelectedVersion = string.Empty;
            settings.Ui.SelectedRepo = targetRepo;
            changed = true;
        }

        if (TryGetString(args, "selectedVersion", out string? selVersion))
        {
            if (!string.Equals(settings.Ui.SelectedRepo, targetRepo, StringComparison.OrdinalIgnoreCase))
                return McpToolResult.Fail("inactive_repository", "Select the target repository before changing its selectedVersion.");
            string trimmedVer = selVersion.Trim();
            if (trimmedVer.Length > 0 && !LauncherProtocol.IsSafeValue(trimmedVer))
                return McpToolResult.Fail("invalid_version", $"Invalid selectedVersion '{trimmedVer}'.");
            settings.Ui.SelectedVersion = trimmedVer;
            changed = true;
        }

        if (TryGetBool(args, "useRepoOverride", out bool useOverride))
        {
            if (string.IsNullOrWhiteSpace(targetRepo))
                return McpToolResult.Fail("missing_repo_id", "repoId (or an active selected repository) is required to toggle useRepoOverride.");
            settings.SetRepoParamsOverride(targetRepo, useOverride);
            changed = true;
        }

        if (args.TryGetPropertyValue("launchParams", out JsonNode? lpNode) && lpNode is not null)
        {
            if (lpNode is not JsonObject lpObj)
                return McpToolResult.Fail("invalid_launch_params", "'launchParams' must be an object.");

            LaunchParamsSettings targetParams = !string.IsNullOrWhiteSpace(targetRepo)
                ? settings.EffectiveParamsFor(targetRepo)
                : settings.Params;

            if (TryGetString(lpObj, "res", out string? res))
            {
                if (!LauncherOptionSets.ResValues.Contains(res.Trim(), StringComparer.Ordinal))
                    return McpToolResult.Fail("invalid_res", $"Invalid res '{res}'. Allowed: {string.Join(", ", LauncherOptionSets.ResValues)}.");
                targetParams.Res = res.Trim();
                changed = true;
            }
            if (TryGetString(lpObj, "dlss", out string? dlss))
            {
                if (!LauncherOptionSets.DlssValues.Contains(dlss.Trim(), StringComparer.Ordinal))
                    return McpToolResult.Fail("invalid_dlss", $"Invalid dlss '{dlss}'. Allowed: {string.Join(", ", LauncherOptionSets.DlssValues)}.");
                targetParams.Dlss = dlss.Trim();
                changed = true;
            }
            if (TryGetInt(lpObj, "framegen", out int fg))
            {
                if (fg is < 0 or > 6)
                    return McpToolResult.Fail("invalid_framegen", "framegen must be between 0 and 6.");
                targetParams.Framegen = fg;
                targetParams.FramegenReady = fg > 0;
                changed = true;
            }
            if (TryGetString(lpObj, "fgType", out string? fgType))
            {
                if (!LauncherOptionSets.FgTypeValues.Contains(fgType.Trim(), StringComparer.Ordinal))
                    return McpToolResult.Fail("invalid_fg_type", $"Invalid fgType '{fgType}'. Allowed: {string.Join(", ", LauncherOptionSets.FgTypeValues)}.");
                targetParams.FgType = fgType.Trim();
                changed = true;
            }
            if (TryGetInt(lpObj, "fps", out int fps))
            {
                if (fps is < 30 or > 1000)
                    return McpToolResult.Fail("invalid_fps", "fps must be between 30 and 1000.");
                targetParams.Fps = fps;
                changed = true;
            }
            if (TryGetString(lpObj, "rayTracing", out string? rt))
            {
                if (!LauncherOptionSets.RayTracingValues.Contains(rt.Trim(), StringComparer.Ordinal))
                    return McpToolResult.Fail("invalid_ray_tracing", $"Invalid rayTracing '{rt}'. Allowed: {string.Join(", ", LauncherOptionSets.RayTracingValues)}.");
                targetParams.RayTracing = rt.Trim();
                changed = true;
            }
            if (TryGetString(lpObj, "textureQuality", out string? tq))
            {
                if (!LauncherOptionSets.TextureQualityValues.Contains(tq.Trim(), StringComparer.Ordinal))
                    return McpToolResult.Fail("invalid_texture_quality", $"Invalid textureQuality '{tq}'. Allowed: {string.Join(", ", LauncherOptionSets.TextureQualityValues)}.");
                targetParams.TextureQuality = tq.Trim();
                changed = true;
            }
            if (TryGetString(lpObj, "vsync", out string? vsync) || TryGetString(lpObj, "vSync", out vsync))
            {
                if (!LauncherOptionSets.VSyncValues.Contains(vsync.Trim(), StringComparer.Ordinal))
                    return McpToolResult.Fail("invalid_vsync", $"Invalid vsync '{vsync}'. Allowed: {string.Join(", ", LauncherOptionSets.VSyncValues)}.");
                targetParams.VSync = vsync.Trim();
                changed = true;
            }
            if (TryGetBool(lpObj, "seriesS", out bool seriesS))
            {
                targetParams.SeriesS = seriesS;
                changed = true;
            }
            if (TryGetBool(lpObj, "overrideGameSettings", out bool ogs))
            {
                targetParams.OverrideGameSettings = ogs;
                changed = true;
            }
            if (lpObj.TryGetPropertyValue("extraSets", out JsonNode? extraSetsNode) && extraSetsNode is JsonArray setsArr)
            {
                var list = new List<LaunchSetEntry>();
                foreach (JsonNode? item in setsArr.Take(64))
                {
                    if (item is not JsonObject setObj)
                        return McpToolResult.Fail("invalid_extra_sets", "Each entry in extraSets must be an object with { name, value, enabled }.");
                    if (!TryGetString(setObj, "name", out string? name) || string.IsNullOrWhiteSpace(name))
                        return McpToolResult.Fail("invalid_extra_sets", "Each extraSets entry requires a non-empty 'name'.");
                    string val = TryGetString(setObj, "value", out string? v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : "1";
                    bool enabled = !TryGetBool(setObj, "enabled", out bool en) || en;
                    list.Add(new LaunchSetEntry { Name = name.Trim(), Value = val, Enabled = enabled });
                }
                targetParams.ExtraSets = list;
                changed = true;
            }
            if (lpObj.TryGetPropertyValue("extraArgs", out JsonNode? extraArgsNode) && extraArgsNode is JsonArray argsArr)
            {
                targetParams.ExtraArgs = argsArr
                    .Select(n => n?.GetValue<string>()?.Trim() ?? string.Empty)
                    .Where(s => s.Length > 0)
                    .Take(64)
                    .ToList();
                changed = true;
            }

            if (!string.IsNullOrWhiteSpace(targetRepo))
                settings.SyncParamsToLaunchProfile(targetRepo);
        }

        if (!changed)
            return McpToolResult.Fail("no_changes", "No recognized repository config fields were provided.");

        if (!McpToolHelpers.SaveSettingsWithBackup(settings))
            return McpToolResult.Fail("save_failed", "Could not save and verify repository settings.");

        bool guiNotified = McpToolHelpers.NotifyRunningGuiReloadSettings();

        return McpToolResult.Ok(new JsonObject
        {
            ["ok"] = true,
            ["persistedVerified"] = true,
            ["guiReloadVerified"] = false,
            ["activeRepoId"] = settings.Ui.SelectedRepo,
            ["selectedVersion"] = settings.Ui.SelectedVersion,
            ["targetRepoId"] = targetRepo,
            ["usingRepoOverride"] = settings.HasRepoParamsOverride(targetRepo),
            ["effectiveParams"] = SerializeLaunchParams(settings.EffectiveParamsFor(targetRepo)),
            ["settingsBackupPath"] = McpToolHelpers.ExistingBackup("settings.json"),
            ["guiReloadNotified"] = guiNotified
        });
    }

    // ── 9. manage_shader_cache ────────────────────────────────────────────

    private static McpToolResult ManageShaderCache(JsonObject args)
    {
        if (!TryGetString(args, "action", out string? actionRaw) || string.IsNullOrWhiteSpace(actionRaw))
            return McpToolResult.Fail("missing_action", "'action' is required (inspect | prune_old | clear_repo | clear_all).");

        string action = actionRaw.Trim().ToLowerInvariant();
        if (action is not ("inspect" or "prune_old" or "clear_repo" or "clear_all"))
            return McpToolResult.Fail("invalid_action", $"Unsupported action '{action}'. Allowed: inspect, prune_old, clear_repo, clear_all.");

        bool dryRun = McpToolDefinitions.IsShaderCachePreview(args);
        var settings = LauncherSettingsStore.Load(persistMigration: false);

        if (action != "inspect" && !dryRun)
        {
            var (gameRunning, gameProcs) = McpToolHelpers.DetectRunningGameProcesses(settings);
            if (gameRunning)
            {
                return McpToolResult.Fail(
                    "game_running",
                    "Cannot modify or clear shader cache while a game process is running.",
                    new JsonObject { ["runningGameProcesses"] = gameProcs });
            }
        }

        var managedRoots = LauncherPrecompile.ManagedShaderCacheRoots(settings);
        string DisplayPath(string path) => LauncherDiagnostics.SanitizeText(path, settings.GameDir);
        string[] protectedPaths = [settings.GameDir, LauncherPaths.SaveBackupDir];

        if (action == "inspect")
        {
            var rootsArr = new JsonArray();
            long totalBytes = 0;
            foreach (var (root, size) in LauncherShaderCleanup.MeasureRoots(managedRoots))
            {
                totalBytes += size;
                rootsArr.Add(new JsonObject
                {
                    ["path"] = DisplayPath(root),
                    ["sizeBytes"] = size,
                    ["sizeFormatted"] = LauncherPaths.FormatBytes(size)
                });
            }
            return McpToolResult.Ok(new JsonObject
            {
                ["ok"] = true,
                ["action"] = "inspect",
                ["sizeScope"] = "exclusive_per_root_including_non_prunable_files",
                ["totalBytes"] = totalBytes,
                ["totalFormatted"] = LauncherPaths.FormatBytes(totalBytes),
                ["autoPruneCache"] = settings.Precompile.AutoPruneCache,
                ["autoPruneMaxGb"] = settings.Precompile.AutoPruneMaxGb,
                ["roots"] = rootsArr
            });
        }

        if (action == "prune_old")
        {
            int maxGb = settings.Precompile.AutoPruneMaxGb;
            if (TryGetInt(args, "maxGb", out int reqMaxGb))
            {
                if (reqMaxGb is < 1 or > 200)
                    return McpToolResult.Fail("invalid_max_gb", "maxGb must be between 1 and 200.");
                maxGb = reqMaxGb;
            }
            long maxBytes = maxGb * 1024L * 1024L * 1024L;
            var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pruneRes = LauncherShaderCleanup.PruneOldest(managedRoots, maxBytes, protectedPaths,
                preview: dryRun, affectedDirectories: affected);
            long currentBytes = pruneRes.TotalBeforeBytes;
            var directories = new JsonArray();
            foreach (var directory in affected.Order(StringComparer.OrdinalIgnoreCase).Take(100))
                directories.Add(DisplayPath(directory));

            if (dryRun)
            {
                long estimatedExcess = Math.Max(0, currentBytes - maxBytes);
                return McpToolResult.Ok(new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "prune_old",
                    ["dryRun"] = true,
                    ["maxGb"] = maxGb,
                    ["currentBytes"] = currentBytes,
                    ["currentFormatted"] = LauncherPaths.FormatBytes(currentBytes),
                    ["wouldPrune"] = currentBytes > maxBytes,
                    ["targets"] = directories,
                    ["targetsTruncated"] = affected.Count > directories.Count,
                    ["estimatedFreedBytes"] = pruneRes.FreedBytes,
                    ["estimatedFiles"] = pruneRes.Files,
                    ["estimatedExcessBytes"] = estimatedExcess,
                    ["rootsCount"] = managedRoots.Count
                });
            }

            return CleanupResult(new JsonObject
            {
                ["action"] = "prune_old",
                ["targets"] = directories,
                ["targetsTruncated"] = affected.Count > directories.Count,
                ["dryRun"] = false,
                ["maxGb"] = maxGb,
                ["totalBeforeBytes"] = pruneRes.TotalBeforeBytes,
                ["remainingBytes"] = pruneRes.RemainingBytes,
                ["deletedFiles"] = pruneRes.Files,
                ["freedBytes"] = pruneRes.FreedBytes,
                ["freedFormatted"] = LauncherPaths.FormatBytes(pruneRes.FreedBytes),
                ["failedFiles"] = pruneRes.Failed
            }, pruneRes.Failed > 0 || pruneRes.RemainingBytes > maxBytes);
        }

        if (action == "clear_repo")
        {
            string repoId = TryGetString(args, "repoId", out string? r) && !string.IsNullOrWhiteSpace(r)
                ? r.Trim()
                : settings.Ui.SelectedRepo;
            if (string.IsNullOrWhiteSpace(repoId) || !LauncherProtocol.IsSafeRepoId(repoId))
                return McpToolResult.Fail("invalid_repo_id", "A valid repoId (owner/name) is required for clear_repo.");

            string cacheDir = LauncherPrecompile.PortCacheDir(settings, repoId);
            if (dryRun)
            {
                long size;
                try { size = LauncherShaderCleanup.PreviewClear(cacheDir, LauncherPipelineWarmup.IsLarpRepo(repoId), protectedPaths).Bytes; }
                catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    return McpToolResult.Fail("cache_unavailable", "The cache directory is unavailable or protected.");
                }
                return McpToolResult.Ok(new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "clear_repo",
                    ["dryRun"] = true,
                    ["repoId"] = repoId,
                    ["targetDir"] = DisplayPath(cacheDir),
                    ["targets"] = new JsonArray(DisplayPath(cacheDir)),
                    ["exists"] = Directory.Exists(cacheDir),
                    ["estimatedBytes"] = size,
                    ["estimatedFormatted"] = LauncherPaths.FormatBytes(size)
                });
            }

            LauncherShaderCleanup.Result cleared;
            try
            {
                cleared = LauncherShaderCleanup.Clear(cacheDir, LauncherPipelineWarmup.IsLarpRepo(repoId), protectedPaths);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return McpToolResult.Fail("cache_unavailable", "The cache directory is unavailable or protected.");
            }
            settings.ForgetShaderCompiled(repoId);
            return CleanupResult(new JsonObject
            {
                ["action"] = "clear_repo",
                ["dryRun"] = false,
                ["repoId"] = repoId,
                ["targetDir"] = DisplayPath(cacheDir),
                ["targets"] = new JsonArray(DisplayPath(cacheDir)),
                ["deletedFiles"] = cleared.Files,
                ["freedBytes"] = cleared.Bytes,
                ["freedFormatted"] = LauncherPaths.FormatBytes(cleared.Bytes),
                ["failedFiles"] = cleared.Failed
            }, cleared.Failed > 0, settings);
        }

        // clear_all
        if (dryRun)
        {
            var targets = new JsonArray();
            long totalBytes = 0;
            foreach (string root in managedRoots)
            {
                long size;
                try { size = LauncherShaderCleanup.PreviewClear(root, larp: true, protectedPaths).Bytes; }
                catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    targets.Add(new JsonObject { ["path"] = DisplayPath(root), ["reason"] = "cache_unavailable" });
                    continue;
                }
                totalBytes += size;
                targets.Add(new JsonObject
                {
                    ["path"] = DisplayPath(root),
                    ["sizeBytes"] = size,
                    ["sizeFormatted"] = LauncherPaths.FormatBytes(size)
                });
            }
            return McpToolResult.Ok(new JsonObject
            {
                ["ok"] = true,
                ["action"] = "clear_all",
                ["dryRun"] = true,
                ["estimatedBytes"] = totalBytes,
                ["estimatedFormatted"] = LauncherPaths.FormatBytes(totalBytes),
                ["targets"] = targets
            });
        }

        long totalFreed = 0;
        int totalFiles = 0;
        int totalFailed = 0;
        int failedRoots = 0;
        foreach (string root in managedRoots)
        {
            try
            {
                var res = LauncherShaderCleanup.Clear(root, larp: true, protectedPaths);
                totalFreed += res.Bytes;
                totalFiles += res.Files;
                totalFailed += res.Failed;
                if (res.Failed > 0) failedRoots++;
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                failedRoots++;
            }
        }
        foreach (string repo in settings.Installed.Keys.ToArray())
            settings.ForgetShaderCompiled(repo);
        return CleanupResult(new JsonObject
        {
            ["action"] = "clear_all",
            ["dryRun"] = false,
            ["rootsCleared"] = managedRoots.Count - failedRoots,
            ["failedRoots"] = failedRoots,
            ["deletedFiles"] = totalFiles,
            ["freedBytes"] = totalFreed,
            ["freedFormatted"] = LauncherPaths.FormatBytes(totalFreed),
            ["failedFiles"] = totalFailed
        }, failedRoots > 0, settings);
    }

    private static McpToolResult CleanupResult(JsonObject result, bool incomplete, LauncherSettings? settings = null)
    {
        if (settings is not null)
        {
            bool saved = McpToolHelpers.SaveSettingsWithBackup(settings);
            result["persistedVerified"] = saved;
            result["guiReloadNotified"] = saved && McpToolHelpers.NotifyRunningGuiReloadSettings();
            if (!saved)
                return McpToolResult.Fail("save_failed", "Cache cleanup ran, but its settings could not be verified.", result);
        }
        if (incomplete)
            return McpToolResult.Fail("cleanup_incomplete", "Cache cleanup was incomplete. Check the counts before retrying.", result);
        result["ok"] = true;
        return McpToolResult.Ok(result);
    }

    // ── 10. backup_saves ──────────────────────────────────────────────────

    private static async Task<McpToolResult> BackupSavesAsync(JsonObject args, CancellationToken cancellation)
    {
        // The archive worker must not share a mutable save profile with the settings page.
        cancellation.ThrowIfCancellationRequested();
        var settings = LauncherSettingsStore.ReadSnapshot();
        var (gameRunning, gameProcs) = McpToolHelpers.DetectRunningGameProcesses(settings);
        if (gameRunning)
        {
            return McpToolResult.Fail(
                "game_running",
                "Cannot back up saves while a game process is running.",
                new JsonObject { ["runningGameProcesses"] = gameProcs });
        }

        string label = string.Empty;
        if (TryGetString(args, "label", out string? rawLabel) && !string.IsNullOrWhiteSpace(rawLabel))
        {
            if (!McpToolHelpers.IsSafeLabel(rawLabel))
                return McpToolResult.Fail("invalid_label", "label must be 1-32 alphanumeric, '.', '_', or '-' characters.");
            label = rawLabel.Trim();
        }

        string? savesDir = null;
        if (TryGetString(args, "repoId", out string? repoId) && !string.IsNullOrWhiteSpace(repoId))
        {
            if (!LauncherProtocol.IsSafeRepoId(repoId.Trim()))
                return McpToolResult.Fail("invalid_repo_id", $"Invalid repoId '{repoId}'.");
            savesDir = LauncherSaves.ResolveSavesDirFor(settings, repoId.Trim());
        }

        var backup = await LauncherSaves.RunArchiveAsync(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return LauncherSaves.Backup(settings, savesDir, label, beforePublish: () =>
            {
                cancellation.ThrowIfCancellationRequested();
                return null;
            });
        }).ConfigureAwait(false);
        if (backup.FailureOperation == "SaveBusy")
            return McpToolResult.Fail("game_running_or_busy", "Close the game and finish any ongoing save operation first.");
        if (!backup.Ok)
            return McpToolResult.Fail("backup_failed", backup.Error);
        try
        {
            using var archive = System.IO.Compression.ZipFile.OpenRead(backup.File);
            if (archive.Entries.Count == 0 || new FileInfo(backup.File).Length != backup.Bytes)
                return McpToolResult.Fail("backup_unverified", "The save archive is empty or changed after creation.");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return McpToolResult.Fail("backup_unverified", "The save archive could not be reopened after backup rotation.");
        }

        var pruned = new JsonArray();
        foreach (string rem in backup.Removed)
            pruned.Add(rem);

        return McpToolResult.Ok(new JsonObject
        {
            ["ok"] = true,
            ["backupFile"] = backup.File,
            ["sizeBytes"] = backup.Bytes,
            ["sizeFormatted"] = LauncherPaths.FormatBytes(backup.Bytes),
            ["savesDir"] = backup.SavesDir,
            ["prunedOldBackups"] = pruned
        });
    }

    // ── 11. download_repository ───────────────────────────────────────────

    private static McpToolResult DownloadRepository(JsonObject args)
    {
        if (!TryGetString(args, "repoId", out string? repoRaw) || string.IsNullOrWhiteSpace(repoRaw))
            return McpToolResult.Fail("missing_repo_id", "'repoId' is required.");

        string repoId = repoRaw.Trim();
        if (!LauncherProtocol.IsSafeRepoId(repoId))
            return McpToolResult.Fail("invalid_repo_id", $"Invalid repoId '{repoId}'. Expected 'owner/name'.");

        string? version = null;
        if (TryGetString(args, "version", out string? verRaw) && !string.IsNullOrWhiteSpace(verRaw))
        {
            if (!LauncherProtocol.IsSafeValue(verRaw))
                return McpToolResult.Fail("invalid_version", $"Invalid version '{verRaw}'.");
            version = verRaw.Trim();
        }

        string? source = null;
        if (TryGetString(args, "source", out string? srcRaw) && !string.IsNullOrWhiteSpace(srcRaw))
        {
            if (!LauncherProtocol.IsSafeSource(srcRaw))
                return McpToolResult.Fail("invalid_source", $"Invalid source '{srcRaw}'.");
            source = srcRaw.Trim().ToLowerInvariant();
        }

        var request = new LauncherProtocolRequest(
            LauncherProtocolActivation.DownloadRepo,
            Target: repoId,
            Version: version,
            Source: source);

        return DispatchUiRequest(request, "download_requested", new JsonObject
        {
            ["installationVerified"] = false,
            ["repoId"] = repoId,
            ["version"] = version,
            ["source"] = source
        });
    }

    // ── 12. delete_repository (STRICT USER-CONFIRMATION GATE) ─────────────

    private static McpToolResult DeleteRepository(JsonObject args)
    {
        if (!TryGetString(args, "repoId", out string? repoRaw) || string.IsNullOrWhiteSpace(repoRaw))
            return McpToolResult.Fail("missing_repo_id", "'repoId' is required.");

        string repoId = repoRaw.Trim();
        if (!LauncherProtocol.IsSafeRepoId(repoId))
            return McpToolResult.Fail("invalid_repo_id", $"Invalid repoId '{repoId}'. Expected 'owner/name'.");

        var settings = LauncherSettingsStore.ReadSnapshot();
        var installedPort = settings.FindInstalled(repoId);
        var installedBuilds = LauncherInstalledBuilds.Load()
            .Where(b => string.Equals(b.Repo, repoId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (installedPort is null && installedBuilds.Count == 0)
            return McpToolResult.Fail("repo_not_installed", $"Repository '{repoId}' is not currently installed.");

        var (gameRunning, gameProcs) = McpToolHelpers.DetectRunningGameProcesses(settings);
        if (gameRunning)
        {
            return McpToolResult.Fail(
                "game_running",
                "Cannot initiate repository deletion while a game process is running.",
                new JsonObject { ["runningGameProcesses"] = gameProcs });
        }

        string installPath = installedPort?.PortDir
            ?? installedBuilds.FirstOrDefault()?.Directory
            ?? string.Empty;
        long estimatedBytes = !string.IsNullOrWhiteSpace(installPath) && Directory.Exists(installPath)
            ? LauncherPaths.DirSize(installPath, maxEntries: 50_000)
            : installedPort?.SizeBytes ?? installedBuilds.Sum(b => b.SizeBytes);

        // Check for Workshop mods targeting this repo and saves presence to build a clear warning.
        int repoModsCount = LauncherWorkshopRegistry.Default().Load()
            .Count(r => string.Equals(r.TargetRepo, repoId, StringComparison.OrdinalIgnoreCase));
        string savesDir = LauncherSaves.ResolveSavesDirFor(settings, repoId);
        int saveSlotCount = !string.IsNullOrWhiteSpace(savesDir) && Directory.Exists(savesDir)
            ? LauncherSaves.ListSlots(savesDir).Count
            : 0;

        string warning = "MCP never deletes repositories directly. The user must confirm deletion in Launcher VI. Check the launcher for the dialog.";
        if (repoModsCount > 0 || saveSlotCount > 0)
            warning += $" Detected {repoModsCount} Workshop mod(s) targeting this repo and {saveSlotCount} save slot(s); consider running backup_saves first.";

        // STRICT GATE: Never delete any file here! Only dispatch protocol IPC to foreground UI + native ContentDialog.
        var request = new LauncherProtocolRequest(LauncherProtocolActivation.DeleteRepo, Target: repoId);
        return DispatchUiRequest(request, "awaiting_user_confirmation", new JsonObject
        {
            ["deletionVerified"] = false,
            ["repoId"] = repoId,
            ["installPath"] = installPath,
            ["estimatedBytes"] = estimatedBytes,
            ["estimatedFormatted"] = LauncherPaths.FormatBytes(estimatedBytes),
            ["installedModsForRepo"] = repoModsCount,
            ["saveSlotsDetected"] = saveSlotCount,
            ["warning"] = warning
        });
    }

    // ── 13. open_launcher_page ────────────────────────────────────────────

    private static McpToolResult OpenLauncherPage(JsonObject args)
    {
        if (!TryGetString(args, "page", out string? rawPage) || string.IsNullOrWhiteSpace(rawPage))
            return McpToolResult.Fail("missing_page", "'page' is required.");

        if (!LauncherProtocol.TryNormalizePage(rawPage, out string canonicalPage))
        {
            var allowed = new JsonArray();
            foreach (string p in LauncherProtocol.CanonicalPages)
                allowed.Add(p);
            return McpToolResult.Fail(
                "invalid_page",
                $"Page '{rawPage}' is not in the allowlist.",
                new JsonObject { ["allowedPages"] = allowed });
        }

        var request = new LauncherProtocolRequest(LauncherProtocolActivation.OpenPage, Target: canonicalPage);
        return DispatchUiRequest(request, "page_requested", new JsonObject { ["page"] = canonicalPage });
    }

    private static McpToolResult DispatchUiRequest(LauncherProtocolRequest request, string status, JsonObject payload)
    {
        // IPC and process creation only acknowledge dispatch. Neither confirms a rendered
        // page, an accepted dialog, or completion of a download.
        var (dispatched, delivery, uri) = McpToolHelpers.DeliverProtocolToUi(request);
        payload["delivery"] = delivery;
        payload["uri"] = uri;
        payload["dispatched"] = dispatched;
        payload["uiVerified"] = false;
        if (!dispatched)
            return McpToolResult.Fail("ui_dispatch_failed", "The request was not sent to Launcher VI.", payload);
        payload["ok"] = true;
        payload["status"] = status;
        return McpToolResult.Ok(payload);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static JsonObject SerializeLaunchParams(LaunchParamsSettings p)
    {
        var extraSets = new JsonArray();
        foreach (var entry in p.ExtraSets)
        {
            extraSets.Add(new JsonObject
            {
                ["name"] = entry.Name,
                ["value"] = entry.Value,
                ["enabled"] = entry.Enabled
            });
        }
        var extraArgs = new JsonArray();
        foreach (string arg in p.ExtraArgs)
            extraArgs.Add(arg);

        return new JsonObject
        {
            ["res"] = p.Res,
            ["dlss"] = p.Dlss,
            ["framegen"] = p.Framegen,
            ["frameGenerationEnabled"] = p.Framegen > 0,
            ["fgTypeApplies"] = p.Framegen > 0,
            ["fgType"] = p.FgType,
            ["fps"] = p.Fps,
            ["fpsUnlimited"] = p.Fps is <= 0 or >= 1000,
            ["rayTracing"] = p.RayTracing,
            ["textureQuality"] = p.TextureQuality,
            ["vsync"] = p.VSync,
            ["seriesS"] = p.SeriesS,
            ["overrideGameSettings"] = p.OverrideGameSettings,
            ["extraSets"] = extraSets,
            ["extraArgs"] = extraArgs
        };
    }

    private static bool TryGetString(JsonObject obj, string key, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is not JsonValue v)
            return false;
        if (!v.TryGetValue(out string? s) || s is null)
            return false;
        value = s;
        return true;
    }

    private static bool TryGetBool(JsonObject obj, string key, out bool value)
    {
        value = false;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is not JsonValue v)
            return false;
        return v.TryGetValue(out value);
    }

    private static bool TryGetInt(JsonObject obj, string key, out int value)
    {
        value = 0;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is not JsonValue v)
            return false;
        return v.TryGetValue(out value);
    }

    private static bool TryGetDouble(JsonObject obj, string key, out double value)
    {
        value = 0;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is not JsonValue v)
            return false;
        return v.TryGetValue(out value);
    }
}
