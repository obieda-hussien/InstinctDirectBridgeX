#!/usr/bin/env python3
"""Can a paired client stay connected from outside, without the owner at the keyboard?

This is the question that cost a real agent its session tonight: the access token expired while the
machine was asleep, the refresh attempt went to the tunnel origin, and every route it needed answered
404 there. A bridge that cannot be renewed from outside is a bridge that dies every hour.

Everything here happens on the tunnel-origin port - the one the internet reaches - not on loopback:

1. The two discovery documents the 401 advertises answer there.
2. The token endpoint answers there, refuses the authorization-code grant, and accepts a refresh token.
3. A rotated refresh token works and a replayed one kills the family (reuse detection).
4. The admin API still answers 404 there, because widening the origin must not widen that.

Usage: python3 oauth_origin_e2e.py <origin-base-url> <dashboard-token-file>
"""
import json
import sys
import urllib.error
import urllib.parse
import urllib.request

ORIGIN = sys.argv[1] if len(sys.argv) > 1 else "https://127.0.0.1:8853"
TOKEN_FILE = sys.argv[2] if len(sys.argv) > 2 else "/dev/null"
LOOPBACK = sys.argv[3] if len(sys.argv) > 3 else ORIGIN
CONTEXT = None

results = []


def record(name, ok, detail=""):
    results.append((name, bool(ok), detail))
    print(("PASS " if ok else "FAIL ") + name + " :: " + str(detail)[:300])


def request(method, base, path, body=None, headers=None, form=False):
    data = None
    merged = dict(headers or {})
    if body is not None:
        if form:
            data = urllib.parse.urlencode(body).encode()
            merged["Content-Type"] = "application/x-www-form-urlencoded"
        else:
            data = json.dumps(body).encode()
            merged["Content-Type"] = "application/json"
    req = urllib.request.Request(base + path, data=data, method=method, headers=merged)
    try:
        with urllib.request.urlopen(req, timeout=30, context=CONTEXT) as response:
            return response.status, dict(response.headers), response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, dict(error.headers), error.read().decode()


def main():
    with open(TOKEN_FILE) as handle:
        admin = handle.read().strip()

    # Pair on loopback, the way the owner does: the dashboard mints the code.
    status, _, body = request("POST", LOOPBACK, "/admin/pairing", {}, {"X-Bridge-Admin-Token": admin})
    record("the dashboard can mint a pairing code", status == 200, {"status": status})
    code = json.loads(body)["code"]
    status, _, body = request("POST", LOOPBACK, "/pair", {"code": code, "client_name": "origin refresh e2e"})
    tokens = json.loads(body) if status == 200 else {}
    record("pairing returns an access and a refresh token",
           bool(tokens.get("access_token")) and bool(tokens.get("refresh_token")),
           {"status": status, "expires_in": tokens.get("expires_in")})

    # 1. The discovery documents, on the port the internet reaches.
    status, _, body = request("GET", ORIGIN, "/.well-known/oauth-protected-resource")
    document = json.loads(body) if status == 200 else {}
    record("the resource metadata document answers on the tunnel origin",
           status == 200 and bool(document.get("resource")) and bool(document.get("authorization_servers")),
           {"status": status, "resource": document.get("resource")})

    status, _, body = request("GET", ORIGIN, "/.well-known/oauth-authorization-server")
    server = json.loads(body) if status == 200 else {}
    record("the authorization server document answers on the tunnel origin",
           status == 200 and bool(server.get("token_endpoint")),
           {"status": status, "token_endpoint": server.get("token_endpoint")})

    # 2. The token endpoint: present, and honest about what it will not do from outside.
    status, _, body = request("POST", ORIGIN, "/oauth/token",
                              {"grant_type": "authorization_code", "code": "x", "client_id": "y",
                               "redirect_uri": "http://127.0.0.1/cb", "code_verifier": "z"}, form=True)
    record("the authorization-code grant is refused on the tunnel origin",
           status in (400, 401) and "unsupported_grant_type" in body, {"status": status, "body": body[:120]})

    # A JSON body is refused, and the refusal names the content type it wanted. That one sentence is the
    # difference between a client author fixing it in a minute and guessing at the only door they have.
    status, _, body = request("POST", ORIGIN, "/oauth/token",
                              {"grant_type": "refresh_token", "refresh_token": tokens.get("refresh_token", "")})
    record("a JSON body is refused, and the error names the content type it wanted",
           status == 400 and "x-www-form-urlencoded" in body, {"status": status, "body": body[:200]})

    # 3. The refresh, from outside, with no owner at the keyboard.
    status, _, body = request("POST", ORIGIN, "/oauth/token",
                              {"grant_type": "refresh_token", "refresh_token": tokens.get("refresh_token", ""),
                               "client_id": tokens.get("client_id", "")}, form=True)
    refreshed = json.loads(body) if status == 200 else {}
    record("a refresh token renews the session on the tunnel origin",
           status == 200 and bool(refreshed.get("access_token")) and refreshed.get("refresh_token") != tokens.get("refresh_token"),
           {"status": status, "rotated": refreshed.get("refresh_token") != tokens.get("refresh_token")})

    status, _, body = request("POST", ORIGIN, "/mcp",
                              {"jsonrpc": "2.0", "id": 1, "method": "initialize",
                               "params": {"protocolVersion": "2025-11-25", "capabilities": {},
                                          "clientInfo": {"name": "origin-refresh-e2e", "version": "1"}}},
                              {"Authorization": "Bearer " + refreshed.get("access_token", ""),
                               "Accept": "application/json, text/event-stream"})
    record("the renewed token works against /mcp on the origin", status == 200, {"status": status})

    # A replayed refresh token is not a second session: the family dies.
    status, _, body = request("POST", ORIGIN, "/oauth/token",
                              {"grant_type": "refresh_token", "refresh_token": tokens.get("refresh_token", ""),
                               "client_id": tokens.get("client_id", "")}, form=True)
    record("a replayed refresh token is refused", status in (400, 401) and "token_revoked" in body,
           {"status": status, "body": body[:120]})

    status, _, body = request("POST", ORIGIN, "/oauth/token",
                              {"grant_type": "refresh_token", "refresh_token": refreshed.get("refresh_token", ""),
                               "client_id": tokens.get("client_id", "")}, form=True)
    record("and the rotated one dies with it, which is the point of reuse detection",
           status in (400, 401), {"status": status, "body": body[:120]})

    # 4. Widening the origin for renewal must not widen the admin API.
    status, _, _ = request("GET", ORIGIN, "/admin/status", headers={"X-Bridge-Admin-Token": admin})
    record("the admin API still answers 404 on the tunnel origin", status == 404, {"status": status})
    status, _, _ = request("GET", ORIGIN, "/admin/pairing")
    record("pairing management is not reachable on the tunnel origin", status == 404, {"status": status})

    passed = sum(1 for _, ok, _ in results if ok)
    print("\nSUMMARY %d/%d passed" % (passed, len(results)))
    if passed != len(results):
        print("FAILURES:")
        for name, ok, detail in results:
            if not ok:
                print(" -", name, detail)
    return 0 if passed == len(results) else 1


sys.exit(main())
