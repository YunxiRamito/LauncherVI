"""Run with a built LauncherVI.exe. Only a loopback fixture is used as the repository catalog."""

from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Thread


def repository(name, vendor):
    return {
        "repo": name, "gpuVendor": vendor,
        "versions": [{"name": "20261201_1", "label": "v1.1.0", "notes": ["test notes"],
                      "executable": {"fileName": "fixture.exe", "sizeBytes": 30, "assetId": "fixture"}}],
    }


class Catalog(BaseHTTPRequestHandler):
    calls = []

    def log_message(self, *args):
        pass

    def do_GET(self):
        self.calls.append(self.headers.get("If-None-Match"))
        reply = [503, 200, 304, 503, 200, 200, 200, 304, 304][len(self.calls) - 1]
        self.send_response(reply)
        if reply == 200:
            self.send_header("ETag", f'"revision-{len(self.calls)}"')
        self.end_headers()
        if reply != 200:
            return
        repos = [repository("fixture/nv", "Nvidia"), repository("fixture/amd", "AMD")]
        if len(self.calls) == 5:
            repos = []
        elif len(self.calls) == 6:
            repos = [repository(f"fixture/item-{i}", "Nvidia") for i in range(160)]
        elif len(self.calls) == 7:
            template = repos[0]["versions"][0]
            repos[0]["versions"] = [
                {**template, "name": f"2026120{i}_1", "label": f"v1.0.{i}",
                 "gpuCompatibility": {"models": ["NONEXISTENT_TEST_GPU"]}} for i in range(1, 6)]
        self.wfile.write(json.dumps({"repos": repos}).encode())


def check(exe, directory, server):
    root = Path(directory)
    (root / "repository-filter.json").write_text(json.dumps(
        {"initialized": True, "source": "user", "brands": ["nvidia"]}), encoding="utf-8")
    (root / "settings.json").write_text(json.dumps({"schema": 1, "ui": {"language": "ja"}}), encoding="utf-8")
    appearance_file = root / "appearance.json"
    appearance = {"theme": "Dark", "windowStyle": "Windows10", "material": "Mica", "motionEffects": "Speed",
                  "useThemeColorOverride": True, "launcherAccentId": "vice-city-pink"}
    appearance_file.write_text(json.dumps(appearance), encoding="utf-8")
    env = dict(os.environ, LAUNCHER_VI_DATA=directory, LAUNCHER_APPEARANCE_DIR=directory,
               LAUNCHER_CONNECTION_DIR=directory, LAUNCHER_SKIP_PROTOCOL_REG="1", LAUNCHER_MCP_NO_GUI_LAUNCH="1",
               LAUNCHER_ALLOW_CATALOG_OVERRIDE="1",
               LAUNCHER_REPOSITORY_CATALOG_URL=f"http://127.0.0.1:{server.server_port}/repos")
    requests = [
        {"jsonrpc": "2.0", "id": 1, "method": "initialize",
         "params": {"protocolVersion": "2025-03-26", "capabilities": {},
                    "clientInfo": {"name": "catalog-test", "version": "1"}}},
        {"jsonrpc": "2.0", "method": "notifications/initialized"},
    ]

    def run_calls(calls):
        raw = "".join(json.dumps(request) + "\n" for request in requests + [
            {"jsonrpc": "2.0", "id": i, "method": "tools/call", "params": {"name": name, "arguments": args}}
            for i, (name, args) in enumerate(calls, start=2)])
        run = subprocess.run([str(exe), "--mcp"], cwd=exe.parent, env=env, input=raw.encode(), capture_output=True,
                             timeout=45, check=True)
        replies = [json.loads(line)["result"] for line in run.stdout.splitlines()][1:]
        assert len(replies) == len(calls)
        return replies

    calls = [("list_repositories", args) for args in [
        {}, {}, {"repoId": "FIXTURE/NV"}, {}, {}, {},
        {"includeAllBrands": False, "versionLimit": 2},
        {"includeAllBrands": True, "versionLimit": 2, "versionOffset": 2},
        {"repoId": "fixture/nv", "versionOffset": 4, "versionLimit": 2},
        {"versionLimit": 0}]]
    read = ("get_all_settings", {})
    pink = ("update_settings", {"appearance": {"launcherAccentId": "vice-city-pink"}})
    retired = ("update_settings", {"appearance": {"theme": "Light", "useThemeColorOverride": True}})
    replies = run_calls(calls + [pink, retired, read])
    assert len(server.RequestHandlerClass.calls) == 9
    settings = json.loads(replies.pop()["content"][0]["text"])
    assert json.loads(replies.pop()["content"][0]["text"])["error"] == "unsupported_setting"
    assert json.loads(replies.pop()["content"][0]["text"])["error"] == "custom_background_required"
    assert json.loads(appearance_file.read_text(encoding="utf-8")) == appearance
    assert "useThemeColorOverride" not in settings["appearance"]
    assert not settings["appearance"]["canCustomizeBackgroundAccent"] and settings["appearance"]["launcherAccentId"] is None
    labels = settings["uiLabels"]
    ja = json.loads((Path(__file__).resolve().parents[2] / "launcher-strings.json").read_text(encoding="utf-8-sig"))["ja"]
    assert labels["language"] == "ja" and labels["windowStyle"] == "Windows 10"
    assert labels["theme"] == ja["appearanceDark"] and labels["launcherAccentId"] == ja["themeColorFollowWallpaper"]
    assert labels["material"] == ja["appearanceMica"] and labels["motionEffects"] == ja["appearanceMotionSpeed"]
    assert replies.pop()["isError"]
    assert replies[0]["isError"] and all(not reply.get("isError") for reply in replies[1:])
    payloads = [reply["content"][0]["text"] for reply in replies]
    assert all(len(payload) < 24000 for payload in payloads)
    unavailable, live, detail, stale, empty, large, first, second, last = map(json.loads, payloads)
    assert unavailable["catalogStatus"] == "unavailable" and unavailable["catalog"] == []
    assert live["catalogSource"] == "live" and live["catalogStatus"] == "ready"
    assert live["downloadableCount"] == 2 and live["matchingBrandCount"] == 1
    assert [repo["repoId"] for repo in live["catalog"]] == ["fixture/nv", "fixture/amd"]
    assert [repo["matchesBrandFilter"] for repo in live["catalog"]] == [True, False]
    assert server.RequestHandlerClass.calls[2] == '"revision-2"'
    assert detail["catalogCount"] == 1 and detail["catalogSource"] == "live"
    version = detail["catalog"][0]["availableVersions"][0]
    assert version["gpuMatch"] == "universal" and version["notes"] == "test notes"
    assert stale["catalogStatus"] == "stale" and stale["downloadableCount"] is None
    assert stale["catalogCount"] == 2 and all(row["downloadable"] is None for row in stale["catalog"])
    assert empty["catalogStatus"] == "empty" and empty["downloadableCount"] == 0
    assert large["catalogTruncated"] and 0 < len(large["catalog"]) < large["catalogCount"] == 160
    assert first["catalogCount"] == 1 and first["allBrandCount"] == second["catalogCount"] == 2
    pages = [p["catalog"][0] for p in (first, second, last)]
    assert [p["nextVersionOffset"] for p in pages] == [2, 4, None]
    versions = [v for p in pages for v in p["availableVersions"]]
    assert len(versions) == len({v["name"] for v in versions}) == 5
    assert all(v["downloadable"] and v["gpuMatch"] in ("unknown", "no_match") and v["downloadBytes"] == 30 for v in versions)

    appearance.update(wallpaperMode="custom", wallpaperSource="sample.png", wallpaperKind="image", accentMode="wallpaper")
    appearance_file.write_text(json.dumps(appearance), encoding="utf-8")
    reset = ("update_settings", {"appearance": {"launcherAccentId": None}})
    invalid = ("update_settings", {"appearance": {"launcherAccentId": False}})
    custom = run_calls([pink, invalid, read, reset, read])
    assert json.loads(custom.pop(1)["content"][0]["text"])["error"] == "invalid_accent"
    assert all(not reply.get("isError") for reply in custom)
    selected, restored = (json.loads(reply["content"][0]["text"]) for reply in custom[1::2])
    assert selected["appearance"]["canCustomizeBackgroundAccent"] and selected["appearance"]["launcherAccentId"] == "vice-city-pink"
    assert selected["uiLabels"]["launcherAccentId"] == ja["styleViceCityPink"]
    assert restored["appearance"]["launcherAccentId"] is None
    assert restored["uiLabels"]["launcherAccentId"] == ja["themeColorFollowWallpaper"]


if __name__ == "__main__":
    with TemporaryDirectory(dir=Path.cwd(), prefix=".catalog-check-") as tmp, HTTPServer(("127.0.0.1", 0), Catalog) as http:
        Thread(target=http.serve_forever, daemon=True).start()
        try:
            check(Path(sys.argv[1]).resolve(strict=True), tmp, http)
        finally:
            http.shutdown()
    print("PASS: cache states, brand selection, independent GPU match, paged versions, response budget, localized UI labels and background accents")
