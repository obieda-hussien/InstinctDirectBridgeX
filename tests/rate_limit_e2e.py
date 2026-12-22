#!/usr/bin/env python3
"""End-to-end checks for the two things that change when the bridge stops being loopback-only:
the rate limits refuse a flood, and the tunnel's origin port cannot reach the admin API.

Run against a fresh host:  python3 rate_limit_e2e.py <main-url> <origin-url>
  e.g. python3 rate_limit_e2e.py http://127.0.0.1:8802 http://127.0.0.1:8803
Exit code 0 only when every check passed.
"""
import json
import sys
import urllib.error
import urllib.parse
import urllib.request

MAIN = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8802"
ORIGIN = sys.argv[2] if len(sys.argv) > 2 else "http://127.0.0.1:8803"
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


def main():
    # 1. The origin port serves the client surface only.
    status, _, body = request("GET", ORIGIN + "/health")
    record("origin port serves /health", status == 200, status)

    status, _, body = request("GET", ORIGIN + "/admin/status", headers={"X-Bridge-Admin-Token": "irrelevant"})
    record("origin port refuses the admin API (404, not 401)", status == 404, str(status) + " " + body[:120])

    status, _, body = request("GET", ORIGIN + "/admin/tunnel", headers={"X-Bridge-Admin-Token": "irrelevant"})
    record("origin port refuses the tunnel controls", status == 404, str(status) + " " + body[:120])

    # Most of the OAuth surface is deliberately not mounted on the tunnel origin. Two things are: the
    # token endpoint, for the refresh_token grant only, so a paired client can renew itself (see
    # remote_refresh_e2e.py), and the discovery documents, because /mcp's 401 advertises the
    # resource-metadata URL and a client answered 404 at the address it was given cannot renew at all.
    # The consent page has no owner session behind it, so the remote path in is a pairing code.
    status, _, body = request("GET", ORIGIN + "/.well-known/oauth-protected-resource")
    record("the origin serves the document its own 401 points at",
           status == 200 and "authorization_servers" in body, str(status) + " " + body[:80])

    status, _, body = request("GET", ORIGIN + "/oauth/authorize")
    record("origin port still refuses the consent page", status == 404, status)

    status, _, body = request("GET", ORIGIN + "/health")
    record("origin port health describes nothing", status == 200 and body.strip() == '{"status":"ok"}', body[:80])

    # 2. Pairing is rate limited, and the refusal carries Retry-After.
    codes = []
    for _ in range(7):
        status, headers, body = request("POST", MAIN + "/pair", {"code": "000000000000000000"})
        codes.append((status, headers.get("Retry-After")))
    record("first pairing attempts are answered normally",
           all(c[0] in (400, 401, 403) for c in codes[:5]), codes[:5])
    limited = [c for c in codes if c[0] == 429]
    record("pairing is refused once the limit is passed", bool(limited), codes)
    record("the refusal carries Retry-After", bool(limited) and all(c[1] for c in limited), codes)

    status, _, body = request("POST", MAIN + "/pair", {"code": "000000000000000000"})
    record("the refusal body names the limit", status == 429 and "rate_limited" in body, str(status) + " " + body[:160])

    # 3. Registration and token are limited too, with their own buckets.
    register = [request("POST", MAIN + "/oauth/register",
                        {"redirect_uris": ["http://127.0.0.1:9/cb"], "client_name": "limit probe"})[0]
                for _ in range(13)]
    record("registration is rate limited", 429 in register, register)

    status, _, body = request("POST", MAIN + "/oauth/token", {"grant_type": "authorization_code"})
    record("a JSON body on the token endpoint is a 400, not a 500", status == 400, str(status) + " " + body[:120])

    token = [request("POST", MAIN + "/oauth/token",
                     {"grant_type": "authorization_code", "code": "nope", "client_id": "nope"},
                     form=True)[0]
             for _ in range(24)]
    record("token endpoint is rate limited", 429 in token, token)

    # 4. The admin API is still usable on the main port, so the limits did not lock out the dashboard.
    try:
        with open(sys.argv[3] if len(sys.argv) > 3 else "/dev/null", encoding="utf-8") as handle:
            admin_token = handle.read().strip()
    except OSError:
        admin_token = ""
    if admin_token:
        status, _, body = request("GET", MAIN + "/admin/status", headers={"X-Bridge-Admin-Token": admin_token})
        record("admin API still answers on the main port", status == 200, status)
        status, _, body = request("GET", MAIN + "/admin/tunnel", headers={"X-Bridge-Admin-Token": admin_token})
        record("tunnel status reports not running", status == 200 and json.loads(body).get("running") is False, body[:160])

    failed = [name for name, ok, _ in results if not ok]
    print("\n%d checks, %d failed" % (len(results), len(failed)))
    return 0 if not failed else 1


if __name__ == "__main__":
    sys.exit(main())
