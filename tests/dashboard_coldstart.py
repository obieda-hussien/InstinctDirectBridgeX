#!/usr/bin/env python3
"""Reproduce the order that broke on the user's laptop: dashboard first, host second.

The dashboard is opened before the bridge has ever run, so no admin token exists yet. It must not
get stuck unauthorized; once the host starts it has to come up online on its own, without the app
being restarted. This script starts the dashboard, waits, starts the host, and then insists that the
window ends up saying BRIDGE ONLINE.

Usage: python dashboard_coldstart.py <dashboard-exe> <host-dll> <output-dir>
"""
import json
import os
import ssl
import subprocess
import sys
import time
import urllib.request
import uuid

DASHBOARD = sys.argv[1]
HOST = sys.argv[2]
OUT = sys.argv[3] if len(sys.argv) > 3 else "."
URL = "https://127.0.0.1:8787/mcp"
BASE = URL.rsplit("/mcp", 1)[0]
DATA_DIR = os.path.join(os.environ.get("LOCALAPPDATA", "/tmp"), "InstinctBridgeX")
CONTEXT = ssl._create_unverified_context()


def open_url(request, timeout):
    return urllib.request.urlopen(request, timeout=timeout, context=CONTEXT)


def post(path, body, headers):
    request = urllib.request.Request(BASE + path, data=json.dumps(body).encode(), method="POST",
                                     headers={"Content-Type": "application/json", **headers})
    with open_url(request, 30) as response:
        return json.loads(response.read().decode())


def pair():
    with open(os.path.join(DATA_DIR, "dashboard.token")) as handle:
        admin_token = handle.read().strip()
    code = post("/admin/pairing", {}, {"X-Bridge-Admin-Token": admin_token})["code"]
    return post("/pair", {"code": code, "client_name": "coldstart probe"}, {})["access_token"]


_SESSION = {"id": None, "token": None}


def _ensure_session(token):
    """Initialize once and keep the Mcp-Session-Id: the endpoint is stateful since 0.6.0, and a tools/call
    without the id the server hands out at initialize is answered 400 by design."""
    if _SESSION["id"] and _SESSION["token"] == token:
        return _SESSION["id"]
    body = json.dumps({"jsonrpc": "2.0", "id": "init", "method": "initialize",
                       "params": {"protocolVersion": "2025-11-25", "capabilities": {},
                                  "clientInfo": {"name": "coldstart-probe", "version": "1"}}}).encode()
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
    envelope = json.loads(payload if payload is not None else raw)
    content = envelope.get("result", {}).get("content") or []
    text = content[0].get("text", "") if content else ""
    try:
        data = json.loads(text)
    except Exception:
        return False, {"unparsed": text[:200]}
    return not (isinstance(data, dict) and data.get("ok") is False), data


def main():
    os.makedirs(OUT, exist_ok=True)
    report = {}

    # 1. Open the dashboard while nothing else is running. It has no token to read yet.
    dashboard = subprocess.Popen([DASHBOARD])
    report["dashboard_started_first"] = True
    time.sleep(10)

    # 2. Start the host afterwards, exactly as he did.
    host = subprocess.Popen(["dotnet", HOST])
    report["host_started_after"] = True
    up = False
    for _ in range(60):
        time.sleep(1)
        try:
            with open_url(BASE + "/health", 3) as response:
                if response.status < 500:
                    up = True
                    break
        except Exception:
            pass
    report["host_came_up"] = up
    if not up:
        print("the host never came up")
        json.dump(report, open(os.path.join(OUT, "coldstart-report.json"), "w"), indent=2)
        host.kill(); dashboard.kill()
        sys.exit(2)

    token = pair()
    window = None
    for _ in range(30):
        ok, data = call(token, "desktop.list_windows", {})
        if ok:
            for candidate in (data.get("data") or {}).get("windows", []):
                if "Instinct Direct Bridge X" in str(candidate.get("title", "")):
                    window = candidate
                    break
        if window:
            break
        time.sleep(1)
    report["window"] = window
    if window is None:
        print("the dashboard window was not found")
        json.dump(report, open(os.path.join(OUT, "coldstart-report.json"), "w"), indent=2)
        host.kill(); dashboard.kill()
        sys.exit(3)

    # 3. Give the dashboard its poll interval, then look for the online pill in its own UI.
    online = False
    seen = []
    for attempt in range(24):
        time.sleep(5)
        ok, found = call(token, "desktop.uia_find", {"window_handle": window["handle"], "max": 200})
        if ok:
            texts = [str(element.get("name", "")) for element in (found.get("data") or {}).get("elements", [])]
            seen = [text for text in texts if "BRIDGE" in text.upper() or "REFUSED" in text.upper()]
            if any("BRIDGE ONLINE" in text.upper() for text in texts):
                online = True
                break
    report["dashboard_online_without_restart"] = online
    report["status_texts_seen"] = seen

    ok, shot = call(token, "desktop.screenshot_window", {"handle": window["handle"]})
    if ok:
        source = (shot.get("data") or {}).get("path")
        if source and os.path.exists(source):
            target = os.path.join(OUT, "coldstart-final.png")
            open(target, "wb").write(open(source, "rb").read())
            report["screenshot"] = target

    json.dump(report, open(os.path.join(OUT, "coldstart-report.json"), "w"), indent=2)
    host.kill(); dashboard.kill()
    print(json.dumps(report, indent=2)[:1200])
    sys.exit(0 if online else 1)


if __name__ == "__main__":
    main()
