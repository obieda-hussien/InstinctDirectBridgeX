#!/usr/bin/env python3
"""The cost of a stateful transport, pinned down.

Since 0.6.0 the MCP endpoint keeps a session per client so a task that finishes after its own request
ended can be pushed back to the client that started it. That is what makes `tasks.start_async` worth
having, and it is also the change most likely to break the case nobody tests: an agent that has never
seen this bridge, connecting cold with no session of its own.

Four properties, in the order a cold client meets them:

1. `initialize` with no session header is answered, and the server hands out an `Mcp-Session-Id`.
2. A tool call carrying that id works - the cold path an agent follows after reading /install.md.
3. A tool call *without* the id is refused with 400. That is deliberate, and it is asserted rather than
   discovered: the MCP spec requires clients to echo the header, and a silent success here would hide a
   client that will break the moment the server needs the session.
4. An abandoned session - initialized and then dropped - does not block the next client.

Usage: python3 mcp_session_e2e.py http://127.0.0.1:8864/mcp <data dir>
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


def pair_with_bridge():
    with open(DATA_DIR + "/dashboard.token") as handle:
        admin_token = handle.read().strip()
    base = URL.rsplit("/mcp", 1)[0]
    request = urllib.request.Request(base + "/admin/pairing", method="POST",
                                     headers={"X-Bridge-Admin-Token": admin_token})
    with urllib.request.urlopen(request, timeout=10) as response:
        code = json.loads(response.read().decode())["code"]
    body = json.dumps({"code": code, "client_name": "session e2e"}).encode()
    request = urllib.request.Request(base + "/pair", data=body, method="POST",
                                     headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=10) as response:
        return json.loads(response.read().decode())["access_token"]


def post(token, payload, session_id=None):
    headers = {"Authorization": "Bearer " + token,
               "Content-Type": "application/json",
               "Accept": "application/json, text/event-stream"}
    if session_id:
        headers["Mcp-Session-Id"] = session_id
    request = urllib.request.Request(URL, data=json.dumps(payload).encode(), method="POST", headers=headers)
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, response.headers.get("Mcp-Session-Id"), response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.headers.get("Mcp-Session-Id"), error.read().decode()


def initialize(token):
    status, session_id, raw = post(token, {
        "jsonrpc": "2.0", "id": "init", "method": "initialize",
        "params": {"protocolVersion": PROTOCOL, "capabilities": {},
                   "clientInfo": {"name": "cold-client", "version": "1"}},
    })
    return status, session_id, raw


def call_tool(token, session_id, tool, arguments):
    return post(token, {"jsonrpc": "2.0", "id": "call", "method": "tools/call",
                        "params": {"name": tool, "arguments": arguments}}, session_id)


def main():
    token = pair_with_bridge()
    record("pairing issues a bearer token", bool(token), "token acquired" if token else "no token")

    # 1. Cold: no session header at all, exactly what an agent has before it has ever connected.
    status, session_id, raw = initialize(token)
    record("a cold initialize is answered and the server issues a session id",
           status == 200 and bool(session_id), {"status": status, "session": bool(session_id)})

    # 2. The cold path continues: the tool call carries the id the server just issued.
    status, _, raw = call_tool(token, session_id, "bridge.ping", {})
    record("the cold client can call a tool with the id it was given", status == 200 and "pong" in raw,
           {"status": status, "saw_pong": "pong" in raw})

    # 3. Without the id, the request is refused. Asserted so the requirement cannot change silently.
    status, _, raw = call_tool(token, None, "bridge.ping", {})
    record("a tool call with no session id is refused with 400", status == 400,
           {"status": status, "body": raw[:120]})

    # 4. An abandoned session must not block anyone else.
    abandoned_status, abandoned_id, _ = initialize(token)
    status, fresh_id, raw = initialize(token)
    record("an abandoned session does not block the next client",
           abandoned_status == 200 and status == 200 and fresh_id and fresh_id != abandoned_id,
           {"abandoned": bool(abandoned_id), "fresh": bool(fresh_id), "distinct": fresh_id != abandoned_id})
    status, _, raw = call_tool(token, fresh_id, "bridge.ping", {})
    record("the fresh session works while the abandoned one sits unused", status == 200 and "pong" in raw,
           {"status": status})

    passed = sum(1 for _, ok, _ in results if ok)
    print("\nSUMMARY %d/%d passed" % (passed, len(results)))
    if passed != len(results):
        print("FAILURES:")
        for name, ok, detail in results:
            if not ok:
                print(" -", name, detail)
    return 0 if passed == len(results) else 1


sys.exit(main())
