#!/usr/bin/env python3
"""The plain HTTP tool path, and the one thing it must not do differently.

An agent that cannot speak MCP pairs with POST /pair exactly like any other client, then calls one tool
with POST /tools/call. The endpoint is a proxy in front of /mcp, so the promise it has to keep is parity:

1. A paired token can call a tool and gets the tool's answer.
2. No token is refused - the route is not a way around the bearer check.
3. A tool refused over /mcp is refused over /tools/call, with the same reason text.
4. An unknown tool is refused the same way over both paths.

Property 3 is the point of the whole design. If it ever fails, there are two boundaries and one of them
is wrong.

Usage: python3 http_tools_e2e.py http://127.0.0.1:8864/mcp <data dir>
"""
import json
import sys
import urllib.error
import urllib.request

URL = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8864/mcp"
DATA_DIR = sys.argv[2] if len(sys.argv) > 2 else None
PROTOCOL = "2025-11-25"

results = []


def record(name, ok, detail=""):
    results.append((name, bool(ok), detail))
    print(("PASS " if ok else "FAIL ") + name + " :: " + str(detail)[:300])


def base_url():
    return URL.rsplit("/mcp", 1)[0]


def pair_with_bridge():
    with open(DATA_DIR + "/dashboard.token") as handle:
        admin_token = handle.read().strip()
    request = urllib.request.Request(base_url() + "/admin/pairing", method="POST",
                                     headers={"X-Bridge-Admin-Token": admin_token})
    with urllib.request.urlopen(request) as response:
        code = json.loads(response.read().decode())["code"]
    body = json.dumps({"code": code, "client_name": "http-tools-probe"}).encode()
    request = urllib.request.Request(base_url() + "/pair", data=body, method="POST",
                                     headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(request) as response:
        return json.loads(response.read().decode())["access_token"]


def post(token, payload, session_id=None):
    headers = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}
    if token:
        headers["Authorization"] = "Bearer " + token
    if session_id:
        headers["Mcp-Session-Id"] = session_id
    request = urllib.request.Request(URL, data=json.dumps(payload).encode(), method="POST", headers=headers)
    try:
        with urllib.request.urlopen(request) as response:
            return response.status, response.headers.get("Mcp-Session-Id"), response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, None, error.read().decode()


def call_tool(token, session_id, tool, arguments):
    return post(token, {"jsonrpc": "2.0", "id": "call", "method": "tools/call",
                        "params": {"name": tool, "arguments": arguments}}, session_id)


def initialize(token):
    status, session_id, raw = post(token, {
        "jsonrpc": "2.0", "id": "init", "method": "initialize",
        "params": {"protocolVersion": PROTOCOL, "capabilities": {},
                   "clientInfo": {"name": "http-tools-probe", "version": "1"}}})
    return status, session_id, raw


def http_call(token, tool, arguments=None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    body = json.dumps({"tool": tool, "arguments": arguments or {}}).encode()
    request = urllib.request.Request(base_url() + "/tools/call", data=body, method="POST", headers=headers)
    try:
        with urllib.request.urlopen(request) as response:
            return response.status, json.loads(response.read().decode())
    except urllib.error.HTTPError as error:
        try:
            return error.code, json.loads(error.read().decode())
        except Exception:
            return error.code, {}


def mcp_reason(token, session_id, tool):
    status, _, raw = call_tool(token, session_id, tool, {})
    payload = raw
    if "data:" in raw:
        payload = "\n".join(line[5:].strip() for line in raw.splitlines() if line.startswith("data:"))
    try:
        node = json.loads(payload)
        result = node.get("result") or {}
        content = result.get("content") or []
        text = " ".join(part.get("text", "") for part in content if isinstance(part, dict))
        return (result.get("isError") or node.get("error") is not None), (text or json.dumps(result))[:400]
    except Exception:
        return False, raw[:400]


def main():
    token = pair_with_bridge()
    record("a non-MCP client can pair and hold a token", bool(token))

    status, body = http_call(token, "bridge.ping")
    record("a paired token calls a tool over plain HTTP", status == 200 and body.get("ok") is True,
           json.dumps(body)[:200])

    status, body = http_call(None, "bridge.ping")
    record("the plain HTTP path refuses a call with no token", status == 401, json.dumps(body)[:200])

    _, session_id, _ = initialize(token)

    for tool in ("shell.execute_elevated", "no.such_tool"):
        over_mcp, mcp_text = mcp_reason(token, session_id, tool)
        status, body = http_call(token, tool)
        reason = str(body.get("reason", ""))
        # The HTTP answer is the MCP answer lifted one level: ok false, the same code, the same words. The
        # check is that the reason survives, not that the envelope is byte-identical - a proxy that rewrote
        # the reason would be worse than one that passed it through.
        same = over_mcp and status == 200 and body.get("ok") is False and reason != "" and (
            reason in mcp_text or reason[:40] in mcp_text)
        record("refusal parity for " + tool, same,
               {"mcp_is_error": over_mcp, "http_ok": body.get("ok"), "reason": reason[:80],
                "mcp_text": mcp_text[:140]})

    failed = [name for name, ok, _ in results if not ok]
    print("\n%d checks, %d failed" % (len(results), len(failed)))
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
