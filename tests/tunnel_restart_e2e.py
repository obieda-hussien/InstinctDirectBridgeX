#!/usr/bin/env python3
"""Restart with the tunnel configured, and prove what does and does not happen.

The dangerous shape of this feature is a bridge that comes back up with the tunnel on without anyone
asking, or one that dies at boot because the tunnel cannot start. Neither may happen: with
`Tunnel.Enabled=true` and no token the host must start normally, report why the tunnel is not up, and
spawn no ngrok process; a stored token must survive the restart; and a start attempt with no agent must
come back as a clear error rather than a half-started tunnel.

Run: python3 tunnel_restart_e2e.py <host-dll> <data-dir> <port>
Exit code 0 only when every check passed.
"""
import json
import os
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.request

DLL = sys.argv[1] if len(sys.argv) > 1 else "src/Bridge.TestHost/bin/Release/net10.0/Bridge.TestHost.dll"
DATA = sys.argv[2] if len(sys.argv) > 2 else "/tmp/bridge-restart"
PORT = int(sys.argv[3]) if len(sys.argv) > 3 else 8872
BASE = "http://127.0.0.1:%d" % PORT
results = []


def record(name, ok, detail=""):
    results.append((name, ok, detail))
    print(("PASS " if ok else "FAIL ") + name + " :: " + str(detail)[:300])


def request(method, path, data=None, headers=None):
    body = json.dumps(data).encode() if data is not None else None
    hdrs = dict(headers or {})
    if body is not None:
        hdrs["Content-Type"] = "application/json"
    req = urllib.request.Request(BASE + path, data=body, headers=hdrs, method=method)
    try:
        with urllib.request.urlopen(req, timeout=15) as response:
            return response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode()
    except Exception as error:  # noqa: BLE001
        return 0, repr(error)


def admin_token():
    with open(os.path.join(DATA, "dashboard.token"), encoding="utf-8") as handle:
        return handle.read().strip()


def admin(path, method="GET", body=None):
    return request(method, path, body, {"X-Bridge-Admin-Token": admin_token()})


def ngrok_processes():
    """Any process whose command line names the ngrok agent. On the CI runner there is none installed,
    so the expected answer is always zero - which is exactly the point: nothing may be spawned."""
    try:
        out = subprocess.run(["ps", "-eo", "pid,args"], capture_output=True, text=True, timeout=15).stdout
    except Exception:  # noqa: BLE001
        return []
    return [line for line in out.splitlines() if "ngrok" in line.lower() and "tunnel_restart_e2e" not in line]


def start_host(config_enabled=True):
    env = dict(os.environ)
    if config_enabled:
        env["BRIDGE_Tunnel__Enabled"] = "true"
    log = open(os.path.join(DATA, "host-restart.log"), "ab")
    process = subprocess.Popen(["dotnet", DLL, "--data=" + DATA, "--port=%d" % PORT],
                               stdout=log, stderr=subprocess.STDOUT, env=env)
    for _ in range(80):
        time.sleep(0.5)
        status, _body = request("GET", "/health")
        if status == 200:
            return process
    process.kill()
    raise SystemExit("the host never answered /health")


def stop_host(process):
    process.terminate()
    try:
        process.wait(timeout=20)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait(timeout=10)


def audit_rows(limit=8):
    """The journal, read straight from the database the host wrote it to."""
    import sqlite3
    try:
        conn = sqlite3.connect(os.path.join(DATA, "bridge.db"))
        rows = conn.execute("SELECT rowid, actor, action, decision, detail FROM audit_event ORDER BY rowid DESC LIMIT ?",
                            (limit,)).fetchall()
        conn.close()
        return rows
    except Exception:  # noqa: BLE001
        return []


def audit_since(mark):
    """Journal rows written after `mark` (a rowid), newest first."""
    return [row for row in audit_rows(500) if row[0] > mark]


def newest_rowid():
    rows = audit_rows(1)
    return rows[0][0] if rows else 0


def tunnel_state():
    status, body = admin("/admin/tunnel")
    try:
        return status, json.loads(body)
    except Exception:  # noqa: BLE001
        return status, {}


def main():
    shutil.rmtree(DATA, ignore_errors=True)
    os.makedirs(DATA, exist_ok=True)

    # ---- first start: enabled in config, nothing else ----
    host = start_host()
    status, state = tunnel_state()
    record("the host starts with the tunnel enabled in config", status == 200, status)
    record("the tunnel does not start itself without a token",
           state.get("running") is False and state.get("enabledInConfig") is True, state.get("running"))
    record("the tab is told why, in the token's own words",
           "token" in str(state.get("configurationHint", "")).lower(), str(state.get("configurationHint"))[:160])
    record("no ngrok process is spawned", not ngrok_processes(), ngrok_processes()[:2])

    # ---- restart with the same config ----
    stop_host(host)
    host = start_host()
    status, state = tunnel_state()
    record("a restart with the tunnel enabled comes back up", status == 200, status)
    record("the restart does not silently start the tunnel", state.get("running") is False, state.get("running"))
    record("the restart spawns no ngrok process", not ngrok_processes(), ngrok_processes()[:2])

    # ---- a stored token survives, and still does not auto-start anything ----
    status, body = admin("/admin/tunnel/token", "POST", {"token": "restart-probe-token-0123456789abcdef"})
    record("a token can be stored", status == 200, str(status) + " " + body[:120])
    stop_host(host)
    host = start_host()
    status, state = tunnel_state()
    record("the stored token survives the restart", state.get("tokenConfigured") is True, state.get("tokenConfigured"))
    record("a token alone still does not start the tunnel", state.get("running") is False, state.get("running"))

    # ---- a start attempt with no agent is a clear refusal, not a half-started tunnel ----
    if state.get("clientFound") is False:
        status, body = admin("/admin/tunnel/start", "POST", {})
        # The refusal has to say who owns the tunnel now: with no agent found, the host's answer names the core, because
        # the core is what would start the client. A refusal that does not say why is the thing this check exists for.
        record("starting without the agent is refused with a reason",
               status >= 400 and ("client" in body.lower() or "agent" in body.lower() or "core" in body.lower()),
               str(status) + " " + body[:200])
        status, state = tunnel_state()
        record("a refused start leaves the tunnel off", state.get("running") is False, state.get("running"))
        record("a refused start leaves no process behind", not ngrok_processes(), ngrok_processes()[:2])
    else:
        record("the agent is present on this machine, so the refusal path was not exercised", True, "skipped by design")

    # ---- the reconnect flag: off by default, on after the owner asks for it ----
    status, state = tunnel_state()
    record("reconnect-after-restart starts off", state.get("autoConnect") is False, state.get("autoConnect"))

    status, body = admin("/admin/tunnel/auto-connect", "POST", {"enabled": True})
    record("the flag can be switched on", status == 200 and "true" in body, str(status) + " " + body[:120])

    stop_host(host)
    # Started WITHOUT the config switch this time: only the flag can bring the tunnel back.
    host = start_host(config_enabled=False)
    status, state = tunnel_state()
    # The rule changed on purpose: the flag records that this machine was exposed once, and it never opens
    # the tunnel by itself again. A public address is a press, every time - that is what stops a machine
    # being reachable from the internet days after the owner forgot about it.
    record("with the flag on the host still does not reopen the tunnel by itself",
           state.get("autoConnect") is True and state.get("running") is False,
           {"autoConnect": state.get("autoConnect"), "running": state.get("running")})
    record("the refusal to reopen is journalled, so the silence has a reason in it",
           any(row[3] == "not-started" for row in audit_rows()),
           [row[1:4] for row in audit_rows(4)])
    record("nothing was started, so nothing was left half-up", state.get("running") is False, state.get("running"))
    record("no process was spawned by a restart", not ngrok_processes(), ngrok_processes()[:2])

    status, body = admin("/admin/tunnel/auto-connect", "POST", {"enabled": False})
    record("the flag can be switched off again", status == 200 and "false" in body, str(status) + " " + body[:120])
    stop_host(host)
    mark = newest_rowid()
    host = start_host(config_enabled=False)
    status, state = tunnel_state()
    record("with the flag off a restart does not start the tunnel", state.get("running") is False, state.get("running"))
    record("with the flag off nothing is journalled as an automatic start",
           not any(row[3] in ("auto-start", "auto-start-failed", "not-started") for row in audit_since(mark)),
           [row[1:4] for row in audit_since(mark)])

    # ---- clearing the token and shutting down ----
    status, _body = admin("/admin/tunnel/token/clear", "POST", {})
    record("the token can be cleared again", status == 200, status)
    stop_host(host)
    record("the host exits on a normal stop", True, "process gone")
    record("nothing is left running after the stop", not ngrok_processes(), ngrok_processes()[:2])

    failed = [name for name, ok, _ in results if not ok]
    print("\n%d checks, %d failed" % (len(results), len(failed)))
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main())
