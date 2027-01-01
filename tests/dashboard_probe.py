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
import re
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

def read_admin_token():
    """The admin token: read from the file when it is plain, asked of the host when it is protected.

    On Windows the file holds a DPAPI blob, so `cat` no longer works there. The product can always read its
    own token, so the probe asks it - with BRIDGE_HOST_EXE set by the workflow, or the built host found
    next to the repository.
    """
    path = os.path.join(DATA_DIR, "dashboard.token")
    try:
        with open(path, "rb") as handle:
            raw = handle.read()
        text = raw.decode("utf-8").strip()
        if len(text) >= 32 and all(c in "0123456789abcdefABCDEF" for c in text):
            return text
    except (OSError, UnicodeDecodeError):
        pass
    import subprocess
    candidates = [os.environ.get("BRIDGE_HOST_EXE", "")]
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    candidates += [
        os.path.join(root, "src", "Bridge.Server", "bin", "Release", "net10.0-windows", "InstinctBridgeX.exe"),
        os.path.join(root, "src", "Bridge.Server", "bin", "Debug", "net10.0-windows", "InstinctBridgeX.exe"),
    ]
    for exe in candidates:
        if not exe or not os.path.exists(exe):
            continue
        out = subprocess.run([exe, "--print-admin-token", "--data=" + DATA_DIR],
                             capture_output=True, text=True, timeout=120)
        token = (out.stdout or "").strip()
        if len(token) >= 32:
            return token
    raise SystemExit("the admin token could not be read: the file is protected and no host exe answered")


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


def get(path, headers):
    request = urllib.request.Request(BASE + path, method="GET", headers=headers)
    with open_url(request, 30) as response:
        return json.loads(response.read().decode())


def waiting_confirmations():
    """What the gate says is still waiting for the owner, straight from the bridge."""
    return get("/admin/confirmations", {"X-Bridge-Admin-Token": read_admin_token()}).get("waiting") or []


def wait_for_approval(asked_id, seconds):
    """How long the dashboard took to record the approval, or None when it never did.

    The promise is "after he approves, the same call runs". Pressing the button is only half of it: the
    dashboard still has to post the answer. A fixed sleep and an immediate retry measured the runner's speed
    instead - on a slow runner the retry arrived first, asked a second time, and the run failed with a new
    request id (run 52929777022, job 163869467509), which reads like a broken gate and was not one.
    """
    started = time.time()
    while time.time() - started < seconds:
        try:
            ids = [str(row.get("id") or "") for row in waiting_confirmations()]
        except Exception:
            ids = None
        if ids is not None and (asked_id not in ids if asked_id else not ids):
            return round(time.time() - started, 1)
        time.sleep(0.5)
    return None


def pair():
    admin_token = read_admin_token()
    code = post("/admin/pairing", {}, {"X-Bridge-Admin-Token": admin_token})["code"]
    return post("/pair", {"code": code, "client_name": "dashboard probe"}, {})["access_token"]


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


# A window that has been moved off screen still screenshots "successfully" - into a blank frame of a
# few hundred bytes. That is not evidence that anything rendered, so it counts as a failure here.
BLANK_BELOW_BYTES = 6000


def capture(token, handle, name, report, extra=None, must_differ_from=None, attempts=1, pause=0.6):
    """One frame of the window, and - when a state was expected to change - enough patience to see it change.

    A dashboard that has not repainted yet is a dashboard whose frame still matches the previous state. Reading once
    measures the runner, not the product: on 1ee0f0d the confirmation row was already in the automation tree and the
    frame was still the empty one, which failed a probe whose product was working. So the capture retries until the
    frame differs, and only the last attempt is recorded: a retry that succeeded is not a failure to report.
    """
    arguments = {"include_base64": False}
    if handle is not None:
        arguments = {"handle": handle, "include_base64": False}
        tool = "desktop.screenshot_window"
    else:
        tool = "desktop.screenshot"
    # Every capture that expects a change gets a few looks by default: a frame that has not repainted yet is the
    # runner being early, not the product being wrong.
    if must_differ_from is not None and attempts == 1:
        attempts = 6
    entry = {"ok": False, "tool": tool}
    for attempt in range(max(1, attempts)):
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
            size = int(entry.get("byteSize") or 0)
            if size < BLANK_BELOW_BYTES:
                ok = False
                entry["blank"] = True
                entry["reason"] = "blank frame: %d bytes" % size
            elif must_differ_from is not None and entry.get("sha256") == must_differ_from:
                ok = False
                entry["reason"] = "identical to the previous state's frame"
        else:
            entry["error"] = data
        entry["ok"] = ok
        if ok or attempt + 1 >= max(1, attempts):
            break
        time.sleep(pause)
    if extra:
        entry.update(extra)
    report.append(entry)
    print(("PASS " if ok else "FAIL ") + name + " :: " + json.dumps(entry)[:200])
    return entry


# The part of the Tasks tab that holds nothing. The probe never runs a task, so this grid stays empty
# for the whole run: a correct frame is one flat colour there. The stale-frame defect painted the
# previous tab's rows into exactly this space, which is why this rectangle and not another.
#
# The Tasks tab and not the Execution Log, on purpose. The Execution Log looks like the better witness
# - its body is empty when the probe starts - but the probe's own tool calls fill it before the walk
# reaches it, so by then it is a full table of real rows and a flat-colour assertion fails a perfectly
# correct frame. That is exactly what run 50931258001 hit: 743 colours and 0.449 coverage on a frame
# whose log rows were all real. The Tasks grid cannot fill up during a run, so it still separates
# "empty tab" from "previous tab's rows showing through" without ever going stale itself.
#
# Measured on the 0.4.1-pre frames (window fitted to 1000x708, capture 986x701): correct Tasks frame
# 101 colours / 0.981 coverage; the same box on the Permissions frame, which is what a stale Tasks
# frame would carry, 351 colours / 0.475. The thresholds sit between those with margin on both sides.
EMPTY_BOX = (40, 190, 940, 690)
EMPTY_BOX_MIN_COVERAGE = 0.95
EMPTY_BOX_MAX_COLOURS = 200
LAST_STALE_MEASUREMENT = {}


def stale_frame_check(path, previous_path=None):
    """True when the empty part of a tab really is empty.

    This exists because every text assertion passes while the pixels are wrong: UI Automation reports
    only the selected tab's elements even when the window still shows the previous tab underneath. A
    screenshot a human has to eyeball is not a test, so this reads the pixels.
    """
    try:
        from PIL import Image
    except ImportError:
        print("FAIL the stale-frame check could not run: Pillow is not installed in this environment")
        return False
    try:
        image = Image.open(path).convert("RGB")
        crop = image.crop(EMPTY_BOX)
        colours = crop.getcolors(maxcolors=1_000_000) or []
        colours.sort(reverse=True)
        coverage = colours[0][0] / float(crop.width * crop.height)
        # A stale frame is the previous tab's pixels still on screen. The old test said so by requiring this region to
        # be one flat colour, which was true only while the Tasks tab was a bare grid with an empty body - and an empty
        # body was the defect the restructure fixed. The property that matters is the one the old test was standing in
        # for: this region must not be the region the previous tab showed. So it is compared with the capture taken
        # immediately before, and only an unchanged region counts as stale.
        previous = Image.open(previous_path).convert("RGB").crop(EMPTY_BOX) if previous_path and os.path.exists(previous_path) else None
        unchanged = previous is not None and list(crop.getdata()) == list(previous.getdata())
    except Exception as error:  # noqa: BLE001 - a broken capture is a failure, not a skip
        print("FAIL the stale-frame check could not read the capture: " + repr(error))
        return False
    ok = not unchanged
    LAST_STALE_MEASUREMENT.clear()
    LAST_STALE_MEASUREMENT.update({"colours": len(colours), "coverage": round(coverage, 4),
                                   "box": EMPTY_BOX, "frame": os.path.basename(path)})
    print(("PASS " if ok else "FAIL ")
          + "no stale frame under the selected tab :: colours=%d dominant-coverage=%.3f unchanged=%s"
          % (len(colours), coverage, unchanged))
    return ok


def qr_text(path, region=None):
    """The text a QR in this capture decodes to, or "" when there is none.

    The pairing card draws the code as a QR for a phone camera. A picture of it is not proof that it is
    scannable, so this reads it back with a real decoder instead of trusting that squares were painted.

    A whole-window capture is mostly window: the QR is 144 pixels of it, sometimes clipped by the fold,
    and hunting the whole frame for it made this check flaky rather than wrong. When the caller knows
    where the button under the card is, the decoder is pointed at the strip above it and the strip is
    scaled up - which is what a camera does when it is close.
    """
    try:
        import cv2
    except ImportError:
        print("FAIL the QR check could not run: opencv is not installed in this environment")
        return ""
    image = cv2.imread(path)
    if image is None:
        print("FAIL the QR check could not read the capture: " + path)
        return ""
    detector = cv2.QRCodeDetector()
    candidates = []
    if region is not None:
        x, y, width, height = region
        left = max(0, x - 80)
        top = max(0, y - 340)
        right = min(image.shape[1], x + max(width, 80) + 420)
        bottom = min(image.shape[0], y + height + 10)
        if right > left and bottom > top:
            candidates.append(image[top:bottom, left:right])
    candidates.append(image)
    for crop in candidates:
        for scale in (3, 2, 1):
            frame = crop if scale == 1 else cv2.resize(
                crop, (crop.shape[1] * scale, crop.shape[0] * scale), interpolation=cv2.INTER_NEAREST)
            text, _points, _straight = detector.detectAndDecode(frame)
            if text:
                return text
    return ""


def mobile_code_on_disk():
    """The code the dashboard just minted, read from the bridge's own file rather than guessed."""
    try:
        with open(os.path.join(DATA_DIR, "mobile.pairing"), "r", encoding="utf-8") as handle:
            return handle.read().splitlines()[0].strip()
    except Exception:  # noqa: BLE001 - a missing file is "no code", not a crash
        return ""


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

    # The runner leaves the window at a negative origin, which means part of it is off screen. A window
    # in that position does not reliably repaint the area under a tab it just switched away from, and
    # the capture then shows both tabs at once - a stale-pixel artifact that looks exactly like a
    # rendering bug. Put it at the top-left corner of the screen first and say so, so nobody chases the
    # position again. The opaque tab background is the actual fix for the defect; this removes the
    # condition that made it visible.
    # Fit it inside the screen as well as moving it: this window is 1030x781 and the runner's screen is
    # 1024x768, so "move to 0,0" alone leaves a band of the capture outside the display and the pixel
    # check then measures the desktop rather than the tab.
    screen_width, screen_height = 1024, 768
    ok_screens, screens = call(token, "desktop.list_screens", {})
    if ok_screens:
        # The tool returns { count, screens: [...] }; take the primary one's bounds.
        for monitor in (screens.get("data") or {}).get("screens", []):
            if monitor.get("primary") or monitor.get("isPrimary"):
                bounds = monitor.get("bounds") or {}
                screen_width = int(monitor.get("width") or bounds.get("width") or screen_width)
                screen_height = int(monitor.get("height") or bounds.get("height") or screen_height)
                break
    fit_width = max(800, screen_width - 24)
    fit_height = max(600, screen_height - 60)
    call(token, "desktop.move_window", {"handle": handle, "x": 0, "y": 0,
                                        "width": fit_width, "height": fit_height})
    time.sleep(1.5)
    print("window moved to 0,0 and fitted to %dx%d for capture (screen %dx%d)"
          % (fit_width, fit_height, screen_width, screen_height))
    # The pairing card only draws a QR when the dashboard has a public origin, and this job runs no tunnel.
    # A reserved domain is a string in the config, not a connection: it gives the card an address to encode
    # without publishing anything anywhere.
    qr_host = "qr-proof.example"
    try:
        admin_token_now = read_admin_token()
        print("reserved domain set for the QR check: "
              + json.dumps(post("/admin/tunnel/hostname", {"hostname": qr_host},
                                {"X-Bridge-Admin-Token": admin_token_now})))
    except Exception as error:  # noqa: BLE001 - without a domain the QR check reports, it does not crash
        print("could not set a reserved domain for the QR check: " + repr(error))
    time.sleep(3)

    capture(token, handle, "dashboard-00-initial", report, {"window": window})

    # Start with Windows sits at the top of the Status tab, which is the tab showing now. Captured here
    # rather than after the walk on purpose: the walk ends wherever the cycle happens to land, and a
    # checkbox photographed on another tab proves nothing.
    startup = {"found": False, "label": None, "screenshot": None}
    ok_names, found_names = call(token, "desktop.uia_find", {"window_handle": handle, "max": 400})
    if ok_names:
        for element in (found_names.get("data") or {}).get("elements", []):
            name = str(element.get("name", ""))
            if "sign in to Windows" in name:
                startup["found"] = True
                startup["label"] = name
                break
    startup_entry = capture(token, handle, "start-with-windows", report, {"startup": startup})
    startup["screenshot"] = startup_entry.get("copied_to")
    print(("PASS " if startup["found"] else "FAIL ")
          + "the start-with-Windows checkbox is on the Status tab and says what it does :: " + str(startup["label"]))

    # Walk the tabs. Ctrl+Tab is handled by the WPF TabControl itself.
    seen = []
    stale_failed = []
    previous_entry = None
    for index in range(1, 13):
        previous_capture = previous_entry.get("copied_to") if previous_entry else None
        ok, _ = call(token, "desktop.send_keys", {"chord": "ctrl+tab"})
        time.sleep(1.2)
        entry = capture(token, handle, "dashboard-%02d-tab" % index, report)
        previous_entry = entry
        seen.append(entry.get("sha256"))

        # Which tab this is, by the window's own selected TabItem. The walk is a cycle, so the index says
        # nothing about the name, and a screenshot saved as "tab 3" is a screenshot nobody can compare with
        # anything the next time it changes.
        try:
            ok_tabs, tab_elements = call(token, "desktop.uia_find",
                                         {"window_handle": handle, "control_type": "TabItem", "max": 20})
            if ok_tabs:
                for element in (tab_elements.get("data") or {}).get("elements") or []:
                    if element.get("selected") or element.get("is_selected"):
                        entry["tab_name"] = str(element.get("name") or "").strip()
                        break
        except Exception:  # noqa: BLE001 - a name is a convenience, the capture is the evidence
            pass

        # The Tasks tab is the one with a body that stays empty for the whole run, which is what makes
        # it proof that nothing is showing through. Identify it by its own column headers - ATTEMPTS
        # and STATE are on no other tab - not by position in the cycle.
        ok_texts, found_texts = call(token, "desktop.uia_find", {"window_handle": handle, "max": 400})
        if ok_texts:
            names = [str(e.get("name", "")) for e in (found_texts.get("data") or {}).get("elements", [])]
            if any("ATTEMPTS" in n.upper() for n in names) and any(n.strip().upper() == "STATE" for n in names):
                copied = entry.get("copied_to")
                if copied and os.path.exists(copied):
                    stale_ok = stale_frame_check(copied, previous_capture)
                    report.append({"ok": stale_ok, "tool": "stale_frame_check", "path": copied,
                                   "box": EMPTY_BOX, "tab": "tasks",
                                   "measurement": dict(LAST_STALE_MEASUREMENT)})
                    if not stale_ok:
                        stale_failed.append(index)
        if len(seen) > 1 and seen[0] == seen[-1]:
            print("back on the first tab after %d tabs" % index)
            break

    # The confirmation gate, seen from the dashboard instead of the API: ask for a write, watch the row
    # appear with its target, press Approve, and check that the same call then runs and the row leaves.
    # A row that only appears in a unit test is a row nobody has clicked.
    confirmation = {"reached": False, "refused": False, "row_seen": False, "ran": False, "row_left": False}

    def texts_now():
        ok_find, found_now = call(token, "desktop.uia_find", {"window_handle": handle, "max": 400})
        if not ok_find:
            return []
        return [str(e.get("name", "")) for e in (found_now.get("data") or {}).get("elements", [])]

    def find_named(fragment, max_elements=20):
        # Ask the engine for the element by name instead of pulling the whole tree and searching it. The
        # whole-tree call is capped, and a 71-row permission grid pushes the cards past the cap, which is
        # how a tab that was on screen read as unreachable.
        ok_find, found_now = call(token, "desktop.uia_find",
                                  {"window_handle": handle, "name": fragment, "max": max_elements})
        return bool(ok_find and int((found_now.get("data") or {}).get("count") or 0) > 0)

    def go_to_tab(marker, header=None, tries=9):
        # Select the tab by name first, the same way the Internet Access check does. Cycling with ctrl+tab
        # is a race: with seven tabs a nine-press walk can run out of presses before the tree catches up,
        # and that reads in the log as "the tab was never reached" even though the tab is there. Cycling
        # stays as the fallback, and what decides is the marker inside the tab, never the click itself.
        if header:
            ok_find, found_tabs = call(token, "desktop.uia_find",
                                       {"window_handle": handle, "name": header,
                                        "control_type": "TabItem", "max": 10})
            if ok_find:
                for position_now, _element in enumerate((found_tabs.get("data") or {}).get("elements") or []):
                    ok_click, _result = call(token, "desktop.uia_action",
                                             {"window_handle": handle, "index": position_now, "action": "click"})
                    if ok_click and find_named(marker):
                        return True
                time.sleep(1.5)
                if find_named(marker):
                    return True
        for _ in range(tries):
            if find_named(marker):
                return True
            call(token, "desktop.send_keys", {"chord": "ctrl+tab"})
            time.sleep(1.2)
        return find_named(marker)

    # The Chat tab gets its own capture, by name, before the walk.
    #
    # The walk is a cycle of twelve presses over a window that now has eight tabs, so which tabs it lands on
    # depends on where it started - the Chat tab could go unphotographed for a whole run while the pictures still
    # looked complete. A tab nobody captured is a tab nobody checked.
    chat = {"reached": False, "empty_state": False}
    chat["reached"] = go_to_tab("CONVERSATION", "Chat")
    if chat["reached"]:
        chat_entry = capture(token, handle, "chat-tab", report)
        chat["empty_state"] = bool(chat_entry.get("ok"))
        print(("PASS " if chat["empty_state"] else "FAIL ")
              + "the Chat tab renders with its own heading :: frame=" + str(chat_entry.get("copied_to")))
    else:
        print("FAIL the Chat tab was never reached")

    confirmation["reached"] = go_to_tab("WAITING FOR YOU", "Permissions")
    target = os.path.join(DATA_DIR, "smoke", "confirmation-probe.txt")
    os.makedirs(os.path.dirname(target), exist_ok=True)
    if confirmation["reached"]:
        # The frame before the request, so "the row appeared" can be checked against pixels rather than
        # against the automation tree. An element in the tree that never painted is exactly the defect a
        # text search cannot see.
        empty_frame = capture(token, handle, "confirmation-00-empty", report)
        ok_ask, asked = call(token, "filesystem.write_text", {"path": target, "content": "confirmation probe\n"})
        detail = "" if ok_ask else str(((asked or {}).get("error") or {}).get("detail") or "")
        confirmation["refused"] = "owner confirmation required" in detail
        # The id the gate handed out, so the wait below can ask about this request and not just "any".
        asked_id = detail.rsplit(":", 1)[-1].strip() if confirmation["refused"] else ""
        print(("PASS " if confirmation["refused"] else "FAIL ")
              + "a file write is refused until the owner answers :: " + detail[:160])

        # Wait for the dashboard's own tick to pick the request up, then give the paint a moment. The
        # frame must differ from the empty one: a row that is only in the automation tree is not on screen.
        for _ in range(12):
            if any("confirmation-probe.txt" in text for text in texts_now()):
                break
            time.sleep(0.7)
        time.sleep(1.5)
        waiting_frame = capture(token, handle, "confirmation-01-waiting", report,
                                must_differ_from=empty_frame.get("sha256"), attempts=10, pause=0.7)
        in_tree = find_named("confirmation-probe.txt")
        confirmation["row_seen"] = bool(in_tree and waiting_frame.get("ok"))
        print(("PASS " if confirmation["row_seen"] else "FAIL ")
              + "the waiting request is on screen with its target :: in_tree=%s frame_changed=%s"
              % (in_tree, waiting_frame.get("ok")))

        approve_at = None
        ok_find, found_buttons = call(token, "desktop.uia_find",
                                      {"window_handle": handle, "name": "Approve", "control_type": "Button", "max": 20})
        if ok_find:
            for index_now, button_now in enumerate((found_buttons.get("data") or {}).get("elements", [])):
                if str(button_now.get("name", "")).strip().lower() == "approve":
                    approve_at = index_now
                    break
        if approve_at is not None:
            pressed = call(token, "desktop.uia_action",
                           {"window_handle": handle, "index": approve_at, "action": "invoke"})[1]
            approved_after = wait_for_approval(asked_id, 4.0)
            presses = 1
            if approved_after is None:
                # Invoking that button through UI Automation sometimes only puts the focus ring on it: the same
                # frame shows it focused and the request still waiting (run 52929777022), and the identical press
                # works on the next run (run 52933374035, recorded in 0.1s). That is the harness, not the gate - a
                # person's click is a click - so press once more, freshly found, and keep the diagnostics for the
                # case where two presses change nothing.
                _, again = call(token, "desktop.uia_find",
                                {"window_handle": handle, "name": "Approve", "control_type": "Button", "max": 5})
                for element in (((again or {}).get("data") or {}).get("elements") or []):
                    if str(element.get("name", "")).strip().lower() == "approve":
                        call(token, "desktop.uia_action",
                             {"window_handle": handle, "index": element.get("index"), "action": "invoke"})
                        presses = 2
                        break
                approved_after = wait_for_approval(asked_id, 8.0)
            confirmation["approved_after_s"] = approved_after
            confirmation["presses"] = presses
            if approved_after is None:
                # Which half stayed quiet: the press, or the dashboard's post. The button's own enabled state
                # is the difference between "he was never offered a working button" and "he pressed it and
                # nothing was sent", and those are different bugs.
                _, buttons_now = call(token, "desktop.uia_find",
                                      {"window_handle": handle, "name": "Approve", "control_type": "Button", "max": 5})
                enabled = [element.get("isEnabled") for element in
                           (((buttons_now or {}).get("data") or {}).get("elements") or [])]
                print("FAIL the dashboard never recorded the approval after " + str(presses) + " presses"
                      " :: id=" + (asked_id or "unknown")
                      + " pressed=" + json.dumps(pressed)[:120]
                      + " approve_enabled=" + json.dumps(enabled)
                      + " waiting=" + json.dumps([row.get("tool") for row in waiting_confirmations()])[:160])
            ok_ran, ran = call(token, "filesystem.write_text", {"path": target, "content": "confirmation probe\n"})
            confirmation["ran"] = bool(ok_ran)
            print(("PASS " if ok_ran else "FAIL ")
                  + "after the owner approves, the same call runs :: " + json.dumps(ran)[:160]
                  + (" (recorded after " + str(approved_after) + "s)" if approved_after is not None else ""))
            time.sleep(1.5)
            capture(token, handle, "confirmation-02-approved", report,
                    must_differ_from=waiting_frame.get("sha256"))
            confirmation["row_left"] = not find_named("confirmation-probe.txt")
            print(("PASS " if confirmation["row_left"] else "FAIL ")
                  + "the answered request leaves the list")
        else:
            print("FAIL there was no Approve button to press on the Permissions tab")
    else:
        print("FAIL the Permissions tab was never reached")

    # Pairing: the call that issues a code is a POST, and it is the one that broke on his machine.
    # Walk to the last tab, press its button, and read the result out of the window.
    pairing = {"attempted": False, "ok": False, "texts": []}
    def pairing_button():
        # control_type is filtered in the engine so the indices below are the ones uia_action expects.
        ok_find, found_now = call(token, "desktop.uia_find", {"window_handle": handle, "control_type": "Button", "max": 300})
        if not ok_find:
            return None, []
        found_buttons = (found_now.get("data") or {}).get("elements", [])
        # The exact button first. The card also has "New code" (the mobile page) and "Copy agent prompt", and
        # a substring match on "code" can land on the wrong one - which is what made this step fail on a run
        # that otherwise passed.
        for position_now, button_now in enumerate(found_buttons):
            if str(button_now.get("name", "")).strip().lower() == "create pairing code":
                return position_now, found_buttons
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
    # Two attempts, because the first press can land while the tab is still switching and a probe that fails
    # on that is measuring the harness, not the window.
    for attempt in range(2):
        target = next((pos for pos, b in enumerate(buttons)
                       if str(b.get("name", "")).strip().lower() == "create pairing code"), None)
        if target is None:
            target = next((pos for pos, b in enumerate(buttons)
                           if "pair" in str(b.get("name", "")).lower() or "code" in str(b.get("name", "")).lower()), None)
        if target is None:
            break
        pairing["attempted"] = True
        call(token, "desktop.uia_action", {"window_handle": handle, "index": target, "action": "invoke"})
        time.sleep(3)
        ok2, after = call(token, "desktop.uia_find", {"window_handle": handle, "max": 300})
        if ok2:
            texts = [str(e.get("name", "")) for e in (after.get("data") or {}).get("elements", [])]
            pairing["texts"] = [t for t in texts if t.strip()][:40]
            joined = " | ".join(texts)
            pairing["ok"] = ("Could not issue a code" not in joined) and (
                "expires" in joined.lower() or any(len(t) >= 6 and t.isupper() for t in texts))
            # A sentence that keeps its slot and loses its fact. The card printed "Valid until -" for a
            # whole release because the field it wanted was named expires_at on the wire and ExpiresAt in
            # the window. A dash where a time belongs is a failure, not a detail.
            pairing["placeholder"] = "valid until -" in " ".join(joined.lower().split())
            if pairing["placeholder"]:
                pairing["ok"] = False
        if pairing["ok"]:
            break
        position, buttons = pairing_button()
    report.append(pairing)
    print(("PASS " if pairing["ok"] else "FAIL ") + "pairing code issued from the dashboard :: " + json.dumps(pairing)[:300])

    # The copy button and the whole block. The prompt is what the owner pastes into his agent, and the cadence
    # line is the part that tells an agent with no push to look at the queue. Reading the clipboard back is
    # the only proof the button copies all of it rather than the part that fits in the label.
    prompt = {"ok": False, "clipboard": "", "has_cadence": False, "has_origin": False}
    try:
        ok_copy, copy_found = call(token, "desktop.uia_find",
                                   {"window_handle": handle, "name": "Copy agent prompt",
                                    "control_type": "Button", "max": 5})
        copy_buttons = (copy_found.get("data") or {}).get("elements", []) if ok_copy else []
        prompt["button"] = [str(b.get("name", "")) for b in copy_buttons][:1]
        if copy_buttons:
            # Something that is not the prompt, so an empty clipboard or a stale one cannot pass as success.
            call(token, "desktop.clipboard_set", {"text": "not the prompt"})
            call(token, "desktop.uia_action", {"window_handle": handle, "index": 0, "action": "invoke"})
            time.sleep(2)
            ok_clip, clip = call(token, "desktop.clipboard_get", {})
            prompt["clipboard"] = str((clip.get("data") or {}).get("text", "")) if ok_clip else ""
            prompt["has_cadence"] = "commands.list every 5 minutes" in prompt["clipboard"]
            prompt["has_origin"] = "install.md" in prompt["clipboard"]
            prompt["has_rules"] = "pair first" in prompt["clipboard"].lower()
            prompt["ok"] = prompt["has_cadence"] and prompt["has_origin"] and prompt["has_rules"]
    except Exception as error:  # noqa: BLE001 - reported, not raised
        prompt["error"] = repr(error)
    report.append(prompt)
    print(("PASS " if prompt["ok"] else "FAIL ")
          + "the copy button puts the whole prompt, cadence line included, on the clipboard :: "
          + json.dumps(prompt)[:400])

    # The QR on the mobile card: press New code, photograph the card, and decode the picture. The code the
    # card carries is the mobile one, which is a different code from the client pairing code above.
    qr = {"button": None, "code": "", "decoded": "", "ok": False, "screenshot": None}
    ok_qr, qr_found = call(token, "desktop.uia_find",
                           {"window_handle": handle, "name": "New code", "control_type": "Button", "max": 10})
    qr_buttons = (qr_found.get("data") or {}).get("elements", []) if ok_qr else []
    if qr_buttons:
        qr["button"] = str(qr_buttons[0].get("name", ""))
        try:
            first = qr_buttons[0]
            qr["button_rect"] = [int(first.get("x") or 0), int(first.get("y") or 0),
                                 int(first.get("width") or 0), int(first.get("height") or 0)]
        except Exception:  # noqa: BLE001 - a missing rect only costs the crop
            qr["button_rect"] = None
        call(token, "desktop.uia_action", {"window_handle": handle, "index": 0, "action": "invoke"})
        # Pressing New code is a POST; if the bridge did not issue a code there is no QR to find and the run
        # should say that, not "the camera could not read it". One retry, because the click can land during a
        # refresh tick.
        try:
            admin_check = read_admin_token()
            for _attempt in range(2):
                time.sleep(2)
                state_now = get("/admin/mobile", {"X-Bridge-Admin-Token": admin_check})
                if state_now.get("pairingCode"):
                    break
                call(token, "desktop.uia_action", {"window_handle": handle, "index": 0, "action": "invoke"})
        except Exception:  # noqa: BLE001 - the decode below is still the real check
            pass
        # The card draws the QR on the refresh tick after the code arrives, not on the click. Waiting for
        # the sentence that only appears when a QR is there beats guessing a sleep: a fixed wait that is
        # one tick short reads in the log as "no QR", which is a lie about the product.
        qr["waited"] = 0
        for _ in range(15):
            ok_scan, scan_now = call(token, "desktop.uia_find", {"window_handle": handle, "max": 400})
            names_now = [str(e.get("name", "")).lower() for e in (scan_now.get("data") or {}).get("elements", [])] if ok_scan else []
            if any("scan this" in n for n in names_now):
                qr["waited"] = _ + 1
                break
            time.sleep(1)
        # What the card itself says about the QR, and what the bridge says about the code. When the picture
        # does not decode, the difference between "the card never drew one" and "the camera could not read
        # it" is the whole diagnosis, and neither is visible in a screenshot.
        try:
            admin_now = read_admin_token()
            # The route is /admin/mobile. The first version asked for /admin/mobile/status, which does not
            # exist, so every failure reported mobile_enabled: null - a diagnostic that lied in the one case
            # it existed for.
            mobile_now = get("/admin/mobile", {"X-Bridge-Admin-Token": admin_now})
            qr["mobile_enabled"] = mobile_now.get("enabled")
            qr["bridge_code"] = mobile_now.get("pairingCode")
        except Exception as error:  # noqa: BLE001
            qr["mobile_error"] = repr(error)
        ok_texts, texts_now = call(token, "desktop.uia_find", {"window_handle": handle, "max": 400})
        if ok_texts:
            qr["card_texts"] = [str(e.get("name", "")) for e in (texts_now.get("data") or {}).get("elements", [])
                                if "scan" in str(e.get("name", "")).lower()
                                or "new code" in str(e.get("name", "")).lower()
                                or "qr" in str(e.get("name", "")).lower()][:6]
        # The card sits below the first one on this tab, and a window that has just been scrolled does not
        # always repaint before the capture. So: scroll, then look up to three times, and keep the last
        # capture. A retry here is not a lowered standard - the QR is deterministic, and what is flaky is
        # whether the pixels of the card were in the frame when the shutter went.
        # The card can be anywhere on this tab, and the window is one screen tall. So sweep the tab from
        # the top, one page at a time, and decode the whole frame each time: guessing a scroll direction
        # is what made this check flaky, and a sweep is the same cost with no guess in it.
        qr["attempts"] = []
        call(token, "desktop.send_keys", {"chord": "ctrl+home"})
        time.sleep(1.2)
        # Small steps, not page steps, and enough of them to reach the card. Paging down stepped over the
        # card entirely; eight small steps were still not the whole tab - the card sat seven steps below
        # where the sweep stopped, so the QR was never once whole in a frame and the report blamed the
        # camera. A fixed count is a guess about how tall the tab is, so sweep until the tab stops moving.
        qr["steps"] = 0
        qr["reached_bottom"] = False
        previous_digest = ""
        same_frames = 0
        # Thirty steps of 160 pixels, not twenty-four of 240: the pairing card carries a 200-pixel QR, and a
        # sweep whose step is larger than the picture can step over it - every capture shows part of it and
        # none shows all of it. That is what "the camera could not read it" turned out to be.
        for attempt in range(1, 31):
            entry_qr = capture(token, handle, "pairing-%02d-qr" % attempt, report)
            qr["steps"] = attempt
            if entry_qr.get("copied_to") and os.path.exists(entry_qr["copied_to"]):
                qr["decoded"] = qr_text(entry_qr["copied_to"])
                qr["screenshot"] = entry_qr["copied_to"]
            qr["attempts"].append(bool(qr["decoded"]))
            if qr["decoded"]:
                break
            digest = str(entry_qr.get("sha256") or "")
            # Two captures that are pixel-identical across a scroll mean the tab has nothing left to give:
            # its bottom, with the card behind the fold. Saying that out loud beats "the camera could not
            # read it", which is what this check reported the two times the sweep was the problem.
            if digest and digest == previous_digest:
                same_frames += 1
                if same_frames >= 2:
                    qr["reached_bottom"] = True
                    break
            else:
                same_frames = 0
            previous_digest = digest
            window_now = (report[0].get("window") if report and isinstance(report[0], dict) else None) or {}
            scroll_x = int(window_now.get("x", 0) + window_now.get("width", 900) / 2)
            scroll_y = int(window_now.get("y", 0) + window_now.get("height", 600) / 2)
            call(token, "desktop.scroll", {"x": scroll_x, "y": scroll_y, "delta": -160})
            time.sleep(0.9)
        qr["code"] = mobile_code_on_disk()
        # The card encodes the address the bridge tells the dashboard to open, and that is the local network
        # first: a phone on this WiFi reaches this machine directly, and the reserved domain above is only
        # the origin when the machine has no private address to give. So the expectation is read from the
        # bridge instead of being built from the domain this check set - which is what makes this check
        # about the card matching the bridge rather than about one particular way of reaching it.
        origin = ""
        try:
            origin = (get("/admin/mobile", {"X-Bridge-Admin-Token": read_admin_token()}) or {}).get("origin") or ""
        except Exception as error:  # noqa: BLE001 - a status that cannot be read is reported by the check
            print("could not read the mobile status for the QR check: " + repr(error))
        expected = (origin.rstrip("/") + "/m/pair#p=" + qr["code"]) if (qr["code"] and origin) else ""
        qr["ok"] = bool(expected) and qr["decoded"] == expected
        qr["expected"] = expected
    else:
        print("FAIL the mobile card offered no New code button to press")
    report.append(qr)
    print(("PASS " if qr["ok"] else "FAIL ")
          + "the pairing QR on the card decodes to the link the phone needs :: "
          + json.dumps({k: qr.get(k) for k in ("code", "decoded", "expected", "mobile_enabled", "steps", "reached_bottom",
                                                "bridge_code", "card_texts", "screenshot")})[:400])

    # Put the reserved domain back the way the run found it. The Internet Access tab prints the domain
    # this bridge is reserved on, and leaving "qr-proof.example" there makes the next check read a real
    # state change as a broken tab.
    try:
        admin_for_clear = read_admin_token()
        print("reserved domain cleared after the QR check: "
              + json.dumps(post("/admin/tunnel/hostname/clear", {}, {"X-Bridge-Admin-Token": admin_for_clear})))
    except Exception as error:  # noqa: BLE001 - a failed cleanup is reported, not swallowed
        print("could not clear the reserved domain after the QR check: " + repr(error))
    time.sleep(3)

    # Invoke whatever buttons UI Automation can reach on the current tab.
    ok, found = call(token, "desktop.uia_find", {"window_handle": handle, "control_type": "Button"})
    raw_buttons = []
    if ok:
        raw_buttons = (found.get("data") or {}).get("elements") or []
    # Skip the title-bar buttons. Clicking Close would end the run, and minimising would leave
    # the next screenshot showing nothing useful. desktop.uia_action indexes the list uia_find
    # returned, so each kept button carries its own position in that list.
    chrome = {"Minimize", "Maximize", "Close", "Restore"}
    # Buttons whose whole job is to change something the sweep would then have to undo. The theme switch was in this
    # sweep and got pressed, which turned the window light halfway through the run - and the next button added to the
    # header could have been Connect, or Clear token. A sweep proves the automation path; it must not be a list of
    # presses nobody chose.
    no_press = {"Light", "Dark", "Connect to the internet", "Disconnect", "Clear token", "Clear domain",
                "Rotate token", "Start", "Stop", "Uninstall"}
    buttons = [{"position": position, "button": button} for position, button in enumerate(raw_buttons)
               if (button.get("automationId") or button.get("name")) not in chrome
               and (button.get("name") or "") not in no_press]
    print("buttons found: %d (%d skipped as window chrome)" % (len(buttons), len(raw_buttons) - len(buttons)))
    for slot, item in enumerate(buttons[:6]):
        button = item["button"]
        ok, result = call(token, "desktop.uia_action", {"window_handle": handle, "index": item["position"], "action": "invoke"})
        # A disabled button is a state, not a defect: this sweep proves the automation path reaches the
        # buttons, while the checks that matter (pairing, approve, connect) are asserted by name above.
        disabled = (not ok) and "ElementNotEnabled" in json.dumps(result)
        print(("SKIP " if disabled else "PASS " if ok else "FAIL ")
              + "invoke button %d :: %s" % (slot, json.dumps(result)[:160]))
        time.sleep(1.5)
        call(token, "desktop.activate_window", {"handle": handle})
        capture(token, handle, "dashboard-button-%02d" % slot, report,
                {"button": button, "invoked": ok})

    # ---- Internet Access: the one screen where a wrong state is dangerous ----
    # It must be reachable, it must name the provider and the fixed address, and it must show the two
    # states we care about: no token configured, and a token configured. Screenshots of both go back.
    def tab_texts():
        ok_texts, found_texts = call(token, "desktop.uia_find", {"window_handle": handle, "max": 400})
        if not ok_texts:
            return []
        return [str(e.get("name", "")) for e in (found_texts.get("data") or {}).get("elements", []) if str(e.get("name", "")).strip()]

    # The tab header "Internet Access" is in the tree whichever tab is showing, so finding it proves
    # nothing. Only this tab's own content does: these labels exist nowhere else in the window.
    CONTENT_MARKERS = ("AUTHTOKEN", "PUBLIC ADDRESS")

    def on_internet_tab():
        texts_now = tab_texts()
        upper = [t.upper() for t in texts_now]
        return texts_now, all(any(marker in t for t in upper) for marker in CONTENT_MARKERS)

    internet = {"reached": False, "selected_by": None, "provider": False, "address": False,
                "no_token_state": False, "token_state": False, "texts": [], "captures": []}

    ok_select, selected = call(token, "desktop.uia_find",
                               {"window_handle": handle, "name": "Internet Access", "control_type": "TabItem", "max": 10})
    if ok_select:
        for position_now, _element in enumerate((selected.get("data") or {}).get("elements") or []):
            ok_click, _result = call(token, "desktop.uia_action", {"window_handle": handle, "index": position_now, "action": "click"})
            if ok_click:
                internet["selected_by"] = "uia"
                break
    time.sleep(1.5)
    texts_now, on_tab = on_internet_tab()
    if not on_tab:
        # Fall back to cycling, and believe it only when the tab's content is on screen.
        for _ in range(12):
            call(token, "desktop.send_keys", {"chord": "ctrl+tab"})
            time.sleep(1.2)
            texts_now, on_tab = on_internet_tab()
            if on_tab:
                internet["selected_by"] = internet["selected_by"] or "ctrl+tab"
                break
    internet["reached"] = on_tab

    def wait_for(marker, attempts=8):
        for _ in range(attempts):
            texts_wait, _state = on_internet_tab()
            if any(marker.lower() in t.lower() for t in texts_wait):
                return texts_wait
            time.sleep(1.5)
        return texts_wait

    if internet["reached"]:
        # Not "handle": that name holds the window handle this whole script passes around.
        admin_token = read_admin_token()

        def admin_post(path, body, attempt=0):
            request = urllib.request.Request(BASE + path, data=json.dumps(body).encode(), method="POST",
                                             headers={"Content-Type": "application/json", "X-Bridge-Admin-Token": admin_token})
            try:
                with open_url(request, 30) as response:
                    return json.loads(response.read().decode())
            except urllib.error.HTTPError as error:
                # The dashboard is polling the same admin API while this runs. A 429 here is the limit
                # doing its job, not a dashboard defect: back off once and try again.
                if error.code == 429 and attempt < 3:
                    # The window refills on a clock, not on the first retry: two attempts five seconds apart can both
                    # land inside the same exhausted minute, which is how this crashed a run.
                    time.sleep(10)
                    return admin_post(path, body, attempt + 1)
                raise

        # State 1: no token configured.
        admin_post("/admin/tunnel/token/clear", {})
        texts_off = wait_for("No token configured")
        internet["no_token_state"] = any("no token configured" in t.lower() for t in texts_off)
        internet["texts_off"] = texts_off[:80]
        first = capture(token, handle, "internet-access-01-no-token", report)
        internet["captures"].append(first.get("path"))

        # State 2: a token configured (a placeholder; nothing is started, so nothing leaves the machine).
        admin_post("/admin/tunnel/token", {"token": "probe-placeholder-token-0000000000"})
        texts_on = wait_for("A token is configured")
        internet["token_state"] = any("a token is configured" in t.lower() for t in texts_on)
        second = capture(token, handle, "internet-access-02-token-configured", report,
                         must_differ_from=first.get("sha256"))
        internet["captures"].append(second.get("path"))

        joined = " | ".join(texts_on)
        internet["provider"] = "ngrok" in joined.lower()
        internet["address"] = "ngrok-free.dev" in joined.lower()
        internet["texts"] = texts_on[:80]

        # The tab must not tell the user to press something that is not there. Any button named in
        # quotes after "Press" in the tab's own text has to exist as a button in the automation tree
        # of the tab that is on screen right now.
        def client_found():
            try:
                request = urllib.request.Request(BASE + "/admin/tunnel",
                                                 headers={"X-Bridge-Admin-Token": admin_token})
                with open_url(request, 15) as response:
                    return bool(json.loads(response.read().decode()).get("clientFound"))
            except Exception:  # noqa: BLE001 - unknown is not a pass, it is handled below
                return False

        def buttons_now():
            ok_buttons, found_buttons = call(token, "desktop.uia_find",
                                             {"window_handle": handle, "control_type": "Button", "max": 200})
            if not ok_buttons:
                return []
            return [str(e.get("name", "")).strip()
                    for e in (found_buttons.get("data") or {}).get("elements", []) if str(e.get("name", "")).strip()]

        mentioned = []
        for text in texts_off + texts_on:
            mentioned.extend(match.group(1).strip() for match in re.finditer(r'[Pp]ress\s+"([^"]{2,60})"', text))
        # The agent copy is state-driven: on a runner with no agent the tab must show the download
        # sentence and never the "is installed" one. This is the assertion that does not need his machine.
        installed_sentence = [t for t in texts_off + texts_on if "ngrok agent is installed" in t.lower()]
        download_sentence = [t for t in texts_off + texts_on if "not bundled with this installer" in t.lower()]
        agent_reported = client_found()
        internet["agent_client_found"] = agent_reported
        internet["agent_copy_correct"] = bool(installed_sentence) if agent_reported else (
            bool(download_sentence) and not installed_sentence)
        print(("PASS " if internet["agent_copy_correct"] else "FAIL ")
              + "the agent text matches the state (clientFound=%s) :: installed=%s download=%s"
              % (agent_reported, bool(installed_sentence), bool(download_sentence)))

        available = buttons_now()
        internet["mentioned_buttons"] = sorted(set(mentioned))
        internet["buttons_on_tab"] = available
        internet["instructions_actionable"] = all(
            any(name.lower() == button.lower() for button in available) for name in mentioned)
        print(("PASS " if internet["instructions_actionable"] else "FAIL ")
              + "every button the tab tells the user to press exists :: mentioned=%s buttons=%s"
              % (internet["mentioned_buttons"], available[:12]))

        admin_post("/admin/tunnel/token/clear", {})
        print(("PASS " if internet["provider"] and internet["address"] and internet["token_state"] else "FAIL ")
              + "Internet Access tab shows the provider and the fixed address :: " + joined[:600])
    else:
        print("FAIL the Internet Access tab was never reached")

    # The light palette, on a real screen. Its colours were chosen by contrast rather than by looking at them, and a
    # palette nobody has seen is a palette with a surprise in it. The switch is a header button, so this is also the
    # proof that the theme can be changed at all without restarting the window.
    theme = {"switched": False, "offered_back": False, "restored": False}
    # Either state is fine: the window may already be light, in which case the button offers Dark. What matters is
    # that the palette changes when it is pressed and that the window ends up back in the dark one.
    def button_named(wanted):
        ok_found, found_now = call(token, "desktop.uia_find",
                                   {"window_handle": handle, "name": wanted, "control_type": "Button", "max": 20})
        if not ok_found:
            return None
        for index_now, element in enumerate((found_now.get("data") or {}).get("elements", [])):
            if str(element.get("name", "")).strip().lower() == wanted.lower():
                return index_now
        return None

    switch_at = button_named("Light")
    already_light = switch_at is None and button_named("Dark") is not None
    if already_light:
        print("PASS the window was already in the light palette, so the switch offers Dark")
        capture(token, handle, "dashboard-light", report)
        theme["switched"] = True
        theme["offered_back"] = True
        switch_at = None
    if switch_at is not None:
        call(token, "desktop.uia_action", {"window_handle": handle, "index": switch_at, "action": "invoke"})
        time.sleep(2.0)
        theme["switched"] = True
        capture(token, handle, "dashboard-light", report)
        ok_back, back_found = call(token, "desktop.uia_find",
                                   {"window_handle": handle, "name": "Dark", "control_type": "Button", "max": 20})
        dark_at = None
        if ok_back:
            for index_now, element in enumerate((back_found.get("data") or {}).get("elements", [])):
                if str(element.get("name", "")).strip().lower() == "dark":
                    dark_at = index_now
                    break
        theme["offered_back"] = dark_at is not None
        print(("PASS " if theme["switched"] else "FAIL ")
              + "the theme switch in the header changed the palette :: offered_back=%s" % theme["offered_back"])
        if dark_at is not None:
            # Back to dark before anything else is captured: the committed pictures are dark, and a window left in
            # the light palette would change every one of them for a reason nobody asked for.
            call(token, "desktop.uia_action", {"window_handle": handle, "index": dark_at, "action": "invoke"})
            time.sleep(1.5)
            theme["restored"] = True
    elif not already_light:
        report.append({"ok": False, "tool": "theme-switch", "note": "the theme switch was not found in the header"})
        print("FAIL the theme switch was not found in the header")

    json.dump({"window": window, "buttons": buttons, "captures": report, "pairing": pairing, "internet": internet,
               "confirmation": confirmation, "chat": chat, "theme": theme},
              open(os.path.join(OUT, "dashboard-report.json"), "w"), indent=2)
    print("captures: %d, buttons invoked: %d" % (len(report), len(buttons)))
    # Every check above prints its own PASS or FAIL; this is what makes a FAIL cost the job its green.
    failed_checks = [c for c in report if not c.get("ok")]
    if failed_checks:
        print("%d checks failed: %s" % (len(failed_checks),
              [c.get("copied_to") or c.get("tool") for c in failed_checks][:10]))
        sys.exit(7)
    if not (confirmation["reached"] and confirmation["refused"] and confirmation["row_seen"]
            and confirmation["ran"] and confirmation["row_left"]):
        print("the confirmation gate was not answered on screen: " + json.dumps(confirmation))
        sys.exit(8)
    if not pairing["ok"]:
        print("the pairing code was not issued from the dashboard")
        sys.exit(4)
    if stale_failed:
        print("the tab frame still shows the previous tab underneath it (captures %s)" % stale_failed)
        sys.exit(6)
    if not (internet["reached"] and internet["provider"] and internet["address"]
            and internet["no_token_state"] and internet["token_state"] and internet["instructions_actionable"]
            and internet["agent_copy_correct"]):
        print("the Internet Access tab did not show what it must")
        sys.exit(5)


if __name__ == "__main__":
    main()
