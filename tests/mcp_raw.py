#!/usr/bin/env python3
"""A raw HTTP MCP session for the test scripts that do not use the Python client.

Since 0.6.0 the MCP endpoint runs stateful, because a task that finishes after its own request ended can
only be pushed to the client that started it when the session survives the request. A stateful server
assigns `Mcp-Session-Id` at `initialize` and requires it on every later request; the MCP specification
requires clients to echo it. These scripts talk JSON-RPC by hand, so they do what a client library does:
initialize once, keep the header, send `notifications/initialized`, then call tools.

A request without the header after initialize is answered 400 by design, which is why this exists rather
than each script building its own headers.
"""
import json
import urllib.request

PROTOCOL_VERSION = "2025-11-25"


class RawSession:
    def __init__(self, base_url, token):
        self.url = base_url.rstrip("/") + "/mcp"
        self.token = token
        self.session_id = None

    def _headers(self):
        headers = {
            "Authorization": "Bearer " + self.token,
            "Content-Type": "application/json",
            "Accept": "application/json, text/event-stream",
        }
        if self.session_id:
            headers["Mcp-Session-Id"] = self.session_id
        return headers

    def _post(self, payload):
        body = json.dumps(payload).encode()
        request = urllib.request.Request(self.url, data=body, method="POST", headers=self._headers())
        with urllib.request.urlopen(request, timeout=60) as response:
            return response.headers.get("Mcp-Session-Id"), response.read().decode()

    def initialize(self):
        session_id, _ = self._post({
            "jsonrpc": "2.0", "id": 0, "method": "initialize",
            "params": {"protocolVersion": PROTOCOL_VERSION, "capabilities": {},
                       "clientInfo": {"name": "bridge-e2e", "version": "1"}},
        })
        if session_id:
            self.session_id = session_id
        # The spec's follow-up. A server may ignore it; sending it costs one request and keeps the
        # handshake honest rather than relying on the server being lenient.
        try:
            self._post({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        except Exception:
            pass
        return self.session_id

    def call(self, tool, arguments, request_id=1):
        if not self.session_id:
            self.initialize()
        _, raw = self._post({"jsonrpc": "2.0", "id": request_id, "method": "tools/call",
                             "params": {"name": tool, "arguments": arguments}})
        payload = None
        for line in raw.splitlines():
            if line.startswith("data:"):
                payload = line[5:].strip()
        envelope = json.loads(payload or raw)
        return envelope

    def tool_payload(self, tool, arguments, request_id=1):
        """The tool's own JSON, unwrapped from the MCP envelope."""
        envelope = self.call(tool, arguments, request_id)
        return json.loads(envelope["result"]["content"][0]["text"])
