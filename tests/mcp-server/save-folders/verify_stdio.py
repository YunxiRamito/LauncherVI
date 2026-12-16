"""Windows only. Run in workspace.ps1 with a normal-integrity disposable build
at GTAVI_TMP/mcp-pub. A low-integrity process cannot join this private desktop
or write save directories. Never switch desktops for the user or send global input."""
import ctypes as c
from ctypes import wintypes as w
import json
import msvcrt
import os
from pathlib import Path
import queue
import threading
import time
import uuid
import zipfile


def check(ok, label):
    if not ok:
        raise RuntimeError(label)


def api(lib, name, result, *args):
    func = getattr(lib, name)
    func.restype, func.argtypes = result, args
    return func


class Startup(c.Structure):
    _fields_ = [("cb", w.DWORD), ("reserved", w.LPWSTR), ("desktop", w.LPWSTR),
                ("title", w.LPWSTR), ("dimensions", w.DWORD * 7), ("flags", w.DWORD),
                ("show", w.WORD), ("reserved2", w.WORD), ("reserved3", c.c_void_p),
                ("stdin", w.HANDLE), ("stdout", w.HANDLE), ("stderr", w.HANDLE)]


class Process(c.Structure):
    _fields_ = [("process", w.HANDLE), ("thread", w.HANDLE), ("pid", w.DWORD), ("tid", w.DWORD)]


user = c.WinDLL("user32", use_last_error=True)
kernel = c.WinDLL("kernel32", use_last_error=True)
callback = c.WINFUNCTYPE(w.BOOL, w.HWND, w.LPARAM)
create_desktop = api(user, "CreateDesktopW", w.HANDLE, w.LPCWSTR, w.LPCWSTR, c.c_void_p, w.DWORD, w.DWORD, c.c_void_p)
close_desktop = api(user, "CloseDesktop", w.BOOL, w.HANDLE)
set_desktop = api(user, "SetThreadDesktop", w.BOOL, w.HANDLE)
get_desktop = api(user, "GetThreadDesktop", w.HANDLE, w.DWORD)
current_thread = api(kernel, "GetCurrentThreadId", w.DWORD)
enumerate_windows = api(user, "EnumDesktopWindows", w.BOOL, w.HANDLE, callback, w.LPARAM)
owner = api(user, "GetWindowThreadProcessId", w.DWORD, w.HWND, c.POINTER(w.DWORD))
control = api(user, "GetDlgItem", w.HWND, w.HWND, c.c_int)
window_class = api(user, "GetClassNameW", c.c_int, w.HWND, w.LPWSTR, c.c_int)
message = api(user, "SendMessageTimeoutW", w.LPARAM, w.HWND, w.UINT, w.WPARAM, w.LPARAM, w.UINT,
              w.UINT, c.POINTER(c.c_size_t))
create = api(kernel, "CreateProcessW", w.BOOL, w.LPCWSTR, w.LPWSTR, c.c_void_p, c.c_void_p, w.BOOL,
             w.DWORD, c.c_void_p, w.LPCWSTR, c.POINTER(Startup), c.POINTER(Process))
close = api(kernel, "CloseHandle", w.BOOL, w.HANDLE)
wait = api(kernel, "WaitForSingleObject", w.DWORD, w.HANDLE, w.DWORD)
stop = api(kernel, "TerminateProcess", w.BOOL, w.HANDLE, w.UINT)
exit_code = api(kernel, "GetExitCodeProcess", w.BOOL, w.HANDLE, c.POINTER(w.DWORD))

temp = Path(os.environ["GTAVI_TMP"]).resolve(strict=True)
exe = (temp / "mcp-pub" / "LauncherVI.exe").resolve(strict=True)
check(temp in exe.parents and temp.drive.lower() != "c:", "expected disposable project-drive copy")
base = temp / ("stdio-saves-" + uuid.uuid4().hex)
data = base / "settings"
data.mkdir(parents=True)
source, target = (base / folder / "7952987A" / "saves" for folder in ("source", "destination"))
profile = Path("654321", "sample-player")


def slot_id(number):
    name = f"SARC{number:04d}"
    digest = 0xcbf29ce484222325
    for byte in name.encode():
        digest = ((digest ^ byte) * 0x100000001b3) & ((1 << 64) - 1)
    return f"{name}~{digest:016x}"


one, two, replaced, added = map(slot_id, (9, 15, 0, 6))
autosave = slot_id(15)
nested = source / profile / "Player~0123456789abcdef" / "v16"
nested.mkdir(parents=True)
for folder, slot, version, content, progress in [(source, one, "v2", b"new", "Drive (42.5%)"),
                                                 (source, two, "v2", b"extra", "Race (76%)"),
                                                 (target, replaced, "v1", b"old", "Previous (31%)"),
                                                 (target, autosave, "v1", b"preserve", "Autosave (20%)")]:
    directory = folder / profile / slot / version
    directory.mkdir(parents=True)
    (directory / "0").write_bytes(content)
    (directory / "1").write_bytes(bytes(0x24) + progress.encode("utf-16-le"))
    fields = (slot[:8].encode(), b"Test", b"save")
    (directory / "manifest").write_bytes(b"".join(len(value).to_bytes(4, "little") + value for value in fields))
settings = {"schema": 1, "ui": {"language": "en", "selectedRepo": "example/test"},
            "saves": {"dir": str(target), "autoBackup": False, "keepBackups": 10}}
(data / "settings.json").write_text(json.dumps(settings), encoding="utf8")
(data / "ai-settings.json").write_text('{"fileAccessMode":"ask"}', encoding="utf8")
os.environ.update(LAUNCHER_VI_DATA=str(data), LAUNCHER_APPEARANCE_DIR=str(data),
                  LAUNCHER_CONNECTION_DIR=str(data), LAUNCHER_SKIP_PROTOCOL_REG="1", LAUNCHER_MCP_NO_GUI_LAUNCH="1")

desktop_name = "LauncherVISaves_" + uuid.uuid4().hex
desktop = create_desktop(desktop_name, None, None, 0, 0x1FF, None)
check(desktop, "create dedicated desktop")
original = get_desktop(current_thread())
process = Process()
responses = queue.Queue()
sequence = 0


def own(hwnd):
    pid = w.DWORD()
    return hwnd and owner(hwnd, c.byref(pid)) and pid.value == process.pid and wait(process.process, 0) == 258


def send(hwnd, code, wp=0, lp=0):
    check(own(hwnd), "refused non-fixture window")
    result = c.c_size_t()
    check(message(hwnd, code, wp, lp, 2, 4000, c.byref(result)), "fixture message failed")
    return result.value


def text(hwnd):
    buf = c.create_unicode_buffer(65536)
    send(hwnd, 13, len(buf), c.addressof(buf))
    return buf.value


def choose(allow):
    end = time.monotonic() + 15
    while time.monotonic() < end:
        windows = []

        @callback
        def visit(hwnd, _):
            if own(hwnd):
                cls = c.create_unicode_buffer(128)
                window_class(hwnd, cls, len(cls))
                if cls.value == "#32770":
                    windows.append(hwnd)
            return True

        enumerate_windows(desktop, visit, 0)
        if windows:
            check(len(windows) == 1, "ambiguous test dialogs")
            dialog = windows[0]
            check(text(dialog) == "Launcher VI · MCP · Import the selected saves?", "wrong fixture dialog")
            body = text(control(dialog, 100))
            check(all(item in body for item in (str(source), str(target), str(profile / one), str(profile / two),
                                                str(profile / replaced), str(profile / added), "Manual slot 9", "Manual slot 6", "Autosave slot",
                                                "Previous (31%)", "Drive (42.5%)", "Race (76%)",
                                                "Replace · v1 → v2", "Add · v2")), "missing scope in approval")
            check(send(dialog, 0x0400) & 0xffff == 2, "cancel must be the default")
            button = control(dialog, 1 if allow else 2)
            check(own(button) and own(dialog), "button must belong to fixture")
            send(button, 0x00F5)  # BM_CLICK on a child of our hidden test process only.
            return
        if not responses.empty():
            response = json.loads(responses.get_nowait())
            result = json.loads(response["result"]["content"][0]["text"])
            raise RuntimeError("no dialog, returned " + str(result.get("error", "unknown")))
        time.sleep(.04)
    raise TimeoutError("No matching dialog in fixture")


def request(method, params, decision=None):
    global sequence
    sequence += 1
    command = {"jsonrpc": "2.0", "id": sequence, "method": method, "params": params}
    os.write(writer, json.dumps(command).encode() + b"\n")
    if decision is not None:
        choose(decision)
    try:
        line = responses.get(timeout=60)
    except queue.Empty:
        line = None
    if not line:
        code = w.DWORD()
        exit_code(process.process, c.byref(code))
        raise RuntimeError(f"No reply to {method}, exit code {code.value:#x}, stderr bytes {(base / 'stderr.txt').stat().st_size}")
    response = json.loads(line)
    check(response.get("id") == sequence and "result" in response, "command failed")
    result = response["result"]
    return json.loads(result["content"][0]["text"]) if method == "tools/call" else result


def receive():
    with os.fdopen(reader, "rb") as stream:
        for line in stream:
            responses.put(line)
        responses.put(None)


try:
    check(set_desktop(desktop), "bind isolated test thread")
    stdin, writer = os.pipe()
    reader, stdout = os.pipe()
    with (base / "stderr.txt").open("wb") as stderr:
        for fd in (stdin, stdout, stderr.fileno()):
            os.set_inheritable(fd, True)
        si = Startup(cb=c.sizeof(Startup), desktop="WinSta0\\" + desktop_name, flags=0x100, stdin=msvcrt.get_osfhandle(stdin),
                     stdout=msvcrt.get_osfhandle(stdout), stderr=msvcrt.get_osfhandle(stderr.fileno()))
        cmd = c.create_unicode_buffer(f'"{exe}" --mcp')
        if not create(str(exe), cmd, None, None, True, 0x08000000, None, str(exe.parent), c.byref(si), c.byref(process)):
            raise c.WinError(c.get_last_error())
    close(process.thread)
    os.close(stdin)
    os.close(stdout)
    threading.Thread(target=receive, daemon=True).start()
    greeting = request("initialize", {"protocolVersion": "2025-03-26", "capabilities": {}})
    check(greeting["serverInfo"]["name"] == "launcher-vi", "wrong server")
    names = {tool["name"] for tool in request("tools/list", {})["tools"]}
    check({"scan_saves_directory", "import_saves_from_directory"} <= names, "missing save tools")
    scan = request("tools/call", {"name": "scan_saves_directory", "arguments": {"path": str(nested)}})
    check(scan["ok"] and len(scan["roots"]) == 1 and scan["roots"][0]["root"] == str(source) and
          {slot["id"] for slot in scan["roots"][0]["slots"]} == {one, two} and "sample-player" not in json.dumps(scan),
          "nested scan or privacy")
    print("PASS stdio catalog and read-only scan from Player/v16", flush=True)
    call = {"name": "import_saves_from_directory", "arguments": {"sourceRoot": str(source),
            "slotIds": [one, two], "targetSlots": [0, 6], "conflictMode": "replace"}}
    before = (data / "settings.json").read_bytes()
    for args in ({"slotIds": [one], "targetSlot": 15}, {"slotIds": [two]}, {"slotIds": [one, two], "targetSlots": [7, 15]}):
        blocked = request("tools/call", {"name": call["name"], "arguments": {**args, "sourceRoot": str(source),
                                                                           "conflictMode": "replace"}})
        check(blocked.get("error") in ("invalid_arguments", "invalid_target_slot"), "autosave destination")
    print("PASS explicit, batch and legacy autosave destinations blocked", flush=True)
    skip = request("tools/call", {"name": call["name"], "arguments": {"sourceRoot": str(source), "slotIds": [one],
                                                                       "targetSlot": 0}})
    check(skip.get("skipped") == 1, "skip check failed " + str(skip.get("error")))
    print("PASS no implicit replacement", flush=True)
    denied = request("tools/call", call, False)
    check(denied.get("error") == "confirmation_required" and (target / profile / replaced / "v1/0").read_bytes() == b"old"
          and not (target / profile / added).exists() and not list((data / "save-backups").glob("*.zip")), "denial")
    print("PASS dialog scope, default cancel and no writes after refusal", flush=True)
    result = request("tools/call", call, True)
    check(result.get("ok") and result["imported"] == 2 and result["replaced"] == 1 and result["skipped"] == 0,
          "approved import")
    check((target / profile / replaced / "v2/0").read_bytes() == b"new" and (target / profile / added / "v2/0").read_bytes() == b"extra"
          and not (target / profile / replaced / "v1").exists() and (source / profile / one / "v2/0").read_bytes() == b"new"
          and (target / profile / autosave / "v1/0").read_bytes() == b"preserve"
          and [item["targetSlot"] for item in result["mappings"]] == [0, 6]
          and not (target / profile / nested.parent.name).exists(), "selected slots only")
    backups = list((data / "save-backups").glob("*.zip"))
    check(len(backups) == 1, "expected exactly one safety backup")
    with zipfile.ZipFile(backups[0]) as backup:
        check(any(name.endswith(replaced + "/v1/0") and backup.read(name) == b"old" for name in backup.namelist()), "backup payload")
    check((data / "settings.json").read_bytes() == before, "configuration unchanged")
    print("PASS approved import of two slots, one replacement, original ZIP and unchanged settings", flush=True)
    (data / "ai-settings.json").write_text('{"fileAccessMode":"readOnly"}', encoding="utf8")
    check(request("tools/call", call).get("error") == "read_only", "permission downgrade")
    os.close(writer)
    code = w.DWORD()
    check(wait(process.process, 10000) == 0 and exit_code(process.process, c.byref(code)) and code.value == 0, "shutdown")
    print("PASS read-only downgrade and clean process exit", flush=True)
finally:
    if process.process:
        if wait(process.process, 0) == 258:
            stop(process.process, 1)
            wait(process.process, 5000)
        close(process.process)
    set_desktop(original)
    close_desktop(desktop)
