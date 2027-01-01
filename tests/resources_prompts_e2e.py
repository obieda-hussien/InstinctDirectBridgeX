#!/usr/bin/env python3
"""MCP resources and prompts, against a running bridge host.

A resource and its tool twin must say the same thing, a prompt must name only tools this bridge
actually has, and every resource read and prompt get must leave an audit row - that last one is the
point of the journal, and a read that leaves no row is a hole in the only record the owner has.

Usage: python3 resources_prompts_e2e.py http://127.0.0.1:8858/mcp <data dir>
"""
import asyncio
import json
import re
import time
import sys
import urllib.request

import httpx2
from mcp.client.session import ClientSession
from mcp.client.streamable_http import streamable_http_client

URL = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8858/mcp"
DATA_DIR = sys.argv[2] if len(sys.argv) > 2 else None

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
    body = json.dumps({"code": code, "client_name": "resources and prompts e2e"}).encode()
    request = urllib.request.Request(base + "/pair", data=body, method="POST",
                                     headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=10) as response:
        return json.loads(response.read().decode()).get("access_token")


def text_of(result):
    text = ""
    for block in result.contents or []:
        value = getattr(block, "text", None)
        if value:
            text += value
    return text


async def call_tool(session, tool, args=None):
    res = await session.call_tool(tool, args or {})
    text = ""
    for block in res.content:
        if getattr(block, "type", "") == "text":
            text += block.text
    try:
        return json.loads(text)
    except Exception:
        return {"ok": False, "raw": text[:300]}


async def main():
    token = pair_with_bridge()
    record("pairing issues a bearer token", bool(token), "token acquired" if token else "no token")
    headers = {"Authorization": "Bearer " + token} if token else {}
    http_client = httpx2.AsyncClient(headers=headers)

    async with streamable_http_client(URL, http_client=http_client) as streams:
        read, write = streams[0], streams[1]
        async with ClientSession(read, write, read_timeout_seconds=60) as session:
            init = await session.initialize()
            record("initialize advertises resources and prompts",
                   bool(getattr(init.capabilities, "resources", None)) and bool(getattr(init.capabilities, "prompts", None)),
                   {"resources": bool(getattr(init.capabilities, "resources", None)),
                    "prompts": bool(getattr(init.capabilities, "prompts", None))})

            listed = await session.list_resources()
            uris = sorted(str(r.uri) for r in listed.resources)
            expected = ["bridge://audit/tail", "bridge://capabilities", "bridge://permissions", "bridge://status"]
            record("resources/list returns the four facts", uris == expected, uris)

            status_resource = text_of(await session.read_resource("bridge://status"))
            status_tool = await call_tool(session, "bridge.status")
            try:
                resource_payload = json.loads(status_resource)
            except Exception:
                resource_payload = {}
            record("bridge://status is valid JSON with a version",
                   resource_payload.get("ok") is True and bool(resource_payload.get("data", {}).get("bridge_version")),
                   {"resource_bytes": len(status_resource), "tool_ok": status_tool.get("ok")})
            record("bridge://status and bridge.status agree",
                   resource_payload.get("data", {}).get("bridge_version") == status_tool.get("data", {}).get("bridge_version")
                   and resource_payload.get("data", {}).get("tools_total") == status_tool.get("data", {}).get("tools_total"),
                   {"resource_version": resource_payload.get("data", {}).get("bridge_version"),
                    "tool_version": status_tool.get("data", {}).get("bridge_version")})

            capabilities_resource = text_of(await session.read_resource("bridge://capabilities"))
            capabilities_tool = await call_tool(session, "bridge.capabilities")
            try:
                capabilities_payload = json.loads(capabilities_resource)
            except Exception:
                capabilities_payload = {}
            record("bridge://capabilities lists the catalog",
                   capabilities_payload.get("ok") is True and capabilities_payload.get("data", {}).get("count", 0) >= 61,
                   {"count": capabilities_payload.get("data", {}).get("count"),
                    "tool_count": capabilities_tool.get("data", {}).get("count")})
            record("bridge://capabilities and bridge.capabilities agree",
                   capabilities_payload.get("data", {}).get("count") == capabilities_tool.get("data", {}).get("count"),
                   {"resource": capabilities_payload.get("data", {}).get("count"),
                    "tool": capabilities_tool.get("data", {}).get("count")})

            permissions_resource = text_of(await session.read_resource("bridge://permissions"))
            try:
                permissions = json.loads(permissions_resource)
            except Exception:
                permissions = {}
            data = permissions.get("data", {})
            record("bridge://permissions resolves the active profile",
                   permissions.get("ok") is True and bool(data.get("profile")) and data.get("count", 0) >= 61
                   and data.get("allowed", 0) + data.get("denied", 0) == data.get("count", -1),
                   {"profile": data.get("profile"), "allowed": data.get("allowed"), "denied": data.get("denied")})
            denied = [t for t in data.get("tools", []) if not t.get("allowed")]
            record("every denied tool carries a reason", all(t.get("reason") for t in denied),
                   {"denied": len(denied), "sample": denied[0] if denied else None})

            audit_resource = text_of(await session.read_resource("bridge://audit/tail"))
            try:
                audit = json.loads(audit_resource)
            except Exception:
                audit = {}
            record("bridge://audit/tail returns entries",
                   audit.get("ok") is True and audit.get("data", {}).get("count", 0) > 0,
                   {"count": audit.get("data", {}).get("count")})

            prompts = await session.list_prompts()
            names = sorted(p.name for p in prompts.prompts)
            record("prompts/list returns the three prompts",
                   names == ["bridge.diagnose", "bridge.run-long-command", "bridge.summarise-audit"], names)

            diagnose = await session.get_prompt("bridge.diagnose", {"symptom": "the client says 401 unauthorized"})
            diagnose_text = "".join(getattr(m.content, "text", "") for m in diagnose.messages)
            record("bridge.diagnose returns the reported symptom and the tool order",
                   "401 unauthorized" in diagnose_text and "bridge.health" in diagnose_text
                   and "bridge.audit_tail" in diagnose_text, {"chars": len(diagnose_text)})

            no_args = await session.get_prompt("bridge.diagnose", {})
            no_args_text = "".join(getattr(m.content, "text", "") for m in no_args.messages)
            record("bridge.diagnose works with no arguments", len(no_args_text) > 200, {"chars": len(no_args_text)})

            long_run = await session.get_prompt("bridge.run-long-command", {"command": "npm run build"})
            long_text = "".join(getattr(m.content, "text", "") for m in long_run.messages)
            record("bridge.run-long-command names the command and the task tools",
                   "npm run build" in long_text and "tasks.start" in long_text and "tasks.resolve" in long_text,
                   {"chars": len(long_text)})

            summarise = await session.get_prompt("bridge.summarise-audit", {"limit": "25"})
            summarise_text = "".join(getattr(m.content, "text", "") for m in summarise.messages)
            record("bridge.summarise-audit honours the limit argument", "last 25 entries" in summarise_text,
                   {"chars": len(summarise_text)})

            # Every tool a prompt names must exist. A prompt that sends an agent to a tool this bridge
            # does not have is a support ticket written in advance. The extraction is deliberately narrow
            # and the check refuses an empty set: a version of this that found no names at all would pass
            # while proving nothing, which is worse than not having it.
            tools = await session.list_tools()
            known = {t.name for t in tools.tools}
            prefixes = ("bridge", "system", "shell", "filesystem", "process", "desktop", "applications",
                        "network", "tasks")
            pattern = re.compile(r"\b(?:" + "|".join(prefixes) + r")\.[a-z][a-z_]*[a-z]\b")
            mentioned = set()
            for text in (diagnose_text, no_args_text, long_text, summarise_text):
                mentioned.update(pattern.findall(text))
            unknown = sorted(m for m in mentioned if m not in known)
            record("every tool a prompt names exists",
                   len(mentioned) >= 8 and not unknown,
                   {"count": len(mentioned), "mentioned": sorted(mentioned), "unknown": unknown})

            # The journal must show the reads. This is the assertion that keeps a resource from being a
            # way to look at the machine without leaving a trace.
            #
            # It is read until it stops growing rather than once: the last prompt was answered a few milliseconds
            # before this line, and a journal write that has not landed yet reads as a missing row. That is a probe
            # measuring the runner, not the product - run 53145407301 failed this check with 3 rows where 4 were
            # written, on a commit that touched none of this.
            rows = []
            deadline = time.monotonic() + 10
            while True:
                tail = await call_tool(session, "bridge.audit_tail", {"limit": 200})
                rows = tail.get("data", {}).get("entries", [])
                seen = len([r for r in rows if r.get("action") == "prompt_get"])
                if seen >= 4 or time.monotonic() > deadline:
                    break
                await asyncio.sleep(0.25)
            resource_rows = [r for r in rows if r.get("action") == "resource_read"]
            prompt_rows = [r for r in rows if r.get("action") == "prompt_get"]
            targets = {r.get("target") for r in resource_rows}
            record("resource reads are journalled",
                   len(resource_rows) >= 4 and "bridge://status" in targets,
                   {"rows": len(resource_rows), "targets": sorted(t for t in targets if t)})
            record("prompt gets are journalled", len(prompt_rows) >= 4,
                   {"rows": len(prompt_rows), "targets": sorted({r.get("target") for r in prompt_rows if r.get("target")})})
            record("resource rows carry the client and token fingerprint",
                   all(r.get("actor", "").startswith("client:") and "token " in (r.get("detail") or "")
                       for r in resource_rows),
                   {"sample": resource_rows[0] if resource_rows else None})

            # Nothing in a resource may be a secret. The dashboard token is the one this test holds.
            with open(DATA_DIR + "/dashboard.token") as handle:
                admin_token = handle.read().strip()
            bodies = [status_resource, capabilities_resource, permissions_resource, audit_resource]
            record("no resource carries the dashboard token",
                   all(admin_token not in body for body in bodies), {"resources_checked": len(bodies)})

    passed = sum(1 for _, ok, _ in results if ok)
    print("\nSUMMARY %d/%d passed" % (passed, len(results)))
    if passed != len(results):
        print("FAILURES:")
        for name, ok, detail in results:
            if not ok:
                print(" -", name, detail)
    return 0 if passed == len(results) else 1


sys.exit(asyncio.run(main()))
