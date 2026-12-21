#!/usr/bin/env python3
"""Watch the public address from OUTSIDE while someone presses Disconnect.

This is the kill-switch proof the CI cannot produce: the tunnel is real, the address is public, and the
person at the keyboard presses the button. Run it from a machine that is not the bridge's, before the
button is pressed, and leave it running:

    python3 kill_switch_probe.py https://<your-static-domain>.ngrok-free.dev --seconds 120

It samples the address every couple of seconds and prints a timeline. The verdict is only "confirmed"
when the bridge answered at least once and then stopped answering for the rest of the window. An
answer that is not the bridge's own health payload - ngrok's edge error page, a 429, a 502 - counts as
"not the bridge", which is what an exhausted free plan looks like.

Exit code 0 when the stop was confirmed from outside, 1 otherwise, 2 when it never answered at all
(which proves nothing about the stop).
"""
import argparse
import json
import ssl
import sys
import time
import urllib.error
import urllib.request

TIMELINE = []


def sample(url, timeout=8):
    """One request, classified the way the bridge classifies its own probes."""
    request = urllib.request.Request(url + "/health", method="GET")
    # Not a browser, but say so anyway: ngrok's free plan injects an interstitial for browser-looking
    # requests and this probe must never read that page as an answer from the bridge.
    request.add_header("ngrok-skip-browser-warning", "1")
    request.add_header("User-Agent", "instinct-bridge-killswitch-probe")
    context = ssl.create_default_context()
    try:
        with urllib.request.urlopen(request, timeout=timeout, context=context) as response:
            body = response.read().decode("utf-8", "replace")
            if response.status == 200 and '"status":"ok"' in body:
                return "bridge"
            return "edge:%d" % response.status
    except urllib.error.HTTPError as error:
        return "edge:%d" % error.code
    except Exception:  # noqa: BLE001 - a dead address is a result
        return "silent"


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("url")
    parser.add_argument("--seconds", type=int, default=120)
    parser.add_argument("--interval", type=float, default=2.0)
    args = parser.parse_args()

    started = time.time()
    print("watching %s for %ds - press Disconnect now" % (args.url, args.seconds))
    while time.time() - started < args.seconds:
        verdict = sample(args.url)
        elapsed = round(time.time() - started, 1)
        if not TIMELINE or TIMELINE[-1][1] != verdict:
            TIMELINE.append((elapsed, verdict))
            print("%6.1fs  %s" % (elapsed, verdict))
        time.sleep(args.interval)

    answered = [entry for entry in TIMELINE if entry[1] == "bridge"]
    if not answered:
        print("\nVERDICT: the bridge never answered through this address, so this proves nothing about the stop")
        print(json.dumps({"timeline": TIMELINE, "verdict": "no-answer"}))
        return 2

    first_answer = answered[0][0]
    after = [entry for entry in TIMELINE if entry[0] > first_answer]
    stopped = all(entry[1] != "bridge" for entry in after) and bool(after)
    print("\nVERDICT: %s" % ("the address answered, then stopped answering: stop confirmed from outside"
                             if stopped else "the address was still answering the bridge at the end of the window"))
    print(json.dumps({"timeline": TIMELINE, "verdict": "confirmed" if stopped else "still-answering"}))
    return 0 if stopped else 1


if __name__ == "__main__":
    sys.exit(main())
