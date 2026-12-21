#!/usr/bin/env python3
"""Drive the WPF dashboard on a real Windows machine and bring back pictures.

Runs against a bridge host that is already up. It finds the dashboard window through the
bridge's own desktop engine, brings it to the front, screenshots it, walks the tabs, invokes
the buttons it can reach through UI Automation, and writes a JSON report plus the PNG paths.

Nothing here asserts that the dashboard is correct; it records what the machine actually showed.

Usage: python dashboard_probe.py <mcp-url> <output-dir>
"""
import json
import os
import ssl
import sys
import time
import urllib.error
import urllib.request
import uuid

URL = sys.argv[1] if len(sys.argv) > 1 else "https://127.0.0.1:8787/mcp"
OUT = sys.argv[2] if len(sys.argv) > 2 else "."
BASE = URL.rsplit("/mcp", 1)[0]
DATA_DIR = os.path.join(os.environ.get("LOCALAPPDATA", "/tmp"), "InstinctBridgeX")
TITLE = "Instinct Direct Bridge X"

LOOPBACK = any(host in URL for host in ("127.0.0.1", "localhost"))
CONTEXT = ssl._create_unverified_context() if URL.startswith("https") and LOOPBACK else None


def open_url(request, timeout):
    if CONTEXT is not None:
        return urllib.request.urlopen(request, timeout=timeout, context=CONTEXT)
    return urllib.request.urlopen(request, timeout=timeout)


def post(path, body, headers):
    request = urllib.request.Request(BASE + path, data=json.dumps(body).encode(), method="POST",
                                     headers={"Content-Type": "application/json", **headers})
    with open_url(request, 30) as response:
        return json.loads(response.read().decode())


def pair():
    with open(os.path.join(DATA_DIR, "dashboard.token")) as handle:
        admin_token = handle.read().strip()
    code = post("/admin/pairing", {}, {"X-Bridge-Admin-Token": admin_token})["code"]
    return post("/pair", {"code": code, "client_name": "dashboard probe"}, {})["access_token"]


def call(token, tool, arguments):
    body = json.dumps({"jsonrpc": "2.0", "id": str(uuid.uuid4()), "method": "tools/call",
                       "params": {"name": tool, "arguments": arguments}}).encode()
    request = urllib.request.Request(URL, data=body, method="POST",
                                     headers={"Content-Type": "application/json",
                                              "Accept": "application/json, text/event-stream",
                                              "Authorization": "Bearer " + token})
    with open_url(request, 90) as response:
        raw = response.read().decode("utf-8", "replace")
    payload = None
    for line in raw.splitlines():
        if line.startswith("data: "):
            payload = line[6:]
            break
    envelope = json.loads(payload if payload is not None else raw)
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


def find_window(token, attempts=40):
    for _ in range(attempts):
        ok, data = call(token, "desktop.list_windows", {})
        if ok:
            for window in (data.get("data") or {}).get("windows", []):
                if TITLE.lower() in str(window.get("title", "")).lower():
                    return window
        time.sleep(1)
    return None


def capture(token, handle, name, report, extra=None):
    arguments = {"include_base64": False}
    if handle is not None:
        arguments = {"handle": handle, "include_base64": False}
        tool = "desktop.screenshot_window"
    else:
        tool = "desktop.screenshot"
    ok, data = call(token, tool, arguments)
    entry = {"ok": ok, "tool": tool}
    if ok:
        entry.update((data.get("data") or {}))
        source = entry.get("path")
        if source and os.path.exists(source):
            target = os.path.join(OUT, name + ".png")
            with open(source, "rb") as reader, open(target, "wb") as writer:
                writer.write(reader.read())
            entry["copied_to"] = target
    else:
        entry["error"] = data
    if extra:
        entry.update(extra)
    report.append(entry)
    print(("PASS " if ok else "FAIL ") + name + " :: " + json.dumps(entry)[:200])
    return entry


def main():
    os.makedirs(OUT, exist_ok=True)
    token = pair()
    report = []

    window = find_window(token)
    if window is None:
        print("the dashboard window never appeared")
        json.dump({"window": None, "captures": report}, open(os.path.join(OUT, "dashboard-report.json"), "w"), indent=2)
        sys.exit(3)

    handle = window.get("handle")
    print("found window: " + json.dumps(window)[:300])
    call(token, "desktop.activate_window", {"handle": handle})
    time.sleep(2)
    capture(token, handle, "dashboard-00-initial", report, {"window": window})

    # Walk the tabs. Ctrl+Tab is handled by the WPF TabControl itself.
    seen = []
    for index in range(1, 13):
        ok, _ = call(token, "desktop.send_keys", {"chord": "ctrl+tab"})
        time.sleep(1.2)
        entry = capture(token, handle, "dashboard-%02d-tab" % index, report)
        seen.append(entry.get("sha256"))
        if len(seen) > 1 and seen[0] == seen[-1]:
            print("back on the first tab after %d tabs" % index)
            break

    # Pairing: the call that issues a code is a POST, and it is the one that broke on his machine.
    # Walk to the last tab, press its button, and read the result out of the window.
    pairing = {"attempted": False, "ok": False, "texts": []}
    def pairing_button():
        ok_find, found_now = call(token, "desktop.uia_find", {"window_handle": handle, "max": 300})
        if not ok_find:
            return None, []
        elements = (found_now.get("data") or {}).get("elements", [])
        found_buttons = [e for e in elements if str(e.get("controlType")) == "Button"]
        for position_now, button_now in enumerate(found_buttons):
            label_now = str(button_now.get("name", "")).lower()
            if "pair" in label_now or "code" in label_now:
                return position_now, found_buttons
        return None, found_buttons

    # Cycle forward through every tab until the button that issues a pairing code is on screen.
    position, buttons = pairing_button()
    for _ in range(8):
        if position is not None:
            break
        call(token, "desktop.send_keys", {"chord": "ctrl+tab"})
        time.sleep(1.2)
        position, buttons = pairing_button()
    if True:
        for position, button in enumerate(buttons):
            label = str(button.get("name", ""))
            if "pair" in label.lower() or "code" in label.lower():
                pairing["attempted"] = True
                call(token, "desktop.uia_action", {"window_handle": handle, "index": position, "action": "invoke"})
                time.sleep(3)
                ok2, after = call(token, "desktop.uia_find", {"window_handle": handle, "max": 300})
                if ok2:
                    texts = [str(e.get("name", "")) for e in (after.get("data") or {}).get("elements", [])]
                    pairing["texts"] = [t for t in texts if t.strip()][:40]
                    joined = " | ".join(texts)
                    pairing["ok"] = ("Could not issue a code" not in joined) and (
                        "expires" in joined.lower() or any(len(t) >= 6 and t.isupper() for t in texts))
                break
    report.append(pairing)
    print(("PASS " if pairing["ok"] else "FAIL ") + "pairing code issued from the dashboard :: " + json.dumps(pairing)[:300])

    # Invoke whatever buttons UI Automation can reach on the current tab.
    ok, found = call(token, "desktop.uia_find", {"window_handle": handle, "control_type": "Button"})
    buttons = []
    if ok:
        buttons = (found.get("data") or {}).get("elements") or []
    # Skip the title-bar buttons. Clicking Close would end the run, and minimising would leave
    # the next screenshot showing nothing useful.
    chrome = {"Minimize", "Maximize", "Close", "Restore"}
    buttons = [b for b in buttons if (b.get("automationId") or b.get("name")) not in chrome]
    print("buttons found: %d" % len(buttons))
    for position, button in enumerate(buttons[:6]):
        ok, result = call(token, "desktop.uia_action", {"window_handle": handle, "index": position, "action": "invoke"})
        print(("PASS " if ok else "FAIL ") + "invoke button %d :: %s" % (position, json.dumps(result)[:160]))
        time.sleep(1.5)
        capture(token, handle, "dashboard-button-%02d" % position, report,
                {"button": button, "invoked": ok})

    # ---- Internet Access: the one screen where a wrong state is dangerous ----
    # It must be reachable, it must name the provider and the fixed address, and it must show the two
    # states we care about: no token configured, and a token configured. Screenshots of both go back.
    def tab_texts():
        ok_texts, found_texts = call(token, "desktop.uia_find", {"window_handle": handle, "max": 400})
        if not ok_texts:
            return []
        return [str(e.get("name", "")) for e in (found_texts.get("data") or {}).get("elements", []) if str(e.get("name", "")).strip()]

    internet = {"reached": False, "provider": False, "address": False, "texts": [], "captures": []}
    for _ in range(14):
        texts_now = tab_texts()
        if any("AUTHTOKEN" in t.upper() for t in texts_now) or any("INTERNET ACCESS" in t.upper() for t in texts_now):
            internet["reached"] = True
            break
        call(token, "desktop.send_keys", {"chord": "ctrl+tab"})
        time.sleep(1.2)

    if internet["reached"]:
        # Not "handle": that name holds the window handle this whole script passes around.
        with open(os.path.join(DATA_DIR, "dashboard.token")) as token_file:
            admin_token = token_file.read().strip()

        def admin_post(path, body, attempt=0):
            request = urllib.request.Request(BASE + path, data=json.dumps(body).encode(), method="POST",
                                             headers={"Content-Type": "application/json", "X-Bridge-Admin-Token": admin_token})
            try:
                with open_url(request, 30) as response:
                    return json.loads(response.read().decode())
            except urllib.error.HTTPError as error:
                # The dashboard is polling the same admin API while this runs. A 429 here is the limit
                # doing its job, not a dashboard defect: back off once and try again.
                if error.code == 429 and attempt < 2:
                    time.sleep(5)
                    return admin_post(path, body, attempt + 1)
                raise

        # State 1: no token configured.
        admin_post("/admin/tunnel/token/clear", {})
        time.sleep(4)
        texts_off = tab_texts()
        internet["texts"] = texts_off[:60]
        entry = capture(token, handle, "internet-access-01-no-token", report)
        internet["captures"].append(entry.get("path"))

        # State 2: a token configured (a placeholder; nothing is started, so nothing leaves the machine).
        admin_post("/admin/tunnel/token", {"token": "probe-placeholder-token-0000000000"})
        time.sleep(4)
        texts_on = tab_texts()
        entry = capture(token, handle, "internet-access-02-token-configured", report)
        internet["captures"].append(entry.get("path"))

        joined = " | ".join(texts_on)
        internet["provider"] = "ngrok" in joined.lower()
        internet["address"] = "ngrok-free.dev" in joined.lower()
        admin_post("/admin/tunnel/token/clear", {})
        print(("PASS " if internet["provider"] and internet["address"] else "FAIL ")
              + "Internet Access tab shows the provider and the fixed address :: " + joined[:300])
    else:
        print("FAIL the Internet Access tab was never reached")

    json.dump({"window": window, "buttons": buttons, "captures": report, "pairing": pairing, "internet": internet},
              open(os.path.join(OUT, "dashboard-report.json"), "w"), indent=2)
    print("captures: %d, buttons invoked: %d" % (len(report), len(buttons)))
    if not pairing["ok"]:
        print("the pairing code was not issued from the dashboard")
        sys.exit(4)
    if not (internet["reached"] and internet["provider"] and internet["address"]):
        print("the Internet Access tab did not show what it must")
        sys.exit(5)


if __name__ == "__main__":
    main()
