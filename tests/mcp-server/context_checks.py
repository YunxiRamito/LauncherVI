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
    for configured, auto_check, expected in (
        (None, False, "manual"), ("silent", True, "silent"),
        ("prompt", True, "prompt"), ("manual", True, "manual"),
    ):
        with TemporaryDirectory(dir=parent) as folder:
            updates = {"autoCheck": auto_check, "autoApply": expected != "silent"}
            if configured is not None:
                updates["mode"] = configured
            settings = Path(folder) / "settings.json"
            settings.write_text(json.dumps({"schema": 1, "updates": updates}), encoding="utf-8")
            response = call_tools(exe, Path(folder), [("get_all_settings", {})])[2]
            assert not response.get("isError")
            actual = json.loads(response["content"][0]["text"])["updates"]
            assert actual["effectiveMode"] == expected and actual["autoApply"] == updates["autoApply"]
    print("Launcher update modes, legacy opt-out and separate repository preference passed.")


if __name__ == "__main__":
    with TemporaryDirectory(dir=Path(sys.argv[2]).resolve()) as directory:
        check(Path(sys.argv[1]).resolve(), Path(directory))
        check_update_modes(Path(sys.argv[1]).resolve(), Path(directory))
