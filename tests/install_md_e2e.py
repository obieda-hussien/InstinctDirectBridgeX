#!/usr/bin/env python3
"""End-to-end check for the one-prompt install document.

Proves, against a running host, that GET /install.md is served on the tunnel origin with the right
origin baked in and no secret in it, and that a client which has only read that document can follow it
to a working tool call.

Run: python3 install_md_e2e.py <main-base> <origin-base> <data-dir> [expected-origin]

  main-base    loopback listener, e.g. http://127.0.0.1:8799
  origin-base  tunnel-origin listener, e.g. http://127.0.0.1:8800
  data-dir     the host's data directory, to read dashboard.token and mint a pairing code
  expected-origin  what the document must state as the origin, e.g. https://bridge.example.test
"""
import json
import os
import sys
import urllib.error
import urllib.request

MAIN = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8799"
ORIGIN = sys.argv[2] if len(sys.argv) > 2 else "http://127.0.0.1:8800"
DATA_DIR = sys.argv[3] if len(sys.argv) > 3 else ""
EXPECTED_ORIGIN = sys.argv[4] if len(sys.argv) > 4 else None

results = []


def record(name, ok, detail=""):
    results.append((name, ok, detail))
    print(("PASS " if ok else "FAIL ") + name + " :: " + str(detail)[:300])


def request(method, url, data=None, headers=None):
    body = json.dumps(data).encode() if data is not None else None
    hdrs = dict(headers or {})
    if data is not None:
        hdrs.setdefault("Content-Type", "application/json")
    req = urllib.request.Request(url, data=body, headers=hdrs, method=method)
    try:
        with urllib.request.urlopen(req, timeout=15) as response:
            return response.status, dict(response.headers), response.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as error:
        return error.code, dict(error.headers), error.read().decode("utf-8", "replace")


def sse_json(text):
    """Streamable HTTP answers with event frames; the JSON is the data: line."""
    for line in text.splitlines():
        if line.startswith("data:"):
            return json.loads(line[5:].strip())
    return json.loads(text)


def main():
    # 1. The document itself, on the public origin.
    status, headers, doc = request("GET", ORIGIN + "/install.md")
    record("install.md served on the tunnel origin", status == 200, "status " + str(status))
    record("install.md content type is markdown",
           "text/markdown" in (headers.get("Content-Type") or ""), headers.get("Content-Type"))
    record("install.md is not cached", (headers.get("Cache-Control") or "") == "no-store",
           headers.get("Cache-Control"))
    record("install.md has real content", len(doc) > 2000, str(len(doc)) + " bytes")

    # 2. It states the origin it was fetched from, and every command uses it.
    if EXPECTED_ORIGIN:
        record("install.md states the expected origin", EXPECTED_ORIGIN in doc, EXPECTED_ORIGIN)
        record("install.md uses that origin in the endpoint lines",
               EXPECTED_ORIGIN + "/mcp" in doc and EXPECTED_ORIGIN + "/pair" in doc, "")
    record("install.md covers the flow an agent needs",
           all(token in doc for token in ("/pair", "/oauth/token", "/mcp", "ngrok-skip-browser-warning",
                                          "claude mcp add", "codex mcp add", "gemini mcp add", "cline mcp add")),
           "")

    # 3. No secret and no reconnaissance in it.
    admin_token = ""
    token_path = os.path.join(DATA_DIR, "dashboard.token") if DATA_DIR else ""
    if token_path and os.path.exists(token_path):
        admin_token = open(token_path).read().strip()
    record("install.md carries no dashboard token", not admin_token or admin_token not in doc, "")
    record("install.md carries no bearer value", "Bearer <access_token>" in doc and "Bearer ey" not in doc, "")

    # 4. Same document on loopback, and the admin API still refused on the origin.
    status_main, _, _ = request("GET", MAIN + "/install.md")
    record("install.md served on loopback too", status_main == 200, "status " + str(status_main))
    status_admin, _, _ = request("GET", ORIGIN + "/admin/status")
    record("admin API still 404 on the tunnel origin", status_admin == 404, "status " + str(status_admin))

    # 5. Follow the document the way an agent would: pair, initialize, list tools.
    if not token_path:
        record("pairing skipped (no data dir given)", False, "cannot mint a code")
        return finish()

    status, _, body = request("POST", MAIN + "/admin/pairing", headers={"X-Bridge-Admin-Token": admin_token})
    if status != 200:
        record("dashboard can mint a pairing code", False, "status " + str(status))
        return finish()
    code = json.loads(body)["code"]
    record("dashboard can mint a pairing code", len(code) == 18, "code length " + str(len(code)))

    status, _, body = request("POST", ORIGIN + "/pair", data={"code": code, "client_name": "install-md e2e"})
    tokens = json.loads(body) if body.strip().startswith("{") else {}
    record("pairing on the public origin issues tokens",
           status == 200 and "access_token" in tokens and "client_id" in tokens,
           "status " + str(status) + " fields " + ",".join(sorted(tokens.keys())))
    access = tokens.get("access_token", "")

    auth = {"Authorization": "Bearer " + access, "Accept": "application/json, text/event-stream"}
    status, headers, body = request("POST", ORIGIN + "/mcp", data={
        "jsonrpc": "2.0", "id": 1, "method": "initialize",
        "params": {"protocolVersion": "2025-06-18", "capabilities": {},
                   "clientInfo": {"name": "install-md", "version": "1"}}}, headers=auth)
    initialized = sse_json(body) if status == 200 else {}
    record("initialize answers with a protocol version",
           status == 200 and "result" in initialized and "protocolVersion" in initialized["result"],
           "status " + str(status))

    session = headers.get("Mcp-Session-Id") or headers.get("mcp-session-id") or ""
    call_headers = dict(auth)
    if session:
        call_headers["Mcp-Session-Id"] = session
    request("POST", ORIGIN + "/mcp", data={"jsonrpc": "2.0", "method": "notifications/initialized"},
            headers=call_headers)
    status, _, body = request("POST", ORIGIN + "/mcp",
                              data={"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}},
                              headers=call_headers)
    listed = sse_json(body) if status == 200 else {}
    tools = listed.get("result", {}).get("tools", [])
    record("tools/list returns tools over the paired token", status == 200 and len(tools) > 0,
           "status " + str(status) + ", " + str(len(tools)) + " tools")

    status, _, _ = request("POST", ORIGIN + "/mcp", data={"jsonrpc": "2.0", "id": 3, "method": "tools/list"})
    record("no token is refused", status == 401, "status " + str(status))

    return finish()


def finish():
    failed = [name for name, ok, _ in results if not ok]
    print("")
    print(str(len(results) - len(failed)) + "/" + str(len(results)) + " passed")
    if failed:
        print("failed: " + ", ".join(failed))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
