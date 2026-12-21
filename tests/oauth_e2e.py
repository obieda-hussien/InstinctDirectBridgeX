#!/usr/bin/env python3
"""End-to-end OAuth 2.1 PKCE check against a running bridge host with RequireOAuth=true.

Run: python3 oauth_e2e.py http://127.0.0.1:8802
"""
import base64
import hashlib
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request

BASE = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8802"
results = []


def record(name, ok, detail=""):
    results.append((name, ok, detail))
    print(("PASS " if ok else "FAIL ") + name + " :: " + str(detail)[:300])


def request(method, path, data=None, headers=None, form=False, follow=True):
    url = BASE + path
    body = None
    hdrs = dict(headers or {})
    if data is not None:
        if form:
            body = urllib.parse.urlencode(data).encode()
            hdrs["Content-Type"] = "application/x-www-form-urlencoded"
        else:
            body = json.dumps(data).encode()
            hdrs["Content-Type"] = "application/json"

    class NoRedirect(urllib.request.HTTPRedirectHandler):
        def redirect_request(self, req, fp, code, msg, hdrs, newurl):
            return None

    opener = urllib.request.build_opener() if follow else urllib.request.build_opener(NoRedirect)
    req = urllib.request.Request(url, data=body, headers=hdrs, method=method)
    try:
        with opener.open(req, timeout=15) as response:
            return response.status, dict(response.headers), response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, dict(error.headers), error.read().decode()


def main():
    status, _, body = request("GET", "/.well-known/oauth-authorization-server")
    meta = json.loads(body)
    record("authorization server metadata", status == 200 and "S256" in meta.get("code_challenge_methods_supported", []),
           {k: meta.get(k) for k in ("issuer", "token_endpoint", "code_challenge_methods_supported")})

    status, _, body = request("GET", "/.well-known/oauth-protected-resource")
    prm = json.loads(body)
    record("protected resource metadata", status == 200 and prm.get("authorization_servers"),
           {k: prm.get(k) for k in ("resource", "authorization_servers", "scopes_supported")})

    status, _, body = request("POST", "/oauth/register",
                              {"client_name": "e2e test client", "redirect_uris": ["http://127.0.0.1:9999/cb"]})
    client = json.loads(body)
    client_id = client.get("client_id")
    record("dynamic client registration", status == 200 and bool(client_id), client)

    verifier = base64.urlsafe_b64encode(os.urandom(48)).decode().rstrip("=")
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")

    # A POST that approves a request nobody was shown must not produce a code. This is the check that
    # fails the build if the consent page ever goes back to being decorative.
    status_forged, headers_forged, _ = request("POST", "/oauth/authorize", {
        "client_id": client_id,
        "redirect_uri": "http://127.0.0.1:9999/cb",
        "code_challenge": challenge,
        "code_challenge_method": "S256",
        "scope": "bridge",
        "state": "xyz",
        "decision": "approve",
    }, form=True, follow=False)
    forged_location = headers_forged.get("Location", "")
    forged_code = urllib.parse.parse_qs(urllib.parse.urlparse(forged_location).query).get("code", [None])[0]
    record("a forged approval produces no code", status_forged == 400 and forged_code is None,
           {"status": status_forged, "location": forged_location[:120]})

    status_bogus, headers_bogus, _ = request("POST", "/oauth/authorize", {
        "client_id": client_id,
        "redirect_uri": "http://127.0.0.1:9999/cb",
        "code_challenge": challenge,
        "code_challenge_method": "S256",
        "scope": "bridge",
        "state": "xyz",
        "decision": "approve",
        "consent": "0" * 48,
    }, form=True, follow=False)
    record("an invented consent nonce produces no code",
           status_bogus == 400 and "code=" not in headers_bogus.get("Location", ""),
           {"status": status_bogus})

    # The real flow: load the consent page, take the nonce it carries, and approve that request.
    status_page, _, page = request("GET",
        "/oauth/authorize?client_id=" + urllib.parse.quote(client_id) +
        "&redirect_uri=" + urllib.parse.quote("http://127.0.0.1:9999/cb") +
        "&code_challenge=" + urllib.parse.quote(challenge) +
        "&code_challenge_method=S256&scope=bridge&state=xyz")
    import re as _re
    found = _re.search(r'name="consent" value="([0-9a-f]+)"', page)
    consent = found.group(1) if found else None
    record("the consent page carries a nonce for this request", status_page == 200 and consent is not None, status_page)

    status, headers, body = request("POST", "/oauth/authorize", {
        "client_id": client_id,
        "redirect_uri": "http://127.0.0.1:9999/cb",
        "code_challenge": challenge,
        "code_challenge_method": "S256",
        "scope": "bridge",
        "state": "xyz",
        "decision": "approve",
        "consent": consent or "",
    }, form=True, follow=False)
    location = headers.get("Location", "")
    code = urllib.parse.parse_qs(urllib.parse.urlparse(location).query).get("code", [None])[0]
    record("authorization request returns a code", status in (302, 303) and code is not None,
           {"status": status, "location": location[:120]})

    status_replay, headers_replay, _ = request("POST", "/oauth/authorize", {
        "client_id": client_id,
        "redirect_uri": "http://127.0.0.1:9999/cb",
        "code_challenge": challenge,
        "code_challenge_method": "S256",
        "scope": "bridge",
        "state": "xyz",
        "decision": "approve",
        "consent": consent or "",
    }, form=True, follow=False)
    record("a consent nonce cannot be replayed",
           status_replay == 400 and "code=" not in headers_replay.get("Location", ""), {"status": status_replay})

    status_health, _, health_body = request("GET", "/health")
    record("health says only that the bridge is up",
           status_health == 200 and "device" not in health_body.lower() and "schema" not in health_body.lower()
           and "tools" not in health_body.lower(), health_body[:120])

    status, _, body = request("POST", "/oauth/token", {
        "grant_type": "authorization_code",
        "code": code,
        "client_id": client_id,
        "redirect_uri": "http://127.0.0.1:9999/cb",
        "code_verifier": verifier,
    }, form=True)
    tokens = json.loads(body)
    access = tokens.get("access_token")
    record("token exchange with correct verifier", status == 200 and bool(access),
           {"expires_in": tokens.get("expires_in"), "scope": tokens.get("scope")})

    status, _, body = request("POST", "/oauth/token", {
        "grant_type": "authorization_code",
        "code": code,
        "client_id": client_id,
        "redirect_uri": "http://127.0.0.1:9999/cb",
        "code_verifier": verifier,
    }, form=True)
    record("authorization code cannot be replayed", status == 400 and json.loads(body).get("error") == "code_already_used",
           json.loads(body))

    status, headers, body = request("POST", "/mcp", {
        "jsonrpc": "2.0", "id": 1, "method": "tools/list", "params": {}
    }, headers={"Accept": "application/json, text/event-stream"})
    record("MCP refuses an unauthenticated request", status == 401 and "resource_metadata" in headers.get("WWW-Authenticate", ""),
           {"status": status, "www-authenticate": headers.get("WWW-Authenticate", "")[:100]})

    status, _, body = request("POST", "/mcp", {
        "jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": {"name": "bridge.ping", "arguments": {}}
    }, headers={"Accept": "application/json, text/event-stream", "Authorization": "Bearer " + access})
    record("MCP accepts the bearer token", status == 200 and "pong" in body, body[:160].replace("\n", " "))

    status, _, body = request("POST", "/oauth/token", {
        "grant_type": "refresh_token",
        "refresh_token": tokens.get("refresh_token"),
        "client_id": client_id,
    }, form=True)
    rotated = json.loads(body)
    record("refresh token rotates", status == 200 and rotated.get("access_token") != access,
           {"new_access": bool(rotated.get("access_token"))})

    status, _, body = request("POST", "/oauth/revoke", {"token": rotated.get("access_token")}, form=True)
    status2, _, body2 = request("POST", "/mcp", {
        "jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {"name": "bridge.ping", "arguments": {}}
    }, headers={"Accept": "application/json, text/event-stream", "Authorization": "Bearer " + rotated.get("access_token")})
    record("revoked token is refused", status2 == 401, {"revoke_status": status, "mcp_status": status2})

    passed = sum(1 for _, ok, _ in results if ok)
    print("\nSUMMARY %d/%d passed" % (passed, len(results)))
    return 0 if passed == len(results) else 1


sys.exit(main())
