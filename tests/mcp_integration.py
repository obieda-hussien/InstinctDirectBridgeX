#!/usr/bin/env python3
"""Live MCP integration test against a running bridge host.

Talks real Streamable HTTP to the bridge, lists tools and calls them.
Usage: python3 mcp_integration.py http://127.0.0.1:8799/mcp <workdir>
"""
import asyncio
import json
import sys

from mcp.client.session import ClientSession
from mcp.client.streamable_http import streamable_http_client

URL = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8799/mcp"
WORKDIR = sys.argv[2] if len(sys.argv) > 2 else "/tmp/bridge-mcp-work"
DATA_DIR = sys.argv[3] if len(sys.argv) > 3 else None

import urllib.request
import httpx2


def pair_with_bridge():
    """Pair the way a real client would: read the dashboard token, mint a pairing code, redeem it."""
    if not DATA_DIR:
        return None
    try:
        with open(DATA_DIR + "/dashboard.token") as handle:
            admin_token = handle.read().strip()
        base = URL.rsplit("/mcp", 1)[0]
        request = urllib.request.Request(base + "/admin/pairing", method="POST",
                                        headers={"X-Bridge-Admin-Token": admin_token})
        with urllib.request.urlopen(request, timeout=10) as response:
            code = json.loads(response.read().decode())["code"]
        body = json.dumps({"code": code, "client_name": "python integration test"}).encode()
        request = urllib.request.Request(base + "/pair", data=body, method="POST",
                                        headers={"Content-Type": "application/json"})
        with urllib.request.urlopen(request, timeout=10) as response:
            tokens = json.loads(response.read().decode())
        return tokens.get("access_token")
    except Exception as error:
        print("pairing failed: " + str(error))
        return None

results = []


def record(name, ok, detail):
    results.append((name, ok, detail))
    print(("PASS " if ok else "FAIL ") + name + " :: " + str(detail)[:400])


def payload(text):
    """Tools answer with a JSON envelope; unwrap it."""
    try:
        return json.loads(text)
    except Exception:
        return {"ok": False, "raw": text[:400]}


COVERAGE = {}


async def call(session, tool, args=None):
    res = await session.call_tool(tool, args or {})
    text = ""
    for block in res.content:
        if getattr(block, "type", "") == "text":
            text += block.text
    result = payload(text)
    # Record what was actually exercised so the tool matrix is generated from evidence, not claims.
    entry = COVERAGE.setdefault(tool, {"calls": 0, "ok": 0, "errors": []})
    entry["calls"] += 1
    if result.get("ok") is True:
        entry["ok"] += 1
    else:
        entry["errors"].append((result.get("error") or {}).get("code", "unknown"))
    return result


async def main():
    access_token = pair_with_bridge()
    record("pairing issues a bearer token", bool(access_token), "token acquired" if access_token else "no token")
    headers = {"Authorization": "Bearer " + access_token} if access_token else {}
    http_client = httpx2.AsyncClient(headers=headers)
    async with streamable_http_client(URL, http_client=http_client) as streams:
        read, write = streams[0], streams[1]
        async with ClientSession(read, write, read_timeout_seconds=120) as session:
            init = await session.initialize()
            print("protocol:", init.protocol_version, "server:", init.server_info.name, init.server_info.version)

            listed = await session.list_tools()
            names = sorted(t.name for t in listed.tools)
            record("tools/list", len(names) >= 61, str(len(names)) + " tools: " + ", ".join(names[:8]) + " ...")

            expected = [
                "bridge.status", "bridge.ping", "bridge.capabilities", "bridge.health", "bridge.audit_tail",
                "system.info", "system.drives", "system.network_adapters", "system.env_get", "system.env_set",
                "system.env_set_machine", "system.services", "system.local_time",
                "shell.run", "shell.run_elevated",
                "filesystem.list_directory", "filesystem.stat", "filesystem.read_text", "filesystem.read_base64",
                "filesystem.write_text", "filesystem.write_base64", "filesystem.copy", "filesystem.move",
                "filesystem.delete", "filesystem.create_directory", "filesystem.search", "filesystem.hash",
                "filesystem.tail",
                "process.list", "process.details", "process.start", "process.start_elevated", "process.kill",
                "process.wait",
                "desktop.list_screens", "desktop.screenshot", "desktop.screenshot_window", "desktop.list_windows",
                "desktop.window", "desktop.foreground_window", "desktop.activate_window", "desktop.set_window_state",
                "desktop.move_window", "desktop.move_mouse", "desktop.click", "desktop.scroll", "desktop.type_text",
                "desktop.send_keys", "desktop.clipboard_get", "desktop.clipboard_set", "desktop.uia_find",
                "desktop.uia_action",
                "applications.list_installed", "applications.list_start_menu", "applications.launch",
                "network.diagnose", "network.public_ip", "network.gateway", "network.port_map_add",
                "network.port_map_remove", "network.firewall",
            ]
            missing = [e for e in expected if e not in names]
            record("catalog completeness", not missing, "missing=" + str(missing))

            ping = await call(session, "bridge.ping")
            record("bridge.ping", ping.get("ok") is True and ping["data"]["message"] == "pong", ping)

            status = await call(session, "bridge.status")
            record("bridge.status", status.get("ok") is True and status["data"]["tools_total"] >= 61,
                   {"version": status.get("data", {}).get("bridge_version"),
                    "tools": status.get("data", {}).get("tools_total"),
                    "profile": status.get("data", {}).get("active_profile")})

            info = await call(session, "system.info")
            record("system.info", info.get("ok") is True, {"os": info.get("data", {}).get("osDescription"),
                                                          "cpus": info.get("data", {}).get("processorCount"),
                                                          "mem": info.get("data", {}).get("totalMemoryBytes")})

            shell = await call(session, "shell.run", {"command": "echo hello-from-shell && echo oops 1>&2", "timeout_seconds": 20})
            ok = shell.get("ok") and shell["data"]["exit_code"] == 0 and "hello-from-shell" in shell["data"]["stdout"] \
                 and "oops" in shell["data"]["stderr"]
            record("shell.run", ok, {"exit": shell.get("data", {}).get("exit_code"),
                                     "stdout": shell.get("data", {}).get("stdout"),
                                     "stderr": shell.get("data", {}).get("stderr")})

            timeout_probe = await call(session, "shell.run", {"command": "sleep 30", "timeout_seconds": 2})
            record("shell.run timeout kills process",
                   timeout_probe.get("ok") and timeout_probe["data"]["timed_out"] is True,
                   {"timed_out": timeout_probe.get("data", {}).get("timed_out"),
                    "duration_ms": timeout_probe.get("data", {}).get("duration_ms")})

            target = WORKDIR + "/nested/dir/probe.txt"
            written = await call(session, "filesystem.write_text", {"path": target, "content": "line1\nline2\nline3\n"})
            record("filesystem.write_text", written.get("ok") is True, written.get("data"))

            read_back = await call(session, "filesystem.read_text", {"path": target})
            record("filesystem.read_text", read_back.get("ok") is True and "line2" in read_back["data"]["content"],
                   {"bytes": read_back.get("data", {}).get("bytesRead"), "truncated": read_back.get("data", {}).get("truncated")})

            stat = await call(session, "filesystem.stat", {"path": target, "include_hash": True})
            record("filesystem.stat+hash", stat.get("ok") is True and len(stat["data"]["sha256"] or "") == 64,
                   {"size": stat.get("data", {}).get("size"), "sha256": (stat.get("data", {}).get("sha256") or "")[:16]})

            tail = await call(session, "filesystem.tail", {"path": target, "lines": 2})
            record("filesystem.tail", tail.get("ok") is True and tail["data"]["content"].strip().endswith("line3"),
                   tail.get("data", {}).get("content"))

            listing = await call(session, "filesystem.list_directory", {"path": WORKDIR, "recursive": True})
            record("filesystem.list_directory", listing.get("ok") is True and listing["data"]["count"] >= 2,
                   {"count": listing.get("data", {}).get("count")})

            search = await call(session, "filesystem.search", {"root": WORKDIR, "pattern": "*.txt"})
            record("filesystem.search", search.get("ok") is True and search["data"]["count"] >= 1,
                   {"count": search.get("data", {}).get("count")})

            missing_file = await call(session, "filesystem.read_text", {"path": WORKDIR + "/does-not-exist.txt"})
            record("filesystem error envelope",
                   missing_file.get("ok") is False and missing_file["error"]["code"] == "fs.not_found",
                   missing_file.get("error"))

            procs = await call(session, "process.list", {"max": 10})
            record("process.list", procs.get("ok") is True and procs["data"]["count"] > 0,
                   {"count": procs.get("data", {}).get("count")})

            self_pid = status.get("data", {}).get("process_id")
            if self_pid:
                kill_self = await call(session, "process.kill", {"pid": self_pid})
                record("process.kill refuses bridge host",
                       kill_self.get("ok") is False and kill_self["error"]["code"] == "process.self_kill",
                       kill_self.get("error"))
            else:
                record("process.kill refuses bridge host", False, "bridge host not found in process list")

            elevated = await call(session, "shell.run_elevated", {"command": "whoami"})
            record("shell.run_elevated blocked by authorization or reports unavailability",
                   elevated.get("ok") is False and elevated["error"]["code"] in
                   ("authorization.denied", "shell.elevation_unavailable"),
                   elevated.get("error"))

            caps = await call(session, "bridge.capabilities", {"category": "Filesystem"})
            record("bridge.capabilities filter",
                   caps.get("ok") is True and caps["data"]["count"] == 13, {"count": caps.get("data", {}).get("count")})

            health = await call(session, "bridge.health")
            record("bridge.health", health.get("ok") is True and health["data"]["healthy"] is True, health.get("data"))

            audit = await call(session, "bridge.audit_tail", {"limit": 5})
            record("bridge.audit_tail", audit.get("ok") is True and audit["data"]["count"] > 0,
                   {"count": audit.get("data", {}).get("count")})

            desktop_probe = await call(session, "desktop.list_screens")
            record("desktop tools degrade cleanly off Windows",
                   desktop_probe.get("ok") is False and desktop_probe["error"]["code"] == "desktop.unavailable",
                   desktop_probe.get("error"))

            apps_probe = await call(session, "applications.list_installed")
            record("applications tools degrade cleanly off Windows",
                   apps_probe.get("ok") is False and apps_probe["error"]["code"] == "applications.unavailable",
                   apps_probe.get("error"))

            keys = await call(session, "desktop.send_keys", {"chord": "ctrl+banana"})
            record("key chord validation runs before the engine",
                   keys.get("ok") is False and keys["error"]["code"] in ("desktop.unavailable", "desktop.unknown_key"),
                   keys.get("error"))

            diag = await call(session, "network.diagnose")
            record("network.diagnose", diag.get("ok") is True and "classification" in diag["data"],
                   {"classification": diag.get("data", {}).get("classification", {}).get("summary"),
                    "public_ipv4": diag.get("data", {}).get("publicIPv4"),
                    "gateway": diag.get("data", {}).get("defaultGateway"),
                    "upnp": diag.get("data", {}).get("upnpAvailable")})

            portmap = await call(session, "network.port_map_add", {"external_port": 8443, "internal_port": 8787})
            record("network.port_map_add is gated by config",
                   portmap.get("ok") is False and portmap["error"]["code"] == "network.upnp_disabled",
                   portmap.get("error"))

            firewall = await call(session, "network.firewall")
            record("network.firewall answers honestly off Windows",
                   firewall.get("ok") is True and firewall["data"]["platform"] == "non-windows",
                   firewall.get("data"))

            deleted = await call(session, "filesystem.delete", {"path": target})
            record("filesystem.delete", deleted.get("ok") is True and deleted["data"]["deleted"] is True,
                   deleted.get("data"))

    with open("/tmp/bridge-integration.json", "w") as handle:
        json.dump({"tools": COVERAGE, "checks": [{"name": n, "ok": ok} for n, ok, _ in results]}, handle, indent=1)

    passed = sum(1 for _, ok, _ in results if ok)
    print("\nSUMMARY %d/%d passed" % (passed, len(results)))
    if passed != len(results):
        print("FAILURES:")
        for name, ok, detail in results:
            if not ok:
                print(" -", name, detail)
    return 0 if passed == len(results) else 1


sys.exit(asyncio.run(main()))
