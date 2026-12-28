"""Isolated stdio checks for the AI context, skip list and read-only shader previews."""
from datetime import datetime
import json
import os
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory


def call_tools(exe, root, calls):
    env = dict(os.environ, LAUNCHER_VI_DATA=str(root), LAUNCHER_APPEARANCE_DIR=str(root),
               LAUNCHER_CONNECTION_DIR=str(root), LAUNCHER_SKIP_PROTOCOL_REG="1", LAUNCHER_MCP_NO_GUI_LAUNCH="1")
    requests = [
        {"jsonrpc": "2.0", "id": 1, "method": "initialize",
         "params": {"protocolVersion": "2025-03-26", "capabilities": {},
                    "clientInfo": {"name": "context-test", "version": "1"}}},
        {"jsonrpc": "2.0", "method": "notifications/initialized"},
    ]
    for index, (name, args) in enumerate(calls, 2):
        requests.append({"jsonrpc": "2.0", "id": index, "method": "tools/call",
                         "params": {"name": name, "arguments": args}})
    raw = "".join(json.dumps(request) + "\n" for request in requests)
    run = subprocess.run([str(exe), "--mcp"], cwd=exe.parent, env=env, input=raw.encode(),
                         capture_output=True, timeout=45, check=True)
    results = {row["id"]: row["result"] for row in map(json.loads, run.stdout.splitlines())}
    return results


def check(exe, root):
    game = root / "game"
    shared = game / "cache"
    shaders = shared / "fixture_managed" / "shaders"
    foreign = shared / "unrelated-project" / "pipelines" / "blobs" / "weights.bin"
    foreign.parent.mkdir(parents=True)
    foreign.write_bytes(b"keep")
    (shared / "per-version" / "fixture_managed" / "v1").mkdir(parents=True)
    shaders.mkdir(parents=True)
    sample = shaders / "sample.bin"
    sample.write_bytes(b"x" * 8192)
    (root / "settings.json").write_text(json.dumps({
        "schema": 1, "gameDir": str(game), "shaderRoot": str(game / "cache"),
        "installed": {"fixture/managed": {"repo": "fixture/managed", "version": "v1",
                                          "portDir": str(root / "port"), "exe": "port.exe"}},
        "ui": {"selectedRepo": "fixture/test", "selectedVersion": "v1"},
    }), encoding="utf-8")
    (root / "ai-settings.json").write_text('{"fileAccessMode":"fullAccess"}', encoding="utf-8")
    calls = [
        ("get_active_context", {}), ("get_active_context", {"waitMs": 5001}),
        ("get_active_context", {"jobId": "nonexistent"}),
        ("get_launcher_status", {}),
        ("update_settings", {"updates": {"skippedTags": ["9.9.9-demo"]}}),
        ("get_all_settings", {}),
        ("update_settings", {"updates": {"skippedTags": []}}),
        ("get_all_settings", {}),
        ("manage_shader_cache", {"action": "inspect"}),
        ("manage_shader_cache", {"action": "prune_old", "dryRun": True}),
        ("get_diagnostics", {"logLines": 1}),
    ]
    results = call_tools(exe, root, calls)
    for i, (tool, _) in enumerate(calls, 2):
        assert bool(results[i].get("isError")) == (i in (3, 4)), (i, tool, results[i]["content"][0]["text"][:140])
    def response(i):
        return json.loads(results[i]["content"][0]["text"])
    current = response(2)
    assert current["repoId"] == "fixture/test" and current["version"] == "v1"
    assert current["launchParamsSource"] == "global" and not current["selectedVersionInstalled"]
    assert datetime.fromisoformat(current["localTime"]).utcoffset() is not None
    assert current["ui"] is None and current["jobs"] == []
    assert response(7)["updates"]["skippedTags"] == ["9.9.9-demo"] and response(9)["updates"]["skippedTags"] == []
    assert response(7)["updates"]["effectiveMode"] == "silent"
    for name in ("effectiveSavesDir", "effectiveSaveBackupDir", "savesDirOverride", "saveBackupDirOverride"):
        assert response(5)["directories"][name] == response(7)["directories"][name]
    assert Path(response(5)["directories"]["dataDir"]).resolve() == root.resolve()
    assert len(response(10)["roots"]) == 2
    assert all("unrelated-project" not in item["path"] for item in response(10)["roots"])
    assert foreign.read_bytes() == b"keep"
    assert response(10)["totalBytes"] == response(12)["shaderCache"]["totalBytes"] == 8192
    assert all(str(game) not in item["path"] for item in response(10)["roots"])
    assert response(11)["targets"] == [] and sample.stat().st_size == 8192
    print("Active context, skipped release, paths, diagnostic totals and cache preview passed.")


def check_update_modes(exe, parent):
    for configured, auto_check, independent, expected in (
        (None, False, False, "manual"), ("silent", True, False, "silent"),
        ("silent", False, False, "manual"), ("silent", False, True, "silent"),
        ("prompt", True, False, "prompt"), ("manual", True, True, "manual"),
        (" SILENT ", False, False, "manual"), ("unknown", False, False, "manual"),
        ("off", True, False, "manual"), ("prompt", False, True, "prompt"),
    ):
        with TemporaryDirectory(dir=parent) as folder:
            updates = {"autoCheck": auto_check, "autoApply": expected != "silent"}
            if independent:
                updates["independentMode"] = True
            if configured is not None:
                updates["mode"] = configured
            settings = Path(folder) / "settings.json"
            settings.write_text(json.dumps({"schema": 1, "updates": updates}), encoding="utf-8")
            response = call_tools(exe, Path(folder), [("get_all_settings", {})])[2]
            assert not response.get("isError")
            actual = json.loads(response["content"][0]["text"])["updates"]
            case = (configured, auto_check, independent, expected)
            assert actual["effectiveMode"] == expected, (case, actual["effectiveMode"])
            assert actual["autoApply"] == updates["autoApply"] and actual["autoCheck"] == auto_check, case
            # Repository choices must no longer change launcher self-update behavior.
            again = call_tools(exe, Path(folder), [
                ("update_settings", {"updates": {"autoCheck": not auto_check}}),
                ("get_all_settings", {}),
            ])
            assert not again[2].get("isError") and not again[3].get("isError")
            changed = json.loads(again[3]["content"][0]["text"])["updates"]
            assert changed["effectiveMode"] == expected and changed["autoCheck"] != auto_check, case
            saved = json.loads(settings.read_text(encoding="utf-8-sig"))["updates"]
            assert saved["independentMode"] and saved["mode"] == expected, case
    print("Launcher update modes, legacy opt-out and separate repository preference passed.")


def check_wallpaper_accent(exe, parent):
    with TemporaryDirectory(dir=parent) as folder:
        root = Path(folder)
        (root / "settings.json").write_text(json.dumps({
            "schema": 1, "ui": {"language": "zh-CN"}, "saves": {"dir": str(root / "saves")}
        }), encoding="utf-8")
        strings = Path(__file__).resolve().parents[2] / "launcher-strings.json"
        zh = json.loads(strings.read_text(encoding="utf-8-sig"))["zh-CN"]
        path = root / "appearance.json"
        source = str(root / "fixture.png")

        def check_label(expected_id, customizable=True):
            # Read in a fresh process to exercise the persisted appearance file.
            result = call_tools(exe, root, [("get_all_settings", {})])[2]
            assert not result.get("isError"), result
            body = json.loads(result["content"][0]["text"])
            appearance = body["appearance"]
            assert appearance.get("launcherAccentId") == expected_id, appearance
            assert appearance["accentMode"] == ("custom" if expected_id else "wallpaper")
            assert appearance["canCustomizeBackgroundAccent"] is customizable
            assert appearance["canCustomizeLauncherAccent"] is customizable
            assert "useThemeColorOverride" not in appearance
            label = zh["styleSky" if expected_id else "themeColorFollowWallpaper"]
            if expected_id and expected_id.startswith("#"):
                label = expected_id
            assert body["uiLabels"]["launcherAccentId"] == label

        def update(fields, error=None):
            before = path.read_bytes() if path.exists() else None
            result = call_tools(exe, root, [("update_settings", {"appearance": fields})])[2]
            body = json.loads(result["content"][0]["text"])
            if error:
                assert result.get("isError") and body["error"] == error, body
                assert (path.read_bytes() if path.exists() else None) == before
            else:
                assert not result.get("isError") and body["persistedVerified"], body
                assert "appearance.json" in body["verifiedFiles"]
                if "launcherAccentId" in fields:
                    assert {"appearance.launcherAccentId", "appearance.accentMode"} <= set(body["updatedFields"])
                    saved = json.loads(path.read_text(encoding="utf-8-sig"))
                    assert saved.get("launcherAccentId") == (fields["launcherAccentId"] or None)
                    assert saved["accentMode"] == ("custom" if fields["launcherAccentId"] else "wallpaper")

        check_label(None, False)
        update({"launcherAccentId": "sky"}, "custom_background_required")
        update({"accentMode": "account"}, "invalid_accent")
        for mode, wallpaper in (("none", source), ("we", source), ("custom", None), ("custom", "  ")):
            path.write_text(json.dumps({"wallpaperMode": mode, "wallpaperSource": wallpaper,
                                        "accentMode": "custom", "launcherAccentId": "sky"}), encoding="utf-8")
            check_label(None, False)
            update({"theme": "Light", "launcherAccentId": "sky"}, "custom_background_required")
            update({"accentMode": "custom"}, "custom_background_required")
        update({"launcherAccentId": None})
        check_label(None, False)

        background = {"wallpaperMode": "custom", "wallpaperSource": source}
        path.write_text(json.dumps(dict(background, launcherAccentId="repository", useThemeColorOverride=True)),
                        encoding="utf-8")
        check_label(None)
        for mode in ("account", "wallpaper"):
            path.write_text(json.dumps(dict(background, accentMode=mode, launcherAccentId="sky")), encoding="utf-8")
            check_label(None)
            update({"accentMode": "custom"}, "invalid_accent")
        path.write_text(json.dumps(dict(background, accentMode="custom", launcherAccentId="#0aBc7d")), encoding="utf-8")
        check_label("#0ABC7D")
        update({"launcherAccentId": "sky", "accentMode": "custom"})
        check_label("sky")
        for invalid in ("repository", "unknown-accent", "#ABCDEF", False, 123, {}):
            update({"launcherAccentId": invalid}, "invalid_accent")
        update({"theme": "Light", "accentMode": "account"}, "invalid_accent")
        update({"launcherAccentId": "sky", "accentMode": "wallpaper"}, "invalid_accent")
        update({"launcherAccentId": None, "accentMode": "custom"}, "invalid_accent")
        update({"useThemeColorOverride": False}, "unsupported_setting")
        update({"theme": "Light", "useThemeColorOverride": True}, "unsupported_setting")
        check_label("sky")
        update({"accentMode": "wallpaper"})
        check_label(None)
        for reset in (None, ""):
            update({"launcherAccentId": "sky"})
            update({"launcherAccentId": reset})
            check_label(None)
    print("Effective background accents, preset compatibility and restricted color writes passed.")


if __name__ == "__main__":
    with TemporaryDirectory(dir=Path(sys.argv[2]).resolve()) as directory:
        check(Path(sys.argv[1]).resolve(), Path(directory))
        check_update_modes(Path(sys.argv[1]).resolve(), Path(directory))
        check_wallpaper_accent(Path(sys.argv[1]).resolve(), Path(directory))
