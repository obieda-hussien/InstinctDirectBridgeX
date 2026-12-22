#!/usr/bin/env python3
"""A paired client has to renew itself without the owner at the keyboard.

This is the check that was missing: pairing issued a refresh token, but the token endpoint was not
reachable on the tunnel origin at all, so the only way to renew was a fresh one-time code - which
needs a person sitting at the machine. Everything below runs against the ORIGIN port, because that is
the port the internet reaches.

Run against a fresh host:  python3 remote_refresh_e2e.py <main-url> <origin-url> <dashboard-token-file>
  e.g. python3 remote_refresh_e2e.py http://127.0.0.1:8802 http://127.0.0.1:8803 /tmp/data/dashboard.token
Exit code 0 only when every check passed.
"""
import json
import sys
import urllib.error
import urllib.parse
import urllib.request

MAIN = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8802"
ORIGIN = sys.argv[2] if len(sys.argv) > 2 else "http://127.0.0.1:8803"
TOKEN_FILE = sys.argv[3] if len(sys.argv) > 3 else "/dev/null"
results = []


def record(name, ok, detail=""):
    results.append((name, ok, detail))
    print(("PASS " if ok else "FAIL ") + name + " :: " + str(detail)[:300])


def request(method, url, data=None, headers=None, form=False):
    body = None
    hdrs = dict(headers or {})
    if data is not None:
        if form:
            body = urllib.parse.urlencode(data).encode()
            hdrs["Content-Type"] = "application/x-www-form-urlencoded"
        else:
            body = json.dumps(data).encode()
            hdrs["Content-Type"] = "application/json"
    req = urllib.request.Request(url, data=body, headers=hdrs, method=method)
    try:
        with urllib.request.urlopen(req, timeout=15) as response:
            return response.status, dict(response.headers), response.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, dict(error.headers), error.read().decode()
    except Exception as error:  # noqa: BLE001 - a dead port is a result, not a crash
        return 0, {}, repr(error)


def bearer(token):
    return {"Authorization": "Bearer " + token}


def main():
    try:
        with open(TOKEN_FILE, encoding="utf-8") as handle:
            admin_token = handle.read().strip()
    except OSError:
        admin_token = ""
    if not admin_token:
        print("FAIL no dashboard token: cannot issue a pairing code")
        return 1

    # 1. A pairing code, the same one the owner reads out of the dashboard.
    status, _, body = request("POST", MAIN + "/admin/pairing", {}, headers={"X-Bridge-Admin-Token": admin_token})
    code = ""
    try:
        code = json.loads(body).get("code") or ""
    except Exception:  # noqa: BLE001
        pass
    record("a pairing code can be issued", status == 200 and len(code) >= 8, str(status) + " " + body[:120])
    if not code:
        print("\n%d checks, %d failed" % (len(results), len(results)))
        return 1

    # 2. Pair over the origin port, which is what the internet reaches.
    status, _, body = request("POST", ORIGIN + "/pair", {"code": code, "client_name": "remote refresh probe"})
    first = {}
    try:
        first = json.loads(body)
    except Exception:  # noqa: BLE001
        pass
    if status == 429:
        print("the pairing limit is already tripped for this source: run this script before "
              "rate_limit_e2e.py, which deliberately trips the pairing lockout")
    record("pairing works on the tunnel origin", status == 200 and "access_token" in first, str(status) + " " + body[:160])
    record("the pair response names the client it issued the token to",
           bool(first.get("client_id")), str(first.get("client_id")))
    record("the pair response carries a refresh token", bool(first.get("refresh_token")), "present" if first.get("refresh_token") else "missing")

    client_id = first.get("client_id") or ""
    if not (first.get("access_token") and first.get("refresh_token") and client_id):
        print("\n%d checks, %d failed" % (len(results), len(results)))
        return 1

    # 3. The paired access token opens the MCP endpoint on the origin port.
    status, _, body = request("POST", ORIGIN + "/mcp", {}, headers=bearer(first["access_token"]))
    record("the paired access token is accepted on the tunnel origin", status != 401, str(status) + " " + body[:120])

    # 4. Renew it, on the origin port, with no human involved.
    status, _, body = request("POST", ORIGIN + "/oauth/token",
                              {"grant_type": "refresh_token", "refresh_token": first["refresh_token"],
                               "client_id": client_id}, form=True)
    second = {}
    try:
        second = json.loads(body)
    except Exception:  # noqa: BLE001
        pass
    record("a paired client can refresh on the tunnel origin", status == 200 and bool(second.get("access_token")),
           str(status) + " " + body[:160])
    record("the refreshed token is a new one",
           bool(second.get("access_token")) and second["access_token"] != first["access_token"], "rotated")
    record("the refresh response keeps the client id", second.get("client_id") == client_id, str(second.get("client_id")))
    record("the refresh response carries a new refresh token",
           bool(second.get("refresh_token")) and second["refresh_token"] != first["refresh_token"], "rotated")

    # 5. Replaying the spent refresh token kills the family, so the token the thief did not steal dies too.
    status, _, body = request("POST", ORIGIN + "/oauth/token",
                              {"grant_type": "refresh_token", "refresh_token": first["refresh_token"],
                               "client_id": client_id}, form=True)
    record("a replayed refresh token is refused", status == 400 and "token_revoked" in body, str(status) + " " + body[:160])
    if second.get("access_token"):
        status, _, body = request("POST", ORIGIN + "/mcp", {}, headers=bearer(second["access_token"]))
        record("reuse revokes the whole family, including the newest access token", status == 401,
               str(status) + " " + body[:120])
    if second.get("refresh_token"):
        status, _, body = request("POST", MAIN + "/oauth/token",
                                  {"grant_type": "refresh_token", "refresh_token": second["refresh_token"],
                                   "client_id": client_id}, form=True)
        record("the family stays dead on the loopback port too", status == 400 and "token_revoked" in body,
               str(status) + " " + body[:160])

    # 6. The origin port runs the refresh grant and nothing else from the token endpoint.
    status, _, body = request("POST", ORIGIN + "/oauth/token",
                              {"grant_type": "authorization_code", "code": "nope", "client_id": client_id}, form=True)
    record("the authorization-code grant is refused on the tunnel origin, and not with a 404",
           status == 400 and "unsupported_grant_type" in body, str(status) + " " + body[:160])

    status, _, body = request("POST", ORIGIN + "/oauth/token",
                              {"grant_type": "refresh_token", "refresh_token": "not-a-token", "client_id": client_id},
                              form=True)
    record("an invented refresh token is refused with invalid_grant",
           status == 400 and "invalid_grant" in body, str(status) + " " + body[:160])

    # 7. The rest of the OAuth surface stays off the origin port.
    status, _, body = request("GET", ORIGIN + "/.well-known/oauth-protected-resource")
    record("the discovery document the 401 advertises answers on the origin port", status == 200, status)

    status, _, body = request("GET", ORIGIN + "/oauth/authorize")
    record("the consent page is still 404 on the origin port", status == 404, status)

    failed = [name for name, ok, _ in results if not ok]
    print("\n%d checks, %d failed" % (len(results), len(failed)))
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main())
