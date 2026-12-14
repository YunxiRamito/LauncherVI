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
        reply = [503, 200, 304, 503, 200, 200][len(self.calls) - 1]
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
        self.wfile.write(json.dumps({"repos": repos}).encode())


def check(exe, directory, server):
    root = Path(directory)
    (root / "repository-filter.json").write_text(json.dumps(
        {"initialized": True, "source": "user", "brands": ["nvidia"]}), encoding="utf-8")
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
    for i, args in enumerate([{}, {}, {"repoId": "FIXTURE/NV"}, {}, {}, {}], start=2):
        requests.append({"jsonrpc": "2.0", "id": i, "method": "tools/call",
                         "params": {"name": "list_repositories", "arguments": args}})
    raw = "".join(json.dumps(request) + "\n" for request in requests)
    run = subprocess.run([str(exe), "--mcp"], cwd=exe.parent, env=env, input=raw.encode(), capture_output=True,
                         timeout=45, check=True)
    replies = [json.loads(line)["result"] for line in run.stdout.splitlines()][1:]
    assert len(replies) == 6 and len(server.RequestHandlerClass.calls) == 6
    assert replies[0]["isError"] and all(not reply.get("isError") for reply in replies[1:])
    payloads = [reply["content"][0]["text"] for reply in replies]
    assert all(len(payload) < 24000 for payload in payloads)
    unavailable, live, detail, stale, empty, large = map(json.loads, payloads)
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


if __name__ == "__main__":
    with TemporaryDirectory(dir=Path.cwd(), prefix=".catalog-check-") as tmp, HTTPServer(("127.0.0.1", 0), Catalog) as http:
        Thread(target=http.serve_forever, daemon=True).start()
        try:
            check(Path(sys.argv[1]).resolve(strict=True), tmp, http)
        finally:
            http.shutdown()
    print("PASS: unavailable, live, conditional refresh, picker filter, stale, empty and bounded catalog")
