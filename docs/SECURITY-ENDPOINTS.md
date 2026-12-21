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
| `127.0.0.1:8788` (tunnel origin) | `/mcp`, `/oauth/*`, `/.well-known/*`, `/pair`, `/health` only | yes, while the tunnel is on (ngrok terminates TLS for the public side) |

Anything else on the origin port answers `404`. So a public visitor cannot reach `/admin/*` at all,
even with the admin token, and the dashboard keeps its loopback-only assumption. `tests/rate_limit_e2e.py`
asserts this against a running host: `/admin/status` on the origin port returns 404, not 401.

## Endpoints

| Endpoint | Reachable through the tunnel | What protects it |
| --- | --- | --- |
| `GET /health` | yes | Nothing but obscurity of the address: it returns status, device name, schema version and tool count. No token, no user data, no configuration. It is here so a client can tell "up" from "wrong address". |
| `POST /mcp` | yes | Bearer access token from the OAuth flow (or a paired token), checked before any tool runs; per-tool authorization against the active permission profile; every call audited. Rate limited to 240 requests/minute per source. |
| `GET/POST /oauth/authorize` | yes | A browser flow that requires a human to approve on the machine: the consent page is rendered locally and the redirect must match a registered client. Rate limited with the token bucket's shared source accounting. |
| `POST /oauth/token` | yes | Client id + PKCE verifier + single-use code or rotating refresh token. 20 requests/minute per source; 30 failures in a row locks that source out for 5 minutes. |
| `POST /oauth/revoke` | yes | Requires a valid token to revoke. |
| `POST /oauth/register` | yes | Free and stateless by design (dynamic client registration), so the only protection is the flood limit: 10/minute per source. A registered client still cannot do anything without a user-approved authorize step. |
| `POST /pair` | yes | A 72-bit single-use code that expires in 5 minutes and can only be issued from the dashboard (loopback + admin token). 5 attempts/minute per source; 10 failed redemptions locks that source out for 15 minutes. |
| `GET /.well-known/oauth-*` | yes | Public by design; they describe where to authenticate. No secrets. |
| `/admin/*` (status, connections, permissions, tasks, log, network, pairing, profile, tunnel, tunnel/start, tunnel/stop, tunnel/token, tunnel/token/clear, tunnel/agent/download, health) | **no** | Not mounted on the tunnel origin port at all (404). On the loopback port: `X-Bridge-Admin-Token`, a 64-hex per-install secret in a user-only file, plus 120 requests/minute per source. The tunnel controls are here, so only the dashboard can switch the tunnel on. |

## The numbers, and why

Set in `src/Bridge.Mcp/Security/RateLimiter.cs` and configurable under `RateLimits` in
`bridge.config.json`.

| Bucket | Limit | Lockout | Reasoning |
| --- | --- | --- | --- |
| `/pair` | 5/minute | 10 failures → 15 minutes | A person pairs once per client. Ten failed redemptions in a row is a script, not a typo, and 15 minutes makes guessing a 72-bit code hopeless while a real user just waits. |
| `/oauth/register` | 10/minute | none | Registration is free and stateless. The limit exists to stop a flood filling the database, not to protect a secret. |
| `/oauth/token` | 20/minute | 30 failures → 5 minutes | A client refreshes once an hour. 20 a minute leaves room for several clients and a reconnect storm, while a refresh loop per second is a bug or an attack. |
| `/admin/*` | 300/minute | none | The dashboard refreshes every 3 seconds: status, profile and tunnel every tick, the four lists every fifth tick, roughly 60 calls a minute per window. 300 leaves room for several windows and a person clicking, and still bounds a loopback flood. The first number here was 120, which one window plus a scripted probe exceeded; the Windows dashboard probe caught it. |
| `/mcp` | 240/minute | none | A tool call takes tens of milliseconds; 4 a second sustained is a busy assistant. The cap stops one source exhausting the connection slots. |

Sources are counted per address. Behind the tunnel every connection arrives from the tunnel client on
loopback, so the real address comes from `CF-Connecting-IP`, and that header is only believed when the
connection really is loopback and the tunnel is running. A direct loopback client cannot pick its own
bucket by lying about its address.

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

## What is still not protected

Stated plainly, because it is the honest half of the table:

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
