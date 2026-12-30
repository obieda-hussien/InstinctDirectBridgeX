# What protects each endpoint now that loopback is not the whole story

Until v0.2.3-pre the bridge was only ever reachable from the machine it runs on, and that fact did a
lot of quiet work: it was the reason an unauthenticated `/health` was fine, the reason a flood of
requests could only come from the user's own machine, and the reason the dashboard token could be a
plain file on disk.

v0.2.4-pre adds an optional outbound tunnel (ngrok by default). When it is on, the client-facing endpoints below are on
the public internet. This page says, for every endpoint, what protects it in that state.

## The structural change

The tunnel does not point at the bridge's main listener. It points at a **second loopback listener**
on port 8788 that exists only as the tunnel's origin:

| Listener | Serves | Reachable from the internet |
| --- | --- | --- |
| `127.0.0.1:8787` | everything, including the admin API the dashboard uses | no |
| `127.0.0.1:8788` (tunnel origin) | `/mcp`, `/tools/call`, `/pair`, `/health`, `/install.md`, `/oauth/token` for the `refresh_token` grant only, and `/m` only when `mobile.enabled` is on | yes, while the tunnel is on (ngrok terminates TLS for the public side) |

A request to the public address is classified before it is believed: only the bridge's own
`{"status":"ok"}` counts as the machine being reachable. ngrok's edge answering with an `ERR_NGROK_...`
page, a 429 or a 402 is a refusal at the edge - the machine is not reachable, and if the agent is still
alive it is almost always the free plan's monthly ceiling (`Runtime/TunnelProbe.cs`, nine unit tests).

Anything else on the origin port answers `404`. So a public visitor cannot reach `/admin/*` at all,
even with the admin token, and the dashboard keeps its loopback-only assumption. The one route that was
added after the first release is `/oauth/token`, and only for the refresh grant - see the table. `tests/rate_limit_e2e.py`
asserts this against a running host: `/admin/status` on the origin port returns 404, not 401.

## Endpoints

| Endpoint | Reachable through the tunnel | What protects it |
| --- | --- | --- |
| `GET /health` | yes | Nothing but obscurity of the address, and it returns `{"status":"ok"}` and nothing else. The device name, schema version and tool count it used to return are gone: free reconnaissance for anyone who found the address. |
| `GET /install.md` | yes | The install guide, as a Markdown document. Static text, no secrets, no parameters: it is the same file that ships in the installer, served so an agent can fetch it without the owner copying it out of the repository. |
| `POST /mcp` | yes | Bearer access token from the OAuth flow (or a paired token), checked before any tool runs; per-tool authorization against the active permission profile; every call audited. Rate limited to 240 requests/minute per source. |
| `GET/POST /oauth/authorize` | **no** | Not mounted on the tunnel origin: 404 there. On loopback: a single-use consent nonce minted when the page is rendered, bound to every parameter of that request, 5 minute expiry, plus 10 requests/minute per source. |
| `POST /oauth/token` | **refresh grant only** | On the tunnel origin only `grant_type=refresh_token` is accepted; the authorization-code exchange and every other grant answer `400 unsupported_grant_type` there. That is what lets a paired client renew itself for the refresh token's 30-day life instead of needing the owner at the keyboard every hour. On both ports: rotating refresh token with reuse detection (presenting a spent one revokes the whole family), 20 requests/minute per source, 30 failures in a row locks that source out for 5 minutes. `tests/remote_refresh_e2e.py` drives all of it against a running host. |
| `POST /oauth/revoke` | **no** | Not mounted on the tunnel origin; on loopback it requires a valid token to revoke. |
| `POST /oauth/register` | **no** | Not mounted on the tunnel origin. On loopback it is free and stateless by design, so the only protection is the flood limit: 10/minute per source. |
| `POST /pair` | yes | A 72-bit single-use code that expires in 5 minutes and can only be issued from the dashboard (loopback + admin token). 5 attempts/minute per source; 10 failed redemptions locks that source out for 15 minutes. |
| `GET /m`, `GET /m/pair` (the page a QR opens), `GET /m/pair.js`, `POST /m/pair` (redeems a scanned code), `GET /m/pair/{code}`, `GET /m/state.json` (the sealed payload), `POST /m/statekey`, `GET /m/app.js`, `GET /m/manifest.webmanifest`, `GET /m/sw.js`, `GET /m/icon-192.png`, `GET /m/icon-512.png`, `GET /m/icon-maskable-512.png`, `GET /m/icon-180.png`, `POST /m/note`, `POST /m/steer`, `POST /m/start`, `POST /m/key`, `POST /m/approve/{id}`, `GET /m/push/key`, `POST /m/push` | **only when `mobile.enabled` is on**; 404 when it is off | The page a phone opens: it reads, and it answers what is waiting for it. `mobile.enabled` defaults to false, and while it is off the path is not mounted at all. From 1.6.0 the path is mapped either way and gated per request - while it is off every `/m/*` request answers 404, the same answer an unmapped path gives - so `POST /admin/mobile/enable` can turn it on without a restart; that route writes `Mobile.Enabled` into `bridge.config.json`, applies it to the running options, journals the change, and is the only way the page goes on. Turning it on also adds `/m` to the tunnel origin allow-list at the same moment, because that list is read live. The page is opened by an 8-character one-time code (10 minute life, single use, minted only from the dashboard), typed or scanned: the dashboard draws the code as a QR locally (QRCoder compiled into the dashboard, no image service and no network call) whose payload is `<origin>/m/pair#p=<code>`, and the code rides in the URL fragment, which a browser never sends to a server, so it reaches neither this bridge's request log nor the tunnel provider's. The scan page reads the fragment, clears it from the address bar with `history.replaceState` before it does anything else, and posts the code once to `POST /m/pair` in a JSON body which is exchanged for an HttpOnly, SameSite=Strict cookie scoped to `/m` and marked `Secure` whenever the browser is on https - including through the tunnel, where the provider terminates TLS and the hop into this process is plain loopback (reading only `Request.IsHttps` there left every tunnel-paired phone with a cookie the browser would send over plain http); the session token never appears in a URL, so it never reaches the tunnel provider's request log. **The page itself is a shell and its contents are sealed.** `GET /m` serves the same bytes to every phone: head, styles, an empty container and the script. The contents - device name, sessions, devices, the waiting request, the notes - are served by `GET /m/state.json` as an `ECDH-ES-256-GCM` envelope: an ephemeral P-256 key made per response, a shared secret derived against the phone's key-agreement key, HKDF-SHA256, and AES-256-GCM with the tag appended to the ciphertext. The phone registers that key through `POST /m/statekey`, which is bound to its session and takes only a point on P-256. There is **no plaintext variant**: a session that has not registered a key gets `409` and nothing else, because a fallback is the door a stolen cookie would use. So what the tunnel provider sees is a fixed shell, a public ephemeral key and a blob whose size is all it learns - it can still drop the traffic, which it could always do. The page decrypts in the browser and draws the server-rendered fragment it received; that fragment is the server's own escaped output and is authenticated by the AEAD, and the script asserts in tests that it has exactly one place where markup is written. The page reads bridge state, sessions, paired devices and the last actions, and it has four POSTs and no more: `POST /m/note` appends one line of text (500 characters, cut not refused) to a note queue a session may read; `POST /m/key` registers a public signing key against that session; `POST /m/approve/{id}` answers one request that is already waiting, and only with a signature; `POST /m/pair` redeems a scanned code. It cannot stop, switch or start anything, and it cannot create a request. Every mobile response carries `Content-Security-Policy: default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; img-src 'self'; manifest-src 'self'; worker-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'`, with `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer` and `X-Frame-Options: DENY`. The page installs on a phone home screen: a manifest with `start_url` `/m` and `display: standalone`, two PNG icons, the iOS meta tags, and a service worker at `/m/sw.js` that exists only because a browser will not offer the install without one - it registers a fetch handler and caches nothing, so the page can never serve a stored copy of live state or outlive a revoked session. The page's only script is `/m/app.js`, served from this origin; there is no inline script, no `eval` and no third-party code, and tests pin both the policy and the absence of inline script. The note route is protected by the session cookie, by `SameSite=Strict` and by an Origin check that refuses a request naming another site, so a form on some other page cannot leave a note here. An approval is the one route on this page that can change what happens on the machine, and it is the
only one that does not trust the cookie: `POST /m/approve/{id}` carries a decision and an ECDSA P-256
signature over `id.nonce.decision`, made by a key the phone generated with `extractable: false` and
registered through `POST /m/key`. The bridge holds only the public half, the request must still be pending,
and the nonce binds the answer to that one request, so a captured signature cannot be replayed onto another
and a stolen cookie cannot approve anything. A refused or expired request is reported back to the caller
once ("the owner declined this call", "the owner did not answer this call in time") instead of being asked
again silently. Notes are read back by the `notes.read` MCP tool: no parameters, at most 20 per call, marks them read, catalogued as a read so it sits in the standard profile and not behind elevation. Each phone's session expires on its own and every session is revoked from the dashboard in one press. When the page is reached through the tunnel (`context.Connection.LocalPort == Tunnel.OriginPort`) it shows less: a waiting request's target is reduced to the file name, remote addresses are replaced with "hidden over the tunnel", and journal details (which name a path or a command line) are dropped. On loopback the owner sees the whole value. The tunnel provider terminates TLS for the public side, so this is what keeps a path and a user name out of its logs. There is no shared mobile token any more: one file with one token was a second answer to 'who may open this page', and it is gone. **A phone session is bound to a device and it ends.** From 1.4.0 a paired phone holds two cookies: the session token and a device cookie, both `HttpOnly`, `SameSite=Strict`, scoped to `/`, and named with the `__Host-` prefix (`__Host-bridge_mobile`, `__Host-bridge_mobile_device`) whenever the browser is on https, which forbids a sibling subdomain from setting or overwriting them; on plain loopback they keep the plain names so a local `http://127.0.0.1` test still works. The device cookie is minted at pairing and bound into the session record, and a request that carries the session token without it is not a session at all - the token alone is no longer enough to read the page. A session lives 12 hours from its last use, not 30 days from pairing, and every accepted request slides it forward and rotates the token, writing the new cookie in the same answer, so a captured cookie is good until the real phone next polls (the page polls every few seconds) and then it is stale. `POST /admin/sessions/signout-all` - and the 'Sign out every phone' button in the dashboard - revokes every mobile session at once for the case where the phone is lost rather than merely idle. |
| `POST /tools/call` | yes | A plain-HTTP way to call one tool, for agents that cannot speak MCP. It is a proxy, not a second dispatcher: the body becomes the same JSON-RPC that `/mcp` would receive and is forwarded there in-process with the caller's own bearer token, so the token check, the permission profile, the elevation switch, the confirmation gate and the journal are one path. A denial here is the same denial, for the same reason. Bearer access token required; rate limited with `/mcp` (same bucket, 240/minute per source) and capped at a 1 MB body, refused with `413` before it is read. `tests/http_tools_e2e.py` asserts that a call refused over `/mcp` is refused here for the same reason. |
| `GET /v1/tools`, `POST /v1/tools/call` | **no by default**; yes only when `Security.PublishOpenAiDoor` is on | The same registry in the shape an OpenAI function-calling client reads: the definitions come from the server's own `tools/list`, and the call is forwarded to `/mcp` in-process with the caller's own bearer token, so the token check, the profile, the elevation switch, the confirmation gate and the journal are one path - the same denial for the same reason. Bearer token required; `401` without one; the same rate-limit bucket as `/mcp`; a 1 MB body cap refused with `413` before it is read. The two routes are off the tunnel origin's allow-list until the owner publishes them, and a test fails if they are added without that setting - publishing is a decision, not a side effect. Every call carries a `door` label into the journal (`openai`, `cli`, `http`, `mcp`) so an incident can tell which door was used. |
| `GET /.well-known/oauth-*` | **no** | Not mounted on the tunnel origin. On loopback they describe where to authenticate; no secrets. |
| `/admin/*` (status, connections, permissions, tasks, log, network, pairing, profile, elevation, confirmations, confirmation-switch, progress, omni/status, omni/peers, omni/peers/approve, omni/peers/reject, tunnel, tunnel/start, tunnel/stop, tunnel/token, tunnel/token/clear, tunnel/hostname, tunnel/hostname/clear, tunnel/agent/download, health) | **no** | Not mounted on the tunnel origin port at all (404). On the loopback port: `X-Bridge-Admin-Token`, a 64-hex per-install secret in a user-only file, plus 120 requests/minute per source. The tunnel controls and the owner's answers to the confirmation gate are here, so only something running as the owner on this machine can switch the tunnel on or approve a delete. |

## Every route on the public origin, and what bounds it

The table above says what protects each route. This one says what bounds it, because a route can be
perfectly authorized and still be a way to make the bridge do expensive work for free. It is the audit that
follows the surface list in `TunnelOriginAllowList`: one row per path, and a path that is not here is not
on the internet-facing origin.

| Route | Rate limit | Body cap | Notes |
| --- | --- | --- | --- |
| `GET /health` | none | n/a | Returns `{"status":"ok"}` and nothing else. There is nothing to read and nothing to spend. |
| `GET /install.md` | none | n/a | A static Markdown file that ships in the installer. No parameters, no state. |
| `POST /pair` | 5/minute, 10 failures → 15 minutes | 16 KB | A pairing code and a client name. The cap is on the JSON reader the OAuth routes share. |
| `POST /mcp` | 240/minute | the server's own limit | Tool arguments can legitimately be large (a file write), so the cap here is the MCP server's, not ours. |
| `POST /tools/call` | 240/minute, the `/mcp` bucket | 1 MB | The plainer door to the same tools. It had **no** bucket and **no** cap until 1.2.0 while this document said it was limited with `/mcp`; both are real now, and a test pins the bucket. |
| `POST /oauth/token` | 20/minute, 30 failures → 5 minutes | 16 KB | A form, read by ASP.NET's form reader with its own limits. |
| `GET /m` and the rest of the phone surface (one `mobile` bucket) | 120/minute | 8 KB on every POST | Listed route by route in `MOBILE-SURFACE-REVIEW.md`; the POSTs are the note, the key, the approval and the scanned code. |

Two of those numbers were wrong in this document before 1.2.0 and are the reason the audit exists: the
`/tools/call` limit was claimed and not applied, and the phone page had no bucket at all until it got one.
Both were found by reading the code and the document side by side rather than by anything failing.

## The numbers, and why

Set in `src/Bridge.Mcp/Security/RateLimiter.cs` and configurable under `RateLimits` in
`bridge.config.json`.

| Bucket | Limit | Lockout | Reasoning |
| --- | --- | --- | --- |
| `/pair` | 5/minute | 10 failures → 15 minutes | A person pairs once per client. Ten failed redemptions in a row is a script, not a typo, and 15 minutes makes guessing a 72-bit code hopeless while a real user just waits. |
| `/m` and every other `/m/*` path that is not the page's own bytes (page, state, note, key, approve, pair) | 600/minute, one bucket named `mobile`, keyed per device cookie | none | The page polls while it is open and its approve route does one signature check per call, so the limit is generous; its job is to bound a flood from the internet, not to slow the owner down. Until 1.4.0 only the paths an explicit list named were counted; now anything under `/m` lands in the `mobile` bucket, and a test walks the paths one by one. |
| `/m/pair/{code}` | 20/minute | none (an 8-character code from a 32-symbol alphabet is 40 bits, and it dies on first use or in 10 minutes) | A phone types it once; 20 a minute leaves room for a typo and a reload, and the code's own life bounds the guessing far more than the rate does. |
| `/oauth/register` | 10/minute | none | Registration is free and stateless. The limit exists to stop a flood filling the database, not to protect a secret. |
| `/oauth/authorize` | 10/minute | 5 minutes after 10 failures | Loopback only, but a page that issues codes should not be free to hammer. |
| `/oauth/token` | 20/minute | 30 failures → 5 minutes | A client refreshes once an hour. 20 a minute leaves room for several clients and a reconnect storm, while a refresh loop per second is a bug or an attack. |
| `/admin/*` | 300/minute | none | The dashboard refreshes every 3 seconds: status, profile and tunnel every tick, the four lists every fifth tick, roughly 60 calls a minute per window. 300 leaves room for several windows and a person clicking, and still bounds a loopback flood. The first number here was 120, which one window plus a scripted probe exceeded; the Windows dashboard probe caught it. |
| `/mcp`, and `/tools/call` with it | 240/minute | none | A tool call takes tens of milliseconds; 4 a second sustained is a busy assistant. The cap stops one source exhausting the connection slots. `/tools/call` is the same tools through a plainer door, so it is the same bucket: before 1.2.0 it fell through to no limit at all while this table said otherwise. |

Sources are counted per address. Behind the tunnel every connection arrives from the tunnel client on
loopback, so the real address comes from a forwarded header: `X-Forwarded-For` first (what ngrok sets),
then `CF-Connecting-IP`, then `X-Real-IP`. They are only believed when the connection really is loopback
and the tunnel is actually running, so a local client cannot pick its own bucket by lying. The first
version read only `CF-Connecting-IP`, which ngrok does not send: every tunnel visitor collapsed into one
bucket, and ten bad pairing attempts by one stranger would have locked pairing out for everyone.

Refusals are `429` with `Retry-After` in seconds, and a JSON body naming the bucket. Windows are one
minute, fixed, per source, and dropped after 5 minutes of silence so a scan cannot grow the table.

## TLS, and why nothing skips verification

The bridge generates its own certificate on first run, keeps the private key in the data directory, and
pins it by thumbprint in the dashboard. The tunnel agent is started with `--upstream-tls-verify` and
`--upstream-tls-verify-cas <bridge.crt>`, so the hop from the agent to the bridge is verified against
the bridge's own certificate. ngrok does not verify its upstream by default; that pair of flags is what
turns the default into verification. The public side is ngrok's certificate for the dev domain.

There is no `skip verification` option anywhere in this product: not for the dashboard, not for the
tunnel origin, not for the check that confirms a stopped tunnel's address no longer answers. That check sends `ngrok-skip-browser-warning` so ngrok's free-plan interstitial can never be read as an
answer, and it treats only a 2xx carrying the bridge's own `/health` JSON as "still up".

The dashboard shows the certificate thumbprint on the Internet Access tab, next to the public address.

## The kill switch

Four paths, in order of how likely they are to be needed:

1. **Dashboard toggle.** `POST /admin/tunnel/stop` kills the client's process tree, waits for the exit,
   and then requests the public address. With a fixed dev domain the hostname keeps resolving after the
   agent stops, so the test is not "does the name answer" but "does the bridge answer there". If it
   does, the call returns `500` and the window says the stop was **not** confirmed, names the likely
   cause (another ngrok session on the same account), and tells the user to treat the machine as
   exposed.
2. **Host shutdown.** A hosted service stops the tunnel on every shutdown the host can observe: normal
   exit, service stop, Ctrl+C, an exception that reaches the host.
3. **Crash.** The tunnel client is placed in a Windows job object with `KILL_ON_JOB_CLOSE`. If the bridge
   dies for any reason - crash, Task Manager, power loss - the kernel terminates the client because our
   code no longer can.
4. **Uninstall.** The uninstaller stops the bridge and then the tunnel client before deleting files.

## The OAuth consent page: why it is not exposed

The browser flow registers a client, renders a consent page and issues a code. Until this build the POST
that approved a request accepted `decision=approve` from anyone: no session, no CSRF token, no proof that
a person had seen the page. With dynamic registration open that was a complete bypass - register,
approve, exchange, and hold a working bearer token without touching the machine. Found in review; fixed
two ways:

1. The consent page carries a nonce minted for that exact request, bound to every parameter, single use,
   expiring in 5 minutes. A POST without it, with an invented one, or with different parameters is
   refused with 400 before any code exists.
2. The whole OAuth surface is no longer mounted on the tunnel origin. Even with the nonce, a consent page
   with no owner session behind it is not a gate worth exposing. The remote path is a pairing code.

## What is still not protected

Stated plainly, because it is the honest half of the table:

- The OAuth browser flow is local only for now. Remote clients pair with a code from the dashboard.
- Anyone who obtains a valid access token can use the bridge from the internet. The token is the
  boundary; the tunnel does not add a second one.
- The public address is fixed for the account, so it is not a secret at all: the same string every time,
  visible in ngrok's logs. Anyone who learns it can attempt requests; the bearer token is the only thing
  between that address and the tools.
- The permission profile still decides what a token can do. Standard profile over a tunnel is the same
  authority as Standard profile on the machine.
- Nothing here stops the user from leaving the tunnel on. The dashboard says so loudly, and that is the
  design: visible, one click off, not silently self-expiring.
- Usage is metered by ngrok, not by us: 20,000 HTTP requests and 1 GB out per month on the free plan.
  Reading usage needs an API key with more scope than the agent token, so the tab shows no counter it
  cannot verify, and says so.

## The read-only mobile page (off by default)

`/m` is a page a phone can open to see what the bridge is doing: version, uptime, listening address,
profile, tool count, tunnel state and public URL, OmniLink sidecar state, the last audit time, the recent
connection events, the last journal rows, and how many requests are waiting for the owner. It has no
approve button, no switch and no form: there is no POST route in it at all, so nothing on the page can
change anything.

It is the only route on the tunnel origin meant for a browser, so it is **off unless the owner turns it
on** (`Mobile.Enabled`, default `false`, `mobile.enabled` in the config file or `BRIDGE_Mobile__Enabled=true` (the binder takes `true`, not `1`)
in the environment). While it is off the path is not mounted: `/m` answers 404 on the loopback listener
and on the origin, the same as any other unknown path. `tests/Bridge.Tests/MobilePageTests.cs` asserts
that, and asserts that turning it on adds exactly one route - the list itself lives in
`src/Bridge.Mcp/Security/TunnelOriginAllowList.cs` and a test pins it, so a route cannot appear on the
public origin without someone updating that list on purpose.

What protects it:

| | |
| --- | --- |
| The link | `/m/<token>`, 32 random bytes, base64url |
| The token | its own, not the dashboard's; kept in `mobile.token` in the data directory |
| Lifetime | `Mobile.TokenLifetimeDays` (30 by default); an expired token opens nothing |
| Revoking | regenerating it from the dashboard invalidates the old link at once |
| The cookie | `HttpOnly`, `SameSite=Strict`, `Path=/m`, `Secure` when the request arrived over TLS |
| Comparison | constant time, so a wrong token cannot be found one character at a time |
| Rate limiting | the same `RateLimitMiddleware` every other route passes through |
| Cache | `no-store` on the page |

The token arrives once in the path, becomes a cookie, and the page redirects to `/m` so it does not stay
in the address bar, a screenshot or a shared tab. The dashboard is the only place the link is printed,
and it is loopback-only and gated by the dashboard token.

What it deliberately does not show: any token, any tool argument, any file path outside the install
directory, the capability list, or the fingerprint of the OmniLink peer. Every field is HTML-encoded
before it is printed, because a device name and a journal detail are text that came from somewhere else.

## Standing grants

`GET/POST /admin/grants`, `POST /admin/grants/{id}/revoke` on the loopback admin surface. A grant names one tool and one target, expires within four hours, never covers a delete or a command, and every use writes a journal row.
