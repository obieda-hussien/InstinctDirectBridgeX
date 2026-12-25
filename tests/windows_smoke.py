#!/usr/bin/env python3
"""Exercise the bridge on a real Windows machine and record what actually happened.

Starts from a running bridge host, pairs the way a real client does, calls a fixed list of
tools, and writes {"verified": [...], "detail": {...}} - the shape scripts/generate_matrix.py
reads for WINDOWS_VERIFIED. A tool is listed as verified only when the call returned an ok
envelope on this machine. Anything that errors is recorded with its error and stays unverified.

Standard library only, so a CI runner needs nothing installed.

Usage: python windows_smoke.py <mcp-url> <data-dir> <output-json>
"""
import json
import os
import ssl
import sys
import time
import urllib.error
import urllib.request
import uuid

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import harness  # noqa: E402

REPORT = harness.Reporter("windows_smoke")

URL = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8849/mcp"
DATA_DIR = sys.argv[2] if len(sys.argv) > 2 else os.path.join(os.environ.get("RUNNER_TEMP", "/tmp"), "bridge-data")
OUT = sys.argv[3] if len(sys.argv) > 3 else "windows-evidence.json"
BASE = URL.rsplit("/mcp", 1)[0]

# The bridge serves TLS with a certificate it generates for itself, so a loopback client
# cannot verify it. Anything that is not loopback keeps normal verification.
LOOPBACK = any(host in URL for host in ("127.0.0.1", "localhost", "[::1]"))
CONTEXT = ssl._create_unverified_context() if URL.startswith("https") and LOOPBACK else None


def open_url(request, timeout):
    if CONTEXT is not None:
        return urllib.request.urlopen(request, timeout=timeout, context=CONTEXT)
    return urllib.request.urlopen(request, timeout=timeout)


def wait_until_ready(seconds=90):
    """The host takes a few seconds to migrate, mint a certificate and start listening."""
    deadline = time.time() + seconds
    last = None
    while time.time() < deadline:
        try:
            with open_url(BASE + "/health", 5) as response:
                if response.status < 500:
                    return True
                last = "http " + str(response.status)
        except Exception as error:
            last = type(error).__name__ + ": " + str(error)[:200]
        time.sleep(1)
    print("last readiness error: " + str(last))
    return False


def post(path, body, headers):
    request = urllib.request.Request(BASE + path, data=json.dumps(body).encode(), method="POST",
                                     headers={"Content-Type": "application/json", **headers})
    with open_url(request, 30) as response:
        return json.loads(response.read().decode())


def pair():
    token = admin_token()
    code = post("/admin/pairing", {}, {"X-Bridge-Admin-Token": token})["code"]
    return post("/pair", {"code": code, "client_name": "windows smoke"}, {})["access_token"]


_SESSION = {"id": None, "token": None}


def _ensure_session(token):
    """Initialize once and keep the Mcp-Session-Id.

    Since 0.6.0 the endpoint runs stateful - a task that finishes after its own request ended can only be
    pushed to the client that started it when the session survives that request - and the MCP spec
    requires the client to send the id back on every later request. A request without it is answered 400,
    so a probe that calls tools without initializing is testing the wrong thing.
    """
    if _SESSION["id"] and _SESSION["token"] == token:
        return _SESSION["id"]
    body = json.dumps({"jsonrpc": "2.0", "id": "init", "method": "initialize",
                       "params": {"protocolVersion": "2025-11-25", "capabilities": {},
                                  "clientInfo": {"name": "bridge-probe", "version": "1"}}}).encode()
    request = urllib.request.Request(URL, data=body, method="POST",
                                     headers={"Content-Type": "application/json",
                                              "Accept": "application/json, text/event-stream",
                                              "Authorization": "Bearer " + token})
    with open_url(request, 30) as response:
        session_id = response.headers.get("Mcp-Session-Id")
        response.read()
    _SESSION["id"] = session_id
    _SESSION["token"] = token
    return session_id


def call(token, tool, arguments):
    """One JSON-RPC tools/call over Streamable HTTP; the answer may come back as SSE."""
    body = json.dumps({"jsonrpc": "2.0", "id": str(uuid.uuid4()), "method": "tools/call",
                       "params": {"name": tool, "arguments": arguments}}).encode()
    headers = {"Content-Type": "application/json",
               "Accept": "application/json, text/event-stream",
               "Authorization": "Bearer " + token}
    session_id = _ensure_session(token)
    if session_id:
        headers["Mcp-Session-Id"] = session_id
    request = urllib.request.Request(URL, data=body, method="POST", headers=headers)
    with open_url(request, 90) as response:
        raw = response.read().decode("utf-8", "replace")
    payload = None
    for line in raw.splitlines():
        if line.startswith("data: "):
            payload = line[6:]
            break
    if payload is None:
        payload = raw
    envelope = json.loads(payload)
    if "error" in envelope:
        return False, envelope["error"]
    content = envelope.get("result", {}).get("content") or []
    text = content[0].get("text", "") if content else ""
    try:
        data = json.loads(text)
    except Exception:
        return False, {"unparsed": text[:300]}
    if isinstance(data, dict) and data.get("ok") is False:
        return False, data
    return True, data


def admin_token():
    """The admin token: plain from the file, or asked of the host when the file is protected (Windows DPAPI)."""
    path = os.path.join(DATA_DIR, "dashboard.token")
    try:
        with open(path, "rb") as handle:
            text = handle.read().decode("utf-8").strip()
        if len(text) >= 32 and all(c in "0123456789abcdefABCDEF" for c in text):
            return text
    except (OSError, UnicodeDecodeError):
        pass
    import subprocess
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    candidates = [os.environ.get("BRIDGE_HOST_EXE", ""),
                  os.path.join(root, "src", "Bridge.Server", "bin", "Release", "net10.0-windows", "InstinctBridgeX.exe"),
                  os.path.join(root, "src", "Bridge.Server", "bin", "Debug", "net10.0-windows", "InstinctBridgeX.exe")]
    for exe in candidates:
        if not exe or not os.path.exists(exe):
            continue
        out = subprocess.run([exe, "--print-admin-token", "--data=" + DATA_DIR],
                             capture_output=True, text=True, timeout=120)
        token = (out.stdout or "").strip()
        if len(token) >= 32:
            return token
    raise SystemExit("the admin token could not be read: the file is protected and no host exe answered")


def approve(confirmation_id):
    """Answer the confirmation gate the way the owner does: from the machine, with the admin token."""
    request = urllib.request.Request(
        BASE + "/admin/confirmations/" + confirmation_id,
        data=json.dumps({"decision": "approve"}).encode(), method="POST",
        headers={"X-Bridge-Admin-Token": admin_token(), "Content-Type": "application/json"})
    with open_url(request, 20) as response:
        return json.loads(response.read().decode())


def call_confirming(token, tool, arguments):
    """Call a tool, answering the confirmation gate if it asks, and say whether it asked."""
    ok, data = call(token, tool, arguments)
    if ok:
        return True, data, None
    detail = ""
    try:
        detail = str(((data or {}).get("error") or {}).get("detail") or "")
    except Exception:
        detail = ""
    marker = "owner confirmation required: "
    if marker not in detail:
        return False, data, None
    confirmation_id = detail.split(marker, 1)[1].split()[0].strip()
    approve(confirmation_id)
    ok, data = call(token, tool, arguments)
    return ok, data, confirmation_id


def main():
    if not wait_until_ready():
        print("the bridge host never answered at " + BASE + "/health")
        sys.exit(2)
    work = os.path.join(DATA_DIR, "smoke")
    os.makedirs(work, exist_ok=True)
    text_file = os.path.join(work, "hello.txt")
    copy_file = os.path.join(work, "copy.txt")
    moved_file = os.path.join(work, "moved.txt")

    plan = [
        ("bridge.ping", {}),
        ("bridge.status", {}),
        ("bridge.capabilities", {}),
        ("bridge.health", {}),
        ("bridge.audit_tail", {"limit": 10}),
        ("system.info", {}),
        ("system.drives", {}),
        ("system.network_adapters", {}),
        ("system.local_time", {}),
        ("system.services", {"max": 5}),
        ("system.env_get", {"name": "PATH"}),
        ("process.list", {"max": 5}),
        ("filesystem.create_directory", {"path": work}),
        ("filesystem.write_text", {"path": text_file, "content": "hello from a windows runner\nsecond line\n"}),
        ("filesystem.read_text", {"path": text_file}),
        ("filesystem.stat", {"path": text_file, "include_hash": True}),
        ("filesystem.hash", {"path": text_file}),
        ("filesystem.tail", {"path": text_file, "lines": 1}),
        ("filesystem.copy", {"source": text_file, "destination": copy_file, "overwrite": True}),
        ("filesystem.move", {"source": copy_file, "destination": moved_file, "overwrite": True}),
        ("filesystem.search", {"root": work, "pattern": "*.txt"}),
        ("filesystem.list_directory", {"path": work}),
        ("filesystem.delete", {"path": moved_file}),
        ("applications.list_installed", {}),
        ("applications.list_start_menu", {"max": 5}),
        ("desktop.session_state", {}),
        ("desktop.list_screens", {}),
        ("desktop.list_windows", {}),
        ("desktop.foreground_window", {}),
        ("desktop.screenshot", {}),
        ("desktop.clipboard_set", {"text": "bridge windows smoke"}),
        ("desktop.clipboard_get", {}),
        ("desktop.send_keys", {"chord": "ctrl+shift+t"}),
        ("desktop.type_text", {"text": "smoke"}),
        ("network.gateway", {}),
        ("network.public_ip", {}),
        ("network.diagnose", {}),
        ("shell.run", {"command": "echo windows-smoke", "shell": "cmd"}),
        ("shell.run", {"command": "Get-Date -Format o", "shell": "powershell"}),
    ]

    token = pair()
    verified, detail = [], {}
    for tool, arguments in plan:
        try:
            ok, data, confirmation_id = call_confirming(token, tool, arguments)
        except Exception as error:  # a transport failure is a real result, not a crash
            ok, data, confirmation_id = False, {"exception": str(error)[:400]}, None
        key = tool if tool not in detail else tool + "#2"
        detail[key] = {"ok": ok, "sample": json.dumps(data)[:600]}
        if confirmation_id:
            detail[key]["confirmation"] = confirmation_id
            REPORT.record(True, key + " asked first", "refused, owner approved " + confirmation_id)
        if ok:
            verified.append(tool)
        REPORT.record(ok, key, data)

    # Durable tasks: start one, wait, read it back.
    try:
        ok, started = call(token, "tasks.start", {"tool": "shell.run", "arguments_json": json.dumps({"command": "echo durable"})})
        detail["tasks.start"] = {"ok": ok, "sample": json.dumps(started)[:600]}
        if ok:
            verified.append("tasks.start")
            task_id = (started.get("data") or {}).get("task_id") or started.get("task_id")
            for _ in range(20):
                time.sleep(0.5)
                ok2, state = call(token, "tasks.status", {"task_id": task_id})
                if ok2 and str((state.get("data") or {}).get("state", "")).lower() in ("completed", "failed", "canceled"):
                    break
            for tool, args in (("tasks.status", {"task_id": task_id}), ("tasks.result", {"task_id": task_id}), ("tasks.list", {"limit": 5})):
                try:
                    ok3, data3 = call(token, tool, args)
                except Exception as error:
                    ok3, data3 = False, {"exception": str(error)[:400]}
                detail[tool] = {"ok": ok3, "sample": json.dumps(data3)[:600]}
                if ok3:
                    verified.append(tool)
                REPORT.record(ok3, tool, data3)
    except Exception as error:
        detail["tasks.start"] = {"ok": False, "exception": str(error)[:400]}
        REPORT.record(False, "tasks.start", str(error)[:220])

    # The pairing route, on its own: it must issue a code with the admin token and refuse without it.
    try:
        with open(os.path.join(DATA_DIR, "dashboard.token")) as handle:
            admin = handle.read().strip()
        with open_url(urllib.request.Request(BASE + "/admin/pairing", data=b"", method="POST",
                                             headers={"X-Bridge-Admin-Token": admin}), 20) as response:
            authorized = json.loads(response.read().decode())
        detail["admin.pairing_with_token"] = {"ok": True, "sample": json.dumps(authorized)[:200]}
        verified.append("admin.pairing")
        REPORT.record(True, "admin.pairing", authorized)
        try:
            open_url(urllib.request.Request(BASE + "/admin/pairing", data=b"", method="POST"), 20)
            detail["admin.pairing_without_token"] = {"ok": False, "sample": "expected 401, got success"}
            REPORT.record(False, "admin.pairing_without_token", "expected 401, got success")
        except urllib.error.HTTPError as refused:
            good = refused.code == 401
            detail["admin.pairing_without_token"] = {"ok": good, "sample": "HTTP " + str(refused.code)}
            REPORT.record(good, "admin.pairing_without_token", "HTTP " + str(refused.code))
    except Exception as error:
        detail["admin.pairing_with_token"] = {"ok": False, "exception": str(error)[:300]}
        REPORT.record(False, "admin.pairing", str(error)[:200])

    evidence = {
        "platform": sys.platform,
        "machine": os.environ.get("COMPUTERNAME", ""),
        "generated_at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "verified": sorted(set(verified)),
        "detail": detail,
    }
    with open(OUT, "w") as handle:
        json.dump(evidence, handle, indent=2)
    print("verified %d of %d tool calls; wrote %s" % (len(set(verified)), len(detail), OUT))
    # A probe that printed FAIL and exited 0 was how five failing checks once read as a green job.
    sys.exit(REPORT.finish())


if __name__ == "__main__":
    main()
