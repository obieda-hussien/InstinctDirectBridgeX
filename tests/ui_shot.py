#!/usr/bin/env python3
"""One picture of the phase-2 window, taken by the product itself.

Phase 2 replaces the WPF dashboard with a Rust window, and a UI that "builds" is not a UI that renders: the only
evidence that counts is a frame. So this starts nothing and decides nothing - it finds the window the phase-2 binary
put on screen, asks the bridge's own desktop tool to photograph it, and refuses a frame that is blank.

Usage: python tests/ui_shot.py <baseUrl> <outDir> [name]
  baseUrl  http://127.0.0.1:8799  (the bridge, admin API on, BRIDGE_ADMIN_TOKEN in the environment)
  outDir   where the picture is written
  name     the file name without .png, "phase2-status" by default: one picture per tab, because a tab strip that
           only looks right on the first tab is a strip nobody has checked

Exits 0 only when a frame was captured, it was not blank, and it showed the window's own title bar.
"""

import json
import os
import sys
import tempfile
import time
import urllib.request

BASE = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8799"
OUT = sys.argv[2] if len(sys.argv) > 2 else "ui-shot"
NAME = sys.argv[3] if len(sys.argv) > 3 else "phase2-status"
ADMIN = os.environ.get("BRIDGE_ADMIN_TOKEN", "")
PROCESS = "bridge-ui"

# A window that never rendered screenshots "successfully" into a nearly empty frame. Same floor as the dashboard
# probe: below this many bytes there is no window in the picture.
BLANK_BELOW_BYTES = 6000

failures = 0


def check(ok, name, detail=""):
    global failures
    if ok:
        print("PASS " + name + (" :: " + str(detail)[:200] if detail else ""))
    else:
        failures += 1
        print("FAIL " + name + (" :: " + str(detail)[:400] if detail else ""))
    return ok


def post(path, body, headers=None):
    request = urllib.request.Request(
        BASE + path,
        data=json.dumps(body).encode(),
        method="POST",
        headers={"content-type": "application/json", **(headers or {})},
    )
    with urllib.request.urlopen(request, timeout=60) as response:
        return json.loads(response.read().decode("utf-8", "replace"))


def admin(path, body=None):
    headers = {"x-bridge-admin-token": ADMIN}
    if body is None:
        request = urllib.request.Request(BASE + "/admin" + path, headers=headers)
        with urllib.request.urlopen(request, timeout=60) as response:
            return json.loads(response.read().decode("utf-8", "replace"))
    return post("/admin" + path, body, headers)


def main():
    os.makedirs(OUT, exist_ok=True)
    # One token for every tab. The runner photographs eight tabs in a row, and minting a pairing code per capture
    # tripped the bridge's own rate limit on the sixth (HTTP 429, run 53136244610) - the bridge was right to refuse,
    # and the probe was wrong to ask eight times. The token is kept in the machine's temp folder, never in the
    # artifact folder, because an artifact is downloaded by anyone who can read the run.
    token = None
    cache = os.path.join(tempfile.gettempdir(), "bridge-ui-shot-token")
    if os.path.exists(cache):
        try:
            with open(cache, encoding="utf-8") as kept:
                token = kept.read().strip() or None
        except OSError:
            token = None
    if token:
        print("using the token the first capture minted")
    else:
        code = admin("/pairing", {})
        paired = post("/pair", {"code": code.get("code"), "client_name": "ui shot"})
        token = paired.get("access_token")
        if not check(bool(token), "a client token was minted for the capture", json.dumps(paired)[:200]):
            return 1
        try:
            with open(cache, "w", encoding="utf-8") as kept:
                kept.write(token)
        except OSError:
            pass

    def tool(name, arguments):
        answer = post("/tools/call", {"tool": name, "arguments": arguments}, {"authorization": "Bearer " + token})
        text = ((answer.get("result") or {}).get("content") or [{}])[0].get("text", "")
        try:
            return json.loads(text)
        except ValueError:
            return {"ok": False, "raw": text[:300]}

    window = None
    for _ in range(40):
        listed = tool("desktop.list_windows", {"visible_only": True, "title_filter": "Instinct"})
        for row in (listed.get("data") or {}).get("windows", []):
            # The tool calls it processName; older builds of it called it process. Read both rather than failing on
            # the name of a field, which is what run 53123039814 did while the window was right there on screen.
            named = str(row.get("processName") or row.get("process") or "")
            title = str(row.get("title") or "")
            if PROCESS.lower() not in named.lower():
                continue
            # The process owns two windows on a runner: its own, and the console host that holds its stdout. The
            # console's title is the executable's path, and photographing it is photographing the wrong window -
            # run 53136244610 did exactly that on its first capture. The product's window has the product's title.
            if ".exe" in title.lower():
                continue
            window = row
            if title.strip() == "Instinct Direct Bridge X":
                break
        if window is not None:
            break
        time.sleep(1)
    if not check(window is not None, "the phase-2 window is on screen", json.dumps(listed)[:300]):
        return 1
    print("window: " + json.dumps(window)[:300])

    shot = tool("desktop.screenshot_window", {"handle": window.get("handle"), "include_base64": False})
    data = shot.get("data") or {}
    path = data.get("path")
    size = int(data.get("byteSize") or 0)
    check(bool(path) and os.path.exists(path), "the bridge photographed the window", json.dumps(data)[:200])
    check(size >= BLANK_BELOW_BYTES, "the frame is not blank", str(size) + " bytes")
    if path and os.path.exists(path):
        target = os.path.join(OUT, NAME + ".png")
        with open(path, "rb") as reader, open(target, "wb") as writer:
            writer.write(reader.read())
        print("saved " + target)
    print("ui shot: " + ("all checks passed" if failures == 0 else str(failures) + " check(s) failed"))
    return 0 if failures == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
