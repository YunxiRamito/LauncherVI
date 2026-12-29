"""Exercise the shipped read-only MCP path using only an isolated synthetic installation."""
import hashlib
import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory

sys.path.insert(0, str(Path(__file__).resolve().parent))
from context_checks import call_tools


def check(exe, root):
    def save(name, value):
        (root / name).write_text(json.dumps(value), encoding="utf-8")

    repo, version = "sample/port", "2.0-RC"
    ended = "2026-08-12T10:10:00Z"
    target = {"repo": repo, "version": version, "occurredAt": ended}
    game = root / "game"
    game.mkdir()
    (game / "game_scarlett_master.exe").write_bytes(b"fixture")
    ports = root / "ports"
    build = ports / "sample_port" / version / "default"
    plugin = build / "bin" / "vise" / "plugins" / "private-name.asi"
    plugin.parent.mkdir(parents=True)
    plugin.write_bytes(b"fixture")
    (plugin.parent / "owned.asi.disabled").write_bytes(b"disabled")
    binary = build / "port.exe"
    content = b"not an executable"
    binary.write_bytes(content)
    asset = {"fileName": binary.name, "sha256": hashlib.sha256(content).hexdigest(), "sizeBytes": len(content)}
    save("settings.json", {"schema": 1, "gameDir": str(game), "gameExe": "game_scarlett_master.exe",
                           "deployRoot": str(ports), "ui": {"selectedRepo": "other/port", "selectedVersion": "3"}})
    save("ai-settings.json", {"fileAccessMode": "readOnly"})
    installed = dict(asset, repo=repo, version=version, buildId="default", directory=str(build),
                     installedAt="2026-08-11T10:10:00Z")
    save("launcher-builds.json", [installed])
    entry = {"repo": repo, "versions": [{"name": version.lower(), "executable": dict(asset, assetId="fixture"),
                                        "launch": {"arguments": ["{gameDir}"]}}]}
    save("repo-contract-v2-cache.json", {"schema": 1, "entries": [{"repo": repo, "version": version.lower(), "item": entry}]})
    save("workshop-installed.json", {"schemaVersion": 2, "records": [
        {"id": "sample.plugin", "kind": "mod", "enabled": False, "targetRepo": repo, "targetVersion": version,
         "targetBuildId": "default", "installedPath": str(build), "files": ["bin/vise/plugins/owned.asi"],
         "disabledFiles": ["bin/vise/plugins/owned.asi.disabled"]}]})
    run = {"Id": "db0be0ff-61ae-4d90-92e7-f6e21a812a18", "Repo": repo, "Build": version, "Ended": ended,
           "Seconds": 60, "ExitCode": -1073741819, "Forced": False, "BeforeWindow": False}
    before = dict(run, Id="a393341e-37b7-4099-8abd-23d901ae354f", Ended="2026-08-10T10:10:00Z", ExitCode=0)
    save("run-history.json", {"Schema": 1, "Runs": [run, before], "Bookmarks": []})
    calls = [(name, target) for name in ("get_crash_evidence", "compare_game_runs", "get_recent_changes",
                                          "inspect_game_directory", "inspect_mod_environment", "verify_game_files")]
    calls += [("get_game_run_diagnostics", {}), ("inspect_game_directory", dict(target, version="3")),
              ("inspect_mod_environment", {"path": str(root)})]
    result = call_tools(exe, root, calls)

    def body(rows, n):
        raw = rows[n]["content"][0]["text"]
        assert "private-name" not in raw and root.name not in raw
        return json.loads(raw)

    crash, comparison, changes, files, mods, verification, recent, wrong, blocked = [
        body(result, n) for n in range(2, 2 + len(calls))]
    assert crash["run"]["exitCodeHex"] == "0xC0000005" and crash["match"] == "exit_time", crash
    assert comparison["available"] and changes["available"], (comparison, changes)
    assert files.get("executablePresent") and files["missingArchives"], files
    for row in (files, mods, verification):
        assert row["match"] == "exit_time" and row["repo"] == repo and row["version"] == version and row["observedAt"], row
    assert mods["workshop"]["registered"] == 1 and mods["workshop"]["enabled"] == 0, mods
    assert mods["pluginCandidates"]["count"] == 1 and mods["pluginCandidates"]["unregistered"] == 1, mods
    assert mods["loadEvidence"]["markers"] == 0, mods
    assert verification["state"] == "matched" and verification["reference"] == "installation_snapshot", verification
    assert recent["latestRun"]["repository"] == repo
    assert wrong["state"] == "not_checked" and blocked["state"] == "invalid_arguments", (wrong, blocked)
    old = dict(target, occurredAt=before["Ended"])
    old_calls = [(tool, old) for tool in ("inspect_game_directory", "inspect_mod_environment", "verify_game_files")]
    stale = call_tools(exe, root, old_calls)
    for n in range(2, 2 + len(old_calls)):
        row = body(stale, n)
        assert row["state"] == "not_checked" and row["reason"] == "reinstalled_after_run", row
    save("workshop-installed.json", {"schemaVersion": 2, "records": []})
    empty = body(call_tools(exe, root, [("inspect_mod_environment", target)]), 2)
    assert empty["workshop"]["registered"] == 0 and empty["pluginCandidates"]["unregistered"] == 1, empty
    (root / "workshop-installed.json").unlink()
    missing = body(call_tools(exe, root, [("inspect_mod_environment", target)]), 2)
    assert missing["workshop"]["state"] == "not_checked" and missing["workshop"]["reason"] == "ledger_missing", missing
    assert missing["pluginCandidates"]["unregistered"] is None, missing
    latest = body(call_tools(exe, root, [("inspect_game_directory", {})]), 2)
    assert latest["match"] == "latest_matching" and latest["repo"] == repo, latest
    save("launcher-builds.json", [dict(installed, installedAt="")])
    binary.write_bytes(b"x" * len(content))
    mismatch = body(call_tools(exe, root, [("verify_game_files", old)]), 2)
    assert mismatch["state"] == "mismatch" and mismatch["gameArchives"] == "not_checked", mismatch
    print("PASS: stdio incident matching, installed snapshot, manual plugin, target refusal and digest mismatch")


if __name__ == "__main__":
    with TemporaryDirectory(dir=Path(sys.argv[2]).resolve()) as directory:
        check(Path(sys.argv[1]).resolve(), Path(directory))
