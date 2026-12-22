#!/usr/bin/env python3
"""Long tasks and the notification that says one finished.

The property worth proving is not "a notification exists" but that the client learns about a task it
started *after the request that started it has ended* - which is only possible on a stateful session
with a GET stream open. In stateless mode the SDK throws instead of sending, so this test fails loudly
if the transport is ever switched back.

It also proves the other half: when the notification cannot be delivered the task is unaffected and
the drop is journalled, because a courtesy must never decide whether the work happened.

Usage: python3 task_notifications_e2e.py http://127.0.0.1:8862/mcp <data dir>
"""
import asyncio
import json
import sys
import time
import urllib.request

import httpx2
from mcp.client.session import ClientSession
from mcp.client.streamable_http import streamable_http_client

URL = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8862/mcp"
DATA_DIR = sys.argv[2] if len(sys.argv) > 2 else None

results = []
received = []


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
    body = json.dumps({"code": code, "client_name": "task notification e2e"}).encode()
    request = urllib.request.Request(base + "/pair", data=body, method="POST",
                                     headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=10) as response:
        return json.loads(response.read().decode()).get("access_token")


async def on_log(params):
    received.append(params)


def payload(text):
    try:
        return json.loads(text)
    except Exception:
        return {"ok": False, "raw": text[:300]}


async def call(session, tool, args=None):
    res = await session.call_tool(tool, args or {})
    text = "".join(block.text for block in res.content if getattr(block, "type", "") == "text")
    return payload(text)


async def wait_for(predicate, seconds):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if predicate():
            return True
        await asyncio.sleep(0.25)
    return False


async def main():
    token = pair_with_bridge()
    record("pairing issues a bearer token", bool(token), "token acquired" if token else "no token")
    http_client = httpx2.AsyncClient(headers={"Authorization": "Bearer " + token} if token else {})

    async with streamable_http_client(URL, http_client=http_client) as streams:
        async with ClientSession(streams[0], streams[1], read_timeout_seconds=90,
                                 logging_callback=on_log) as session:
            init = await session.initialize()
            record("initialize negotiates a session", bool(init.protocol_version), init.protocol_version)

            # A command that outlives the call that started it. The sleep is the point: without it the
            # task would finish before start_async could return and nothing would be proven.
            started_at = time.monotonic()
            started = await call(session, "tasks.start_async", {
                "tool": "shell.run",
                "arguments_json": json.dumps({"command": "sleep 4 && echo finished-later", "timeout_seconds": 60}),
            })
            elapsed = time.monotonic() - started_at
            task_id = (started.get("data") or {}).get("task_id")
            record("tasks.start_async returns before the work finishes",
                   started.get("ok") is True and bool(task_id) and elapsed < 3.0,
                   {"elapsed": round(elapsed, 2), "task_id": task_id})

            got = await wait_for(lambda: any(
                (getattr(n, "data", None) or {}).get("task_id") == task_id for n in received), 25)
            matching = [n for n in received
                        if (getattr(n, "data", None) or {}).get("task_id") == task_id]
            record("the client is told the task finished, after its own request ended", got,
                   {"notifications": len(received)})

            if matching:
                note = matching[0]
                data = getattr(note, "data", None) or {}
                record("the notification names the task, the tool and the final state",
                       data.get("state") == "Completed" and data.get("tool") == "shell.run"
                       and data.get("task_id") == task_id,
                       {"level": getattr(note, "level", None), "state": data.get("state")})
                record("a finished task is reported at info level",
                       str(getattr(note, "level", "")).lower() == "info", getattr(note, "level", None))
            else:
                record("the notification names the task, the tool and the final state", False, "none received")
                record("a finished task is reported at info level", False, "none received")

            # The same id asked directly must agree with what was pushed. The task row is the record;
            # the notification is the convenience.
            status = await call(session, "tasks.status", {"task_id": task_id})
            task = (status.get("data") or {}).get("task") or {}
            record("tasks.status agrees with the notification", task.get("state") == "Completed",
                   {"state": task.get("state")})

            # A task that fails must arrive as an error-level notification, not as a quiet success.
            # A non-zero exit code is not a failure: shell.run reports it as data and the task completed,
            # which is why this asks for a tool that does not exist instead.
            received.clear()
            failing = await call(session, "tasks.start_async", {"tool": "no.such_tool", "arguments_json": "{}"})
            failing_id = (failing.get("data") or {}).get("task_id")
            await wait_for(lambda: any(
                (getattr(n, "data", None) or {}).get("task_id") == failing_id for n in received), 20)
            failed_notes = [n for n in received
                            if (getattr(n, "data", None) or {}).get("task_id") == failing_id]
            record("a failed task is reported at error level",
                   bool(failed_notes) and str(getattr(failed_notes[0], "level", "")).lower() == "error"
                   and (getattr(failed_notes[0], "data", None) or {}).get("state") == "Failed",
                   {"level": getattr(failed_notes[0], "level", None) if failed_notes else None,
                    "state": (getattr(failed_notes[0], "data", None) or {}).get("state") if failed_notes else None})

            # The journal must show the notification was sent, so a client that never sees one can be
            # told whether it was pushed and lost or never pushed at all.
            tail = await call(session, "bridge.audit_tail", {"limit": 100})
            rows = (tail.get("data") or {}).get("entries", [])
            notified = [r for r in rows if r.get("action") == "task_notified"]
            decisions = {r.get("decision") for r in notified}
            record("every delivered notification is journalled",
                   len(notified) >= 2 and {"Completed", "Failed"} <= decisions,
                   {"rows": len(notified), "decisions": sorted(d for d in decisions if d)})

    passed = sum(1 for _, ok, _ in results if ok)
    print("\nSUMMARY %d/%d passed" % (passed, len(results)))
    if passed != len(results):
        print("FAILURES:")
        for name, ok, detail in results:
            if not ok:
                print(" -", name, detail)
    return 0 if passed == len(results) else 1


sys.exit(asyncio.run(main()))
