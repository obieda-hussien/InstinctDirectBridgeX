#!/usr/bin/env python3
"""End-to-end check of the real tunnel: a public address comes up, answers from outside, and the
kill switch removes it.

This is the one test that exercises the Cloudflare handshake for real, so it needs a machine with an
internet path for cloudflared and the cloudflared binary next to the bridge host.

    python3 tunnel_e2e.py <loopback-base-url> <token-file>

The loopback calls in this script use an unverified TLS context because the bridge's loopback
certificate is self-signed and the pinning that protects the dashboard lives in the dashboard. The
public calls verify normally: that side is Cloudflare's certificate.
"""
import json
import os
import ssl
import sys
import time
import urllib.error
import urllib.request

BASE = sys.argv[1] if len(sys.argv) > 1 else "https://127.0.0.1:8787"
TOKEN_FILE = sys.argv[2] if len(sys.argv) > 2 else None
LOOPBACK = ssl.create_default_context()
LOOPBACK.check_hostname = False
LOOPBACK.verify_mode = ssl.CERT_NONE
PUBLIC = ssl.create_default_context()
results = []


def record(name, ok, detail=""):
    results.append((name, ok, detail))
    print(("PASS " if ok else "FAIL ") + name + " :: " + str(detail)[:400])


def read_token(path):
    """Plain from the file, or asked of the host when the file is protected (Windows DPAPI since 1.12)."""
    try:
        text = open(path, "rb").read().decode("utf-8").strip()
        if len(text) >= 32 and all(c in "0123456789abcdefABCDEF" for c in text):
            return text
    except (OSError, UnicodeDecodeError):
        pass
    import subprocess
    data = os.path.dirname(os.path.abspath(path))
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    for exe in [os.environ.get("BRIDGE_HOST_EXE", ""),
                os.path.join(root, "src", "Bridge.Server", "bin", "Release", "net10.0-windows", "InstinctBridgeX.exe")]:
        if exe and os.path.exists(exe):
            out = subprocess.run([exe, "--print-admin-token", "--data=" + data],
                                 capture_output=True, text=True, timeout=120)
            if (out.stdout or "").strip():
                return out.stdout.strip()
    return ""


def call(method, url, context, token=None, body=None):
    data = json.dumps(body).encode() if body is not None else None
    headers = {"Content-Type": "application/json"} if data else {}
    if token:
        headers["X-Bridge-Admin-Token"] = token
    request = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=30, context=context) as response:
            return response.status, response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode()
    except Exception as error:  # noqa: BLE001 - a dead address is a result
        return 0, repr(error)


def main():
    token = read_token(TOKEN_FILE) if TOKEN_FILE else ""
    if not token:
        record("admin token available", False, "no token file")
        return 1

    # The agent is fetched through the bridge's own endpoint, which verifies the published SHA-256.
    status, body = call("POST", BASE + "/admin/tunnel/agent/download", LOOPBACK, token)
    record("the ngrok agent was downloaded and hash-checked", status == 200 and json.loads(body).get("ok") is True, body[:300])

    authtoken = os.environ.get("NGROK_AUTHTOKEN", "").strip()
    if authtoken:
        status, body = call("POST", BASE + "/admin/tunnel/token", LOOPBACK, token, {"token": authtoken})
        record("the authtoken was stored", status == 200 and json.loads(body).get("configured") is True, body[:200])

    status, body = call("GET", BASE + "/admin/tunnel", LOOPBACK, token)
    record("tunnel status is readable", status == 200, body[:200])
    if status != 200:
        return 1
    state = json.loads(body)
    record("tunnel starts off", state.get("running") is False, body[:200])
    record("the tunnel client was found", state.get("clientFound") is True, body[:200])
    record("a token is configured", state.get("tokenConfigured") is True, body[:200])

    status, body = call("POST", BASE + "/admin/tunnel/start", LOOPBACK, token)
    record("start returned 200", status == 200, body[:300])
    url = (json.loads(body).get("publicUrl") if status == 200 else None) or ""
    record("a public address was issued", url.startswith("https://"), url)
    configured = json.loads(call("GET", BASE + "/admin/tunnel", LOOPBACK, token)[1]).get("configuredHostname")
    if configured:
        record("the address is the account's fixed domain", configured in url, url)
    if not url:
        return 1

    # The address must answer from outside the machine, which is what the tunnel is for.
    reachable = False
    for attempt in range(12):
        status, body = call("GET", url + "/health", PUBLIC)
        if status == 200:
            reachable = True
            break
        time.sleep(5)
    record("the public address answers from the internet", reachable, status)

    status, body = call("GET", url + "/admin/status", PUBLIC, "any-token")
    record("the admin API is not reachable through the tunnel", status == 404, str(status) + " " + body[:120])

    status, body = call("POST", BASE + "/admin/tunnel/stop", LOOPBACK, token)
    stopped = status == 200 and json.loads(body).get("ok") is True
    record("the kill switch confirmed the stop", stopped, body[:300])

    status, body = call("GET", url + "/health", PUBLIC)
    record("the public address is gone afterwards", status != 200, str(status) + " " + body[:120])

    status, body = call("GET", BASE + "/admin/tunnel", LOOPBACK, token)
    record("status says the tunnel is down", status == 200 and json.loads(body).get("running") is False, body[:200])

    failed = [name for name, ok, _ in results if not ok]
    print("\n%d checks, %d failed" % (len(results), len(failed)))
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main())
