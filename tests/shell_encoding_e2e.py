#!/usr/bin/env python3
"""Arabic and accented text must survive a round trip through shell.run.

The bug this locks down, found on the owner's machine: a command that printed Arabic came back as
question marks, because the child emitted the OEM code page while the bridge decoded UTF-8. Input was
fine; output was destroyed. ASCII would have looked perfect, so every check here uses Arabic and an
accented Latin string.

Run against a fresh host:  python3 shell_encoding_e2e.py <main-url> <dashboard-token-file>
Exit code 0 only when every check passed.
"""
import base64
import json
import sys
import urllib.error
import urllib.request

MAIN = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8802"
TOKEN_FILE = sys.argv[2] if len(sys.argv) > 2 else "/dev/null"
ARABIC = "مرحبا يا عبودي"
ACCENTED = "café naïve"
results = []


def record(name, ok, detail=""):
    results.append((name, ok, detail))
    print(("PASS " if ok else "FAIL ") + name + " :: " + str(detail)[:300])


_SESSION = {"id": None, "token": None}


def _ensure_session(token):
    """Initialize once and keep the Mcp-Session-Id: the endpoint is stateful since 0.6.0, and a tools/call
    without the id the server handed out at initialize is answered 400 by design."""
    if _SESSION["id"] and _SESSION["token"] == token:
        return _SESSION["id"]
    body = json.dumps({"jsonrpc": "2.0", "id": "init", "method": "initialize",
                       "params": {"protocolVersion": "2025-11-25", "capabilities": {},
                                  "clientInfo": {"name": "bridge-encoding-e2e", "version": "1"}}}).encode()
    request = urllib.request.Request(MAIN + "/mcp", data=body, method="POST",
                                     headers={"Authorization": "Bearer " + token,
                                              "Content-Type": "application/json",
                                              "Accept": "application/json, text/event-stream"})
    with urllib.request.urlopen(request, timeout=30) as response:
        session_id = response.headers.get("Mcp-Session-Id")
        response.read()
    _SESSION["id"] = session_id
    _SESSION["token"] = token
    return session_id


def call(tool, arguments, token):
    body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                       "params": {"name": tool, "arguments": arguments}}).encode()
    headers = {"Authorization": "Bearer " + token,
               "Content-Type": "application/json",
               "Accept": "application/json, text/event-stream"}
    session_id = _ensure_session(token)
    if session_id:
        headers["Mcp-Session-Id"] = session_id
    request = urllib.request.Request(MAIN + "/mcp", data=body, method="POST", headers=headers)
    with urllib.request.urlopen(request, timeout=60) as response:
        raw = response.read().decode()
    # Streamable HTTP answers as SSE; the last data line is the JSON-RPC result. A refusal is answered as
    # plain JSON, so a probe that reads only SSE lines cannot tell "refused" from "broke".
    payload = None
    for line in raw.splitlines():
        if line.startswith("data:"):
            payload = line[5:].strip()
    if payload is None:
        payload = raw
    envelope = json.loads(payload)
    text = envelope["result"]["content"][0]["text"]
    return json.loads(text)


def approve(confirmation_id):
    """Answer the confirmation gate the way the owner does: on the machine, with the admin token."""
    with open(TOKEN_FILE, encoding="utf-8") as handle:
        admin = handle.read().strip()
    request = urllib.request.Request(MAIN + "/admin/confirmations/" + confirmation_id,
                                     data=json.dumps({"decision": "approve"}).encode(), method="POST",
                                     headers={"X-Bridge-Admin-Token": admin, "Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.loads(response.read().decode())


def call_confirmed(tool, arguments, token):
    """A file write asks the owner first: the refusal names the request, the retry runs the call."""
    data = call(tool, arguments, token)
    if isinstance(data, dict) and data.get("ok") is False:
        detail = str(((data.get("error") or {}).get("detail")) or "")
        marker = "owner confirmation required: "
        if marker in detail:
            approve(detail.split(marker, 1)[1].split()[0].strip())
            data = call(tool, arguments, token)
    return data


def main():
    try:
        with open(TOKEN_FILE, encoding="utf-8") as handle:
            admin = handle.read().strip()
    except OSError:
        admin = ""
    if not admin:
        print("FAIL no dashboard token")
        return 1

    # Pair, because the MCP endpoint needs a bearer token.
    request = urllib.request.Request(MAIN + "/admin/pairing", data=b"{}", method="POST",
                                     headers={"X-Bridge-Admin-Token": admin, "Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=15) as response:
        code = json.loads(response.read().decode())["code"]
    request = urllib.request.Request(MAIN + "/pair",
                                     data=json.dumps({"code": code, "client_name": "encoding probe"}).encode(),
                                     method="POST", headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=15) as response:
        token = json.loads(response.read().decode())["access_token"]

    # 1. A command that prints Arabic must return the same Arabic.
    result = call("shell.run", {"command": "printf '%s\\n' '" + ARABIC + "'", "shell": "bash"}, token)
    stdout = result.get("data", {}).get("stdout", "")
    record("arabic survives shell.run", ARABIC in stdout, repr(stdout))

    # 2. And an accented Latin string, which used to come back as U+FFFD.
    result = call("shell.run", {"command": "printf '%s\\n' '" + ACCENTED + "'", "shell": "bash"}, token)
    stdout = result.get("data", {}).get("stdout", "")
    record("accented latin survives shell.run", ACCENTED in stdout, repr(stdout))

    # 3. The locale the child actually ran under is UTF-8, not the machine's default.
    result = call("shell.run", {"command": "printf '%s' \"$LC_ALL\"", "shell": "bash"}, token)
    record("the child runs under a UTF-8 locale",
           result.get("data", {}).get("stdout", "") == "C.UTF-8",
           repr(result.get("data", {}).get("stdout")))

    # 4. The round trip the owner described: write Arabic with the bridge, read it back, then print the
    #    file through a shell and compare the bytes end to end.
    path = "/tmp/bridge-encoding-probe.txt"
    content = ARABIC + " / " + ACCENTED
    written = call_confirmed("filesystem.write_text", {"path": path, "content": content}, token)
    record("filesystem.write_text accepts arabic", written.get("ok") is True, str(written)[:160])

    read_back = call("filesystem.read_text", {"path": path}, token)
    record("filesystem.read_text returns the same text",
           read_back.get("data", {}).get("content") == content,
           repr(read_back.get("data", {}).get("content"))[:160])

    printed = call("shell.run", {"command": "cat " + path, "shell": "bash"}, token)
    record("printing the file through shell.run keeps every character",
           ARABIC in printed.get("data", {}).get("stdout", "") and ACCENTED in printed.get("data", {}).get("stdout", ""),
           repr(printed.get("data", {}).get("stdout"))[:200])

    # 5. The same content must survive base64, which is what a binary-safe read uses.
    encoded = call("filesystem.read_base64", {"path": path}, token)
    decoded = base64.b64decode(encoded.get("data", {}).get("content_base64", "")).decode("utf-8")
    record("the bytes on disk are utf-8 of the same text", decoded == content, repr(decoded)[:160])

    failed = [name for name, ok, _ in results if not ok]
    print("\n%d checks, %d failed" % (len(results), len(failed)))
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main())
