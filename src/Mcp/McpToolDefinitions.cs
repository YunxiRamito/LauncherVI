using System.Text.Json.Nodes;

namespace LauncherVI.Mcp;

internal static class McpToolDefinitions
{
    private static readonly HashSet<string> KnownTools = new(StringComparer.Ordinal)
    {
        "get_launcher_status",
        "get_active_context",
        "get_local_hardware",
        "get_game_run_diagnostics",
        "get_crash_evidence", "compare_game_runs", "get_recent_changes",
        "inspect_game_directory", "inspect_mod_environment", "verify_game_files",
        "get_all_settings",
        "list_repositories",
        "get_diagnostics",
        "list_saves_and_mods",
        "inspect_workshop_installation",
        "scan_saves_directory", "import_saves_from_directory",
        "check_updates",
        "update_settings",
        "update_repo_config",
        "manage_shader_cache",
        "backup_saves",
        "download_repository",
        "delete_repository",
        "open_launcher_page",
        "file_list", "file_read", "file_write", "file_create_directory", "file_copy", "file_move", "file_delete",
    };

    internal static bool IsKnownTool(string name) => KnownTools.Contains(name);

    // Share the same allowlist between discovery, in-process UI actions and the executor.
    // A model can still request tools from an earlier turn after permissions change.
    internal static bool IsReadOnlyCall(string name, JsonObject? args = null) => name switch
    {
        "get_launcher_status" or "get_active_context" or "get_local_hardware" or "get_game_run_diagnostics" or "get_all_settings" or "list_repositories"
            or "get_crash_evidence" or "compare_game_runs" or "get_recent_changes"
            or "inspect_game_directory" or "inspect_mod_environment" or "verify_game_files"
            or "get_diagnostics" or "list_saves_and_mods" or "inspect_workshop_installation" or "check_updates" or "open_launcher_page"
            or "scan_saves_directory" or "file_list" or "file_read" => true,
        "manage_shader_cache" => args is null || IsShaderCachePreview(args),
        _ => false
    };

    internal static bool IsShaderCachePreview(JsonObject args)
    {
        if (args["action"] is JsonValue action && action.TryGetValue<string>(out var name) &&
            string.Equals(name?.Trim(), "inspect", StringComparison.OrdinalIgnoreCase))
            return true;
        // Cache cleanup only runs when dryRun is explicitly false.
        return args["dryRun"] is not JsonValue dryRun || !dryRun.TryGetValue<bool>(out var preview) || preview;
    }

    internal static void RestrictToReadOnly(JsonArray tools)
    {
        for (int i = tools.Count - 1; i >= 0; i--)
        {
            var tool = tools[i]!.AsObject();
            string name = tool["name"]!.GetValue<string>();
            if (!IsReadOnlyCall(name))
                tools.RemoveAt(i);
            else if (name == "manage_shader_cache")
            {
                tool["description"] = "Inspect the shader cache or preview cleanup. This session cannot delete cache files.";
                tool["inputSchema"]!["properties"]!.AsObject().Remove("dryRun");
            }
        }
    }

    internal static JsonArray BuildToolsArray()
    {
        var pagesEnum = new JsonArray();
        foreach (string p in LauncherProtocol.CanonicalPages)
            pagesEnum.Add(p);

        return new JsonArray
        {
            Tool(
                "get_launcher_status",
                "Read-only summary of Launcher VI version, sanitized CPU/GPU/memory hardwareSummary, OS/runtime, active repository/version, key directories, running GUI/game process status, and installed port count.",
                Obj()),

            Tool(
                "get_active_context",
                "Read the current launcher selection, installed version, launch parameter source, local time and recent jobs. In-app also verifies the visible page and latest UI action. A picker is not an installation. Pass a returned jobId and waitMs (0–5000) to wait briefly for that job only. Never repeat a destructive action to check it.",
                Obj(new JsonObject
                {
                    ["jobId"] = new JsonObject { ["type"] = "string", ["maxLength"] = 96 },
                    ["waitMs"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 5000 }
                }), readOnly: true),

            Tool(
                "get_local_hardware",
                "Read-only sanitized local hardware: GPU model and dedicated VRAM (unknown when not reliably available), CPU model/physical cores/logical threads, total RAM, Windows version/architecture and .NET/Launcher runtime versions. Bounded collection with partial/timeout fallback; no serials, user names, personal paths or credentials. Use for hardware questions, performance advice and compatibility troubleshooting.",
                Obj(), readOnly: true),

            FileTool("file_list", "List up to 100 entries per page. Continue with nextOffset. Trusted trees allow depth 1-4 and a literal keyword to find UTF-8 files and first matching lines (64 KiB per file, 2 MiB total, 4096 entries).", readOnly: true),
            FileTool("file_read", "Read a local ordinary UTF-8 text file up to 64 KiB.", readOnly: true),
            FileTool("file_write", "Create or overwrite UTF-8 text up to 64 KiB. Optional append=true adds text atomically (1 MiB total); existing files require overwrite approval.", text: true),
            FileTool("file_create_directory", "Create a single directory. Its parent must already exist."),
            FileTool("file_copy", "Copy an ordinary local file up to 16 MiB. A destination directory is not accepted.", twoPaths: true),
            FileTool("file_move", "Move or rename an ordinary local file on the same volume. A destination directory is not accepted.", twoPaths: true),
            FileTool("file_delete", "Delete one ordinary local file or empty directory. There is no recursive deletion."),

            Tool(
                "get_game_run_diagnostics",
                "Read-only summary of the latest launcher-observed game runs. Includes repository, build, duration, exit code, phase, bounded personal metrics and sanitized port-log evidence when it belongs to the latest run. It never exposes paths, process IDs, command lines, raw logs or account data. A run record does not prove that the game reached its first frame or that a plugin loaded.",
                Obj(), readOnly: true),

            EvidenceTool("get_crash_evidence",
                "Match a launcher run to its exit time and bounded fault evidence. An exit code or fault module alone cannot establish the cause."),
            EvidenceTool("compare_game_runs",
                "Compare a run to an earlier normal exit on the same build. Report missing observations and avoid causal claims."),
            EvidenceTool("get_recent_changes",
                "Look for recorded changes near a run. Incomplete history does not exclude other changes. A nearby change is not proof of a cause."),
            EvidenceTool("inspect_game_directory",
                "Check required game files for a verified installation. Reports presence and scope only. Do not infer integrity or plugin loading."),
            EvidenceTool("inspect_mod_environment",
                "Check Workshop registrations, local plugin candidates and available loader evidence separately. Do this before suggesting a mod test. Files alone do not prove loading or a conflict."),
            EvidenceTool("verify_game_files",
                "Check the installed port executable against a trusted digest where available. Report coverage. Unchecked archives and files without reference hashes are unverified."),

            Tool(
                "get_all_settings",
                "Read-only sanitized Launcher VI settings (language, appearance, connection, directories, precompile, telemetry, updates, launch, saves, active repo & launch params). updates.effectiveMode is the launcher update mode (silent, prompt or manual). updates.autoApply controls repository updates. For appearance questions quote localized uiLabels. The effective accent follows the background unless a custom background has a preset or RGB color. Never exposes tokens or passwords.",
                Obj()),

            Tool(
                "list_repositories",
                "Discover ports. Use includeAllBrands=true to compare beyond the picker filter and includePerformance=true for cached same-GPU statistics. Downloadability is independent of GPU compatibility. A missing download size does not mean the resource is absent. Stale data cannot confirm availability. For more versions pass repoId and the returned nextVersionOffset as versionOffset.",
                Obj(new JsonObject
                {
                    ["repoId"] = new JsonObject { ["type"] = "string", ["description"] = "Optional exact owner/repo. Includes additional versions and latest notes." },
                    ["includePerformance"] = new JsonObject { ["type"] = "boolean", ["description"] = "Compare compatible ports using cached same-GPU samples. Report scoutComparison coverage and confidence, FPS median, 1% low and quartiles when available. Never infer missing FPS." },
                    ["includeAllBrands"] = new JsonObject { ["type"] = "boolean", ["description"] = "Default true. False limits catalog rows to the current brand filter. Does not change launcher settings." },
                    ["versionOffset"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 100000, ["description"] = "Zero-based offset within each repository's newest-first deployable versions." },
                    ["versionLimit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 50, ["description"] = "Versions per repository. Default 3, or 20 for repoId." }
                }), readOnly: true),

            Tool(
                "get_diagnostics",
                "Read-only diagnostics: sanitized logs (latest 8 MiB per source), crash artifacts, shader cache, runtime health. Literal keyword, ISO since/until on timestamped lines. Offset counts matching lines from newest per source. Use logPages for pagination.",
                Obj(new JsonObject
                {
                    ["gameAssetsOnly"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "Use true alone for game folder, missing RPF archives or title DLLs. Only checks the configured standard game layout and two child levels. No paths, file contents or logs. Presence does not verify integrity or prove the selected port needs these files. Default false."
                    },
                    ["keyword"] = new JsonObject { ["type"] = "string", ["maxLength"] = 128 },
                    ["offset"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 50000 },
                    ["since"] = new JsonObject { ["type"] = "string" },
                    ["until"] = new JsonObject { ["type"] = "string" },
                    ["logLines"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["description"] = "Number of tail lines to include per log file (1-500, default 80).",
                        ["minimum"] = 1,
                        ["maximum"] = 500
                    }
                })),

            Tool(
                "list_saves_and_mods",
                "List Workshop items, active saves, backups, detected roots and the unique suggested candidateSavesDir if the configured path looks wrong. Suggestions do not change settings.",
                Obj(), readOnly: true),

            Tool(
                "inspect_workshop_installation",
                "Read-only health check for a managed Workshop mod or plugin. Pass modId and optionally targetRepo/targetVersion. Reports registration, enabled state, deployment completeness, dependency state, matching installed build, and bounded VISE log evidence. A registered or deployed item is not proof that the game loaded or that its in-game feature worked. Never returns local paths or log text.",
                Obj(new JsonObject
                {
                    ["modId"] = new JsonObject { ["type"] = "string", ["maxLength"] = 160 },
                    ["targetRepo"] = new JsonObject { ["type"] = "string", ["maxLength"] = 160 },
                    ["targetVersion"] = new JsonObject { ["type"] = "string", ["maxLength"] = 160 }
                }), readOnly: true),

            Tool("scan_saves_directory",
                "Read only. Scan a user-specified local save folder, its parent or a nested slot. Use the exact root and slot IDs for import. Show the player slotNumber and title (game progress), never treat the ID as a title.",
                Obj(new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string", ["maxLength"] = McpLocalPath.MaxLength }
                }, ["path"]), readOnly: true),

            Tool("import_saves_from_directory",
                "Import after native confirmation and safety backup with the game closed. Omit target and conflict fields to allocate the lowest free manual slots. Specify targetSlot or targetSlots to choose destinations. Never target autosaves or retry a refusal. Report verified targetSlot numbers, not IDs. Import does not select the default or verify gameplay. Use the saves page to set or reapply a default.",
                Obj(new JsonObject
                {
                    ["sourceRoot"] = new JsonObject { ["type"] = "string", ["maxLength"] = McpLocalPath.MaxLength },
                    ["slotIds"] = new JsonObject
                    {
                        ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 64, ["uniqueItems"] = true,
                        ["items"] = new JsonObject { ["type"] = "string", ["maxLength"] = 255 }
                    },
                    ["targetSlot"] = new JsonObject
                    {
                        ["description"] = "One manual destination for one selected ID. Never combine with targetSlots.",
                        ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 14
                    },
                    ["targetSlots"] = new JsonObject
                    {
                        ["description"] = "One distinct manual destination per selected ID, in slotIds order.",
                        ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 15, ["uniqueItems"] = true,
                        ["items"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 14 }
                    },
                    ["conflictMode"] = new JsonObject
                    {
                        ["description"] = "Explicit targets skip occupied slots unless replace is explicitly requested. Passing a conflictMode alone preserves legacy in-place manual slot IDs.",
                        ["type"] = "string", ["enum"] = new JsonArray("skip", "replace")
                    }
                }, ["sourceRoot", "slotIds"])),

            Tool(
                "check_updates",
                "Check for updates to the launcher and already installed repositories only. For available ports, versions, compatibility and recommendations use list_repositories. Zero updates does not imply an empty catalog.",
                Obj(new JsonObject
                {
                    ["timeoutSeconds"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["description"] = "Network timeout in seconds (3-30, default 15).",
                        ["minimum"] = 3,
                        ["maximum"] = 30
                    }
                })),

            Tool(
                "update_settings",
                "Update Launcher VI settings (language, appearance, connection/proxy/mirror, directories with safety guards, version isolation, shader auto-prune, precompile, updates, launch, saves, UI flags). Reports verified persisted fields. GUI reload is requested, not verified.",
                Obj(new JsonObject
                {
                    ["language"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "UI language override: \"\" (follow system), \"zh-CN\", \"zh-Hant\", \"en\", or \"ja\"."
                    },
                    ["appearance"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Appearance settings: theme (Light|Dark|System), windowStyle (Windows10|Windows11), material (Solid|Mica|MicaAlt|AcrylicThin|AcrylicBase), motionEffects (Full|Speed), uiScale (75-125), scaleMode (System|Adaptive|Custom), windowRatio (Ratio16x9|Ratio16x10|Free), useLauncherIntro, useGameLoadingScreen, rememberWindowBounds. Set launcherAccentId to a named preset only when get_all_settings reports appearance.canCustomizeBackgroundAccent. A null or empty ID restores background colors. accentMode accepts wallpaper or custom with a matching ID. RGB values are read-only.",
                    },
                    ["connection"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Connection settings: manualSource (R2|CC) for repository packages and components, automaticSource, proxyMode (Disabled|System|Custom), proxyProtocol (Http|Https|Socks5), proxyHost, proxyPort (1-65535), proxyUrl (e.g. http://127.0.0.1:7890), proxyDownloads, proxyWebsite."
                    },
                    ["directories"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Directory overrides: gameDir, deployRoot, shaderRoot, savesDir, saveBackupDir. Pass savesDir alone as an exact saves root (or empty string to clear). It requires native confirmation with the game closed. Scan first if unsure."
                    },
                    ["precompile"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Precompile & shader cache settings: onLaunch, cacheMode (perPort|shared), jobs (0-256), mode (auto|used|all), extraArgs (string[]), clearOnVersionChange, autoPruneCache, autoPruneMaxGb (1-200)."
                    },
                    ["updates"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Update settings: autoCheck, intervalMinutes (5-1440), autoApply (repository updates), autoProbeSource, preferredSource (\"\"|R2|VI|VIX|VI-CC|IP|ghproxy.net|gh-proxy|GitHub), skippedTags (one release tag or [] to clear the skipped release). Launcher update mode is read-only here. Change it in Settings > Updates."
                    },
                    ["launch"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Launch flags: silent, singleInstance, autoRetrySeriesS, dismissNvidiaProfilePrompt."
                    },
                    ["saves"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Save backup flags: autoBackup, keepBackups (0-200), applyOnLaunch."
                    },
                    ["ui"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "UI flags: logMode (bool), scale (0.8-1.25)."
                    }
                })),

            Tool(
                "update_repo_config",
                "Switch active repository and/or modify global or per-repo LaunchParams (res, dlss, framegen, fgType, fps, rayTracing, textureQuality, vsync, seriesS, overrideGameSettings, extraSets, extraArgs) with atomic save + .bak backup.",
                Obj(new JsonObject
                {
                    ["repoId"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Target repository ID (owner/name). Defaults to currently selected repository when omitted."
                    },
                    ["selectRepository"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "When true, switches the launcher's active selected repository to repoId."
                    },
                    ["selectedVersion"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Optional selected version identifier."
                    },
                    ["useRepoOverride"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "Enable or disable per-repository LaunchParams override for repoId."
                    },
                    ["launchParams"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "Launch parameters to update: res (1440|1080to1440|4k), dlss (off|dlaa|quality|balanced|performance|ultraperformance), framegen (0-6), fgType (auto|dlss|fsr|fsr4), fps (30-1000), rayTracing (off|low|medium|high|ultra), textureQuality (low|medium|high|ultra), vsync (off|on|adaptive), seriesS (bool), overrideGameSettings (bool), extraSets ([{name,value,enabled}]), extraArgs (string[])."
                    }
                })),

            Tool(
                "manage_shader_cache",
                "Inspect, prune old shaders, clear one repository's shader cache, or clear all managed shader caches. Defaults dryRun=true for destructive actions and refuses destructive actions while the game is running.",
                Obj(new JsonObject
                {
                    ["action"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("inspect", "prune_old", "clear_repo", "clear_all"),
                        ["description"] = "Shader cache action to perform."
                    },
                    ["dryRun"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "Preview impact without deleting files. Defaults to true for destructive actions."
                    },
                    ["repoId"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Repository ID (owner/name) for clear_repo. Defaults to active repo if omitted."
                    },
                    ["maxGb"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["description"] = "Target size limit in GB (1-200) for prune_old. Defaults to AutoPruneMaxGb.",
                        ["minimum"] = 1,
                        ["maximum"] = 200
                    }
                }, ["action"])),

            Tool(
                "backup_saves",
                "Create a timestamped non-destructive zip backup of current saves into save-backups/. Refuses while the game process is running.",
                Obj(new JsonObject
                {
                    ["label"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Optional short alphanumeric label appended to the backup filename."
                    },
                    ["repoId"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Optional repository ID to resolve its saves directory."
                    }
                })),

            Tool(
                "download_repository",
                "Request the native download UI for a repository. A successful dispatch does not verify the page opened or that a download or installation completed.",
                Obj(new JsonObject
                {
                    ["repoId"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Repository ID in owner/name format."
                    },
                    ["version"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Optional version identifier to pre-select."
                    },
                    ["source"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Optional mirror source hint (auto|github|ghproxynet|ghproxycom|ghfast|jsdelivr|r2|vi|vix)."
                    }
                }, ["repoId"])),

            Tool(
                "delete_repository",
                "Request Launcher VI's native confirmation dialog. The user must confirm in Launcher VI. Dispatch does not verify the dialog appeared. MCP NEVER deletes repository files directly.",
                Obj(new JsonObject
                {
                    ["repoId"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Installed repository ID in owner/name format."
                    }
                }, ["repoId"])),

            Tool(
                "open_launcher_page",
                "Request navigation to an allowlisted page or settings section. Successful dispatch alone does not confirm which page is displayed.",
                Obj(new JsonObject
                {
                    ["page"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = pagesEnum,
                        ["description"] = "Target Launcher VI page or settings section."
                    }
                }, ["page"]))
        };
    }

    private static JsonObject EvidenceTool(string name, string description) =>
        Tool(name, description + " Use the exact incident target if known. Never substitute the current selection or invent a version, time or ID.",
            Obj(new JsonObject
            {
                ["repo"] = new JsonObject { ["type"] = "string", ["maxLength"] = 160, ["description"] = "Exact owner/repo." },
                ["version"] = new JsonObject { ["type"] = "string", ["maxLength"] = 160, ["description"] = "Exact build of that run." },
                ["occurredAt"] = new JsonObject { ["type"] = "string", ["maxLength"] = 48, ["description"] = "ISO 8601 exit timestamp with time zone." },
                ["runId"] = new JsonObject { ["type"] = "string", ["maxLength"] = 36, ["description"] = "Recorded run ID from get_game_run_diagnostics." }
            }), readOnly: true);

    private static JsonObject FileTool(string name, string description, bool readOnly = false, bool twoPaths = false, bool text = false)
    {
        string[] required = twoPaths ? ["source", "destination"] : text ? ["path", "text"] : ["path"];
        var properties = new JsonObject();
        foreach (string key in required)
            properties[key] = new JsonObject
            {
                ["type"] = "string",
                ["maxLength"] = key == "text" ? McpFileTools.MaxTextBytes : McpLocalPath.MaxLength,
                ["description"] = key == "text" ? "UTF-8 text to write." : "Absolute local drive path with backslashes."
            };
        if (name == "file_list")
        {
            properties["depth"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 4 };
            properties["offset"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 4095 };
            properties["keyword"] = new JsonObject { ["type"] = "string", ["maxLength"] = 128 };
        }
        if (text) properties["append"] = new JsonObject { ["type"] = "boolean" };
        return Tool(name, description + " Access is restricted to verified local NTFS paths and the launcher's file permission mode.",
            Obj(properties, required), readOnly);
    }
    private static JsonObject Tool(string name, string description, JsonObject inputSchema, bool readOnly = false)
    {
        var tool = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = inputSchema
        };
        if (readOnly)
            tool["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["destructiveHint"] = false, ["openWorldHint"] = false };
        return tool;
    }

    private static JsonObject Obj(JsonObject? properties = null, string[]? required = null)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties ?? new JsonObject(),
            ["additionalProperties"] = false
        };
        if (required is { Length: > 0 })
        {
            var req = new JsonArray();
            foreach (string r in required)
                req.Add(r);
            schema["required"] = req;
        }
        return schema;
    }
}
