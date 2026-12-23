# Mission control on a phone - the plan, and the one question that decides it

Status: partly built. Written 2026-12-23 against `feature/omni-o3`.

Shipped in 1.4.0, from the **See** row only: the live progress projection (`GET /admin/progress`, and a
"What it is doing" section on the page that shows task, step and the last sanitized journal lines, never a
path or a token), and the waiting-confirmation list (persisted `confirmation_request` table,
`GET /admin/confirmations`, a section with a counter on the page, and a read-only
`bridge.pending_confirmations` MCP tool). The phone still cannot approve, route or start anything from a
button of its own: **Steer** beyond the note box and **Approve** from the phone stay unbuilt until the owner
decides the confirmation gate for new write paths, and the session hardening that landed in 1.4.0 (device
binding, 12-hour sliding life, rotation, revoke-all) is the groundwork that decision needs.

The owner asked for the phone to become mission control: open the bridge from the phone, see the live
sessions and their progress, steer them, and approve what is waiting - instead of the page we ship today,
which reads and does nothing. This file is the smallest route to that, and the answer to the question
that has to be settled before any code: how the phone reaches the bridge.

## 1. How the phone reaches the bridge

Three candidates. The first two are the ones the owner named.

| Route | What it needs | What it costs | Verdict |
| --- | --- | --- | --- |
| **LAN only** (bridge listens on the local network) | a second listener bound to the LAN address, a certificate the phone will trust, mDNS or a typed IP | works only at home; a self-signed cert on a phone is a dead end (the phone refuses it, or the owner taps through a warning every time), and plain HTTP on a LAN sends the token in the clear to every device on the wifi | no for v1 |
| **The ngrok tunnel we already have** | one more route group on the tunnel origin, behind the existing allow-list and its test | the route is reachable from the internet, so its token is the whole security boundary | **yes**, with the rules in section 3 |
| A relay we run | a server, an account model, a second thing to keep alive | a new trust domain, a new bill, a new way to lose the user's data | no |

The tunnel wins because it is the only route that works when the owner is not at home, and it is already
the product's one public surface. The LAN answer fails the actual use case - a phone in the same room as
the laptop does not need mission control, and a phone across the city does.

## 2. What "mission control" means here, in three pieces

The dashboard is WPF and cannot run on a phone, so mission control is a mobile web surface that mirrors
the parts of the dashboard that matter on a phone, plus three actions. Smallest first:

- **See**: bridge state, the sessions that are running, each one's last action and how long ago, the
  count of requests waiting for the owner, and the last twenty journal rows.
- **Steer**: leave a note for a running session. Not a shell, not a new task: a short line the session
  reads on its next tool call, and the dashboard shows next to it.
- **Approve**: answer a request that is already waiting. Approve or deny that one request, by its id,
  with the nonce the bridge minted for it. The phone cannot create a request, cannot change a switch,
  cannot start or stop the tunnel, and cannot reach `/admin/*` at all.

## 3. The security boundary, and why the phone never holds the admin token

`X-Bridge-Admin-Token` is the key to every switch in the product, including the elevation gate and the
confirmation answers. It lives in a per-user file on the machine. A phone is the easiest device in
someone's life to lose, so the phone must never carry that token, and `/admin/*` must stay unmounted on
the tunnel origin. That is true today and stays true.

The phone gets its own credential instead:

- **Pairing once, with a code.** The dashboard already mints a one-time pairing code (`POST /admin/pairing`,
  5 minutes, single use, 10 failures locks pairing for 15 minutes). The phone types it once; the bridge
  mints a *mobile session*: a random 32-byte token, an expiry, a label ("Pixel 8"), stored like the
  existing `mobile.token` and revocable from the dashboard.
- **A cookie, not a URL.** The session token goes into an HttpOnly, SameSite=Strict, Secure cookie scoped
  to the mobile paths. The token is never in a URL, so it never lands in ngrok's request log or in the
  phone's browser history. (Today's read-only page puts its token in the path; that is a hardening item
  on its own, see 4a.)
- **One capability per route, checked server-side.** Each mobile route names the capability it needs
  (`read`, `steer`, `approve`), and the session record says which of those it has. Approve is the one
  that can be turned off on its own, so an owner who wants a dashboard in his pocket but no remote
  approvals can have exactly that.
- **An approval is bound to a request that already exists.** The bridge mints a nonce per pending request
  when the request is created. Approving requires the request id, the nonce, and a live session with the
  approve capability; the answer is accepted only while the request is still pending and inside its
  window. There is no path by which a phone message creates work.
- **Everything is in the journal.** Actor `mobile`, the session label, the request id, and the answer.
  The dashboard's Execution Log shows those rows exactly like a local approval, so "who approved this"
  has one answer in one place.
- **Rate limits and lockout.** The mobile group gets its own per-address limit, and N wrong nonces for one
  request locks that request's mobile answers for a few minutes. A guessed nonce cannot walk the space.
- **The allow-list test stays the gatekeeper.** Every route added here has to be added to
  `TunnelOriginAllowList` and to `MobilePageTests`' pinned list in the same commit, or the test fails. A
  route nobody decided to publish cannot appear on the public origin quietly.

What this does not defend against, and the owner should know it before approving: a stolen unlocked phone
with a live session can approve whatever is waiting, exactly as it could send a message as him. That is
why the session expires, why the dashboard can revoke it with one press, why approve is separable, and why
the phone never sees the admin token or the machine's own controls.

## 4. Phases, smallest working version first (Android)

**Phase 0 - the surface, read-only, still off by default.** The existing `/m` page grows into a real
read view: state, sessions, last actions, waiting count. No new route beyond `/m`. Ship this and the
owner can open it from his phone today by turning `mobile.enabled` on.

**Phase 0a - stop putting the token in a URL.** Replace `GET /m/{token}` with `GET /m/pair/{code}`: the
dashboard shows a short code, the phone types or scans it, the bridge exchanges it for the cookie. Same
capability, no secret in a URL, no token in ngrok's log. Small, self-contained, testable.

**Phase 1 - live progress.** `GET /m/state.json`, polled every two seconds, and the same shape the
dashboard reads from `/admin/status` minus everything the phone does not need (no tokens, no paths, no
certificate thumbprint). Polling first, server-sent events only if the poll proves too heavy.

**Phase 2 - steer.** `POST /m/note` with the session id and one line of text. Done: the note goes into a queue
(`MobileNoteStore`), the page renders a plain form under each session so it works with no script, and the
queue is drained by `MobileNoteStore.Pending` / `MarkRead`. Read back by `notes.read`: no parameters, returns at most 20 unread notes, marks them read, and its catalog
description says in words that these are the owner's notes and not commands. It is a read in the catalog,
so it sits in the standard profile and not behind elevation, and a test pins both facts.

**Phase 3 - approve.** An answer that is refused or expires must reach the session that asked, not only
the journal: a call left waiting on an approval that will never come is the same defect as a silent
failure. Deny, expiry and revocation all end the waiting call with a stated refusal.

 `POST /m/approve/{id}` with the nonce, plus `POST /m/deny/{id}`. The capability
is off unless the owner turned it on when pairing.

**Phase 3a - the dashboard says who is connected from a phone.** One line in the mobile card: the session
label, when it was paired, and when it was last used, with a Revoke button next to it. The owner asked for
this so a phone that is not in his hand can be cut off in one press, and it is also the only way he can
tell a real session from one he does not remember creating.

**Phase 4 - a native Android app**, only if the web surface proves it needs to exist: install to the home
screen, a notification when something is waiting (which needs a push path - a real decision, not a
detail), and a stored session instead of a cookie.

## 5. What each phase touches

- `src/Bridge.Mcp/Public/MobilePage.cs` - the page, its routes and its JSON.
- `src/Bridge.Core/Security/MobileTokenStore.cs` - becomes a session store: id, label, capability set,
  expiry, revoked.
- `src/Bridge.Mcp/Security/TunnelOriginAllowList.cs` - one entry per route, and `MobilePageTests` pins
  them.
- `src/Bridge.Mcp/Admin/AdminEndpoints.cs` - list and revoke mobile sessions; the dashboard card that
  shows them.
- `src/Bridge.Mcp/Admin/AdminEndpoints.cs` and `ConfirmationGate` - the nonce per pending request.
- `docs/SECURITY-ENDPOINTS.md` - the public surface table grows, with the protection column filled in.
- Tests: the page 404s while disabled; the allow-list list is pinned; a session without the approve
  capability is refused by the approve route; a wrong nonce is refused and counted; an expired or revoked
  session is refused; a phone note cannot become a tool call.

## 5a. Why not WebRTC first, and what makes an approval acceptable over the tunnel

Raised by the feature analysis, and it is a fair objection: the tunnel provider terminates TLS for the
public side (`SECURITY-ENDPOINTS.md`, "ngrok terminates TLS for the public side"), so it sees the request
in the clear, and the moment a phone can approve, `/m` becomes a write path into the owner's machine from
the internet.

**WebRTC data channel: possible, and not the smallest safe step.**

- There is no WebRTC in .NET. A data channel on the bridge means a native stack (SIPSorcery, or a Pion
  sidecar), which brings ICE, DTLS, SCTP and a second process to keep alive.
- Peers behind carrier NAT need TURN for the common case. That is a relay we run: the third party comes
  back, only now it is ours to operate, and the objection ("someone in the middle sees the traffic") is
  answered by "we are the someone".
- The browser half is real and works on both phones, but the signaling still travels over the tunnel, so
  the tunnel is not gone; it is reduced to signaling.
- It does solve the certificate problem that killed LAN: a data channel authenticates by DTLS fingerprint,
  not by a CA, so the phone never has to trust our self-signed certificate.

**What is cheap, real, and enough for an approval: a key the phone holds and the tunnel never sees.**

- When the phone pairs, the page generates an ECDSA P-256 key pair in the browser (WebCrypto, the private
  key non-extractable, stored by the browser) and registers the public key with the session.
- An approval is a signed statement: request id, nonce, approve or deny, timestamp. The bridge verifies
  the signature against that session's public key, and accepts it only while the request is pending.
- What the tunnel provider then sees is an opaque blob: it can drop it, which it can already do to any
  traffic, but it cannot read it, alter it, or forge one. A copied cookie alone cannot approve either,
  because the private key stays in the phone's browser.
- Cost: one route, a signature check, and about forty lines of JavaScript in the page. The page stops
  being script-free, which is a real trade and the reason this is written down rather than assumed.

That is the plan for Phase 3: signed approvals, not bearer approvals. WebRTC stays on the table as a
later option for an owner who wants the provider out of the path entirely, with the TURN question
answered first.

## 5b. Open question: TURN, if WebRTC is ever revisited

Recorded as a decision to make, not work to start: a data channel between a phone on a carrier network and
a laptop at home needs a relay for the symmetric-NAT case, and that relay would be ours to run. Until
someone answers "who operates it, what does it cost, and what does it see", WebRTC is not on the table.

## 5c. The page stops being script-free, so it gets a policy in the same commit

Signed approvals need WebCrypto, which means the page carries JavaScript for the first time. That trade is
only acceptable with the policy written down and enforced:

- `Content-Security-Policy: default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; img-src 'none'; connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'`.
- No inline script and no `eval`: the WebCrypto code is served as its own file from the bridge, which means
  a new route on the public origin, added to `TunnelOriginAllowList` and pinned by `MobilePageTests` in the
  same commit as the policy.
- A test asserts the header is on every mobile response, that it carries `script-src 'self'` and no
  `unsafe-inline` or `unsafe-eval`, and that the page's own markup contains no inline `<script>` and no
  `on*=` attribute. A policy nobody tests is a comment.

## 5d. Where it stands (2026-12-23, shipped in 1.1.0)

Published as 1.1.0: the page, pairing by a code or a QR, per-phone sessions with revoke, notes, signed
approve and deny, install-to-home-screen, and the narrowing that happens when the page arrives through the
tunnel. The browser job in `windows-e2e` proves the parts only a browser can and prints twenty `ok:` lines;
the dashboard job photographs the pairing card and decodes its QR back to the link a phone needs.

Still open, on purpose: a native Android app (phase 4), the TURN question (5b), and encrypting the page's
payload to the phone's key. Nothing else in this document is waiting on a decision.

## 5d-1. Pairing by scanning instead of typing

The dashboard's mobile card now draws the pairing code as a QR, so the owner points a phone camera at the
screen instead of typing eight characters off it. What the QR carries is:

    <public origin>/m/pair#p=<code>

Three things follow from that shape, and each one is the reason for it:

- **The code is in the fragment, not the path.** A browser never sends the fragment anywhere, so the code
  reaches neither this bridge's logs nor the tunnel provider's. `/m/pair/{code}` still exists for the link
  people open by hand, but a scan does not use it.
- **`/m/pair` is a page, not a code.** It renders, reads the fragment, clears it from the address bar with
  `history.replaceState` before doing anything else, and posts the code once to `POST /m/pair`. After the
  pairing the address bar holds `/m` and nothing else, so a stale code cannot be read off the screen or out
  of the history entry.
- **The picture is drawn here.** QRCoder is compiled into the dashboard; no image service, no network call,
  and nothing about the code leaves the machine to become an image. The QR is black on white inside the dark
  card because a camera reads it, not a person.

The code's own rules did not change: eight characters, ten minutes, single use, and the same "New code"
button. The new routes sit under `/m`, so the tunnel origin's allow-list still has exactly one mobile entry,
and everything is still behind `mobile.enabled`.

## 5e. What the tunnel provider can see on the mobile page, and the cheapest fix

The approval itself is out of the provider's reach now: it is a signature over a nonce it never sees the
key for. The **read** side is not. The provider terminates TLS for the public side, so everything the page
displays passes through it in the clear:

- the device name, bridge version, uptime, listening address and active profile;
- every session: tool name, state, id and how long ago it moved;
- every waiting request: the tool, and **the target it is pointed at** (a file path, a command line);
- the notes the owner typed on the phone, which are his own words;
- the recent connections table, including remote addresses;
- the last actions, with their targets.

None of it is a credential, and all of it is the owner's business rather than a stranger's. Ranked by what
would actually hurt: the target of a waiting request and the text of a note are the two that say what he is
doing; addresses and tool names say how he works.

Three ways to narrow it, cheapest first:

1. **Redact what the page shows when it is reached over the tunnel.** Drop remote addresses, shorten ids,
   and show the target of a waiting request as a basename. Hours of work, no new cryptography, and it
   keeps the page readable. It does not stop the provider seeing that something is waiting and which tool.
2. **Encrypt the state payload to the phone.** The phone already has an ECDSA key; add an ECDH key at
   pairing, and serve `/m/state.json` as an ECDH-ES + AES-GCM envelope the page decrypts in the browser.
   The provider then sees ciphertext and sizes. Cost: a second key pair, an envelope format, decryption in
   the page, and tests - a day, not an hour, and it makes the page depend on script for its data.
3. **Do nothing and write it down.** Defensible only if the owner decides the read side is acceptable to
   the provider, which is his call, not mine.

Recommendation: 1 now (it is a real reduction for very little), then decide on 2 with the TURN question in
front of us, since both are the same conversation about how much of this product should depend on a third
party seeing the traffic.

## 6. Not in this plan

No remote start or stop of the bridge, no tunnel switch from the phone, no shell, no new task creation, no
admin token on any phone, and no route on the tunnel origin that is not in the allow-list and pinned by a
test. If any of those turn out to be needed, that is a new decision with its own argument, not a line in
this file.
