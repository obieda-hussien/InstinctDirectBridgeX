# The phone surface, route by route

Written 2026-12-23, after phase 3 of `MOBILE-MISSION-CONTROL.md` landed. It exists so the owner can read one
page and know what a phone can reach, what protects each route, and what each one cannot do - instead of
reading four files and a test suite.

Everything here is mounted only while `mobile.enabled` is true. While it is off, none of these paths exist
and `/m` answers 404 like any unknown path.

| Route | Who can call it | What protects it | What it can do | What it cannot do |
| --- | --- | --- | --- | --- |
| `GET /m/pair/{code}` | anyone with the code | an 8-character one-time code, 10 minutes, minted only from the dashboard behind the admin token; single use; wrong or expired codes leave the code usable | exchange the code for an HttpOnly, SameSite=Strict session cookie | create a session without a code, or reuse one |
| `GET /m/pair` | anyone | nothing: a page with no data in it, a sentence and a script tag | show the pairing status of a scan | pair anything by itself, or read any state |
| `GET /m/pair.js` | anyone | nothing, and nothing to protect: static script with no secret in it | read the code out of the URL fragment, clear it from the address bar, post it once | read anything else, or send the code anywhere but this origin |
| `POST /m/pair` | anyone holding a live code | an 8-character one-time code (10 minutes, single use) in a JSON body, plus the same Origin check as the other POSTs; 120 requests/minute per source | exchange a scanned code for a session cookie | be replayed: the code is deleted before the answer is written |
| `GET /m` | a paired phone | the session cookie; the token never appears in a URL | read the page | act: the page has no button that changes anything except the note form and the approval buttons |
| `GET /m/state.json` | a paired phone that registered a key | the cookie **and** the phone's key: the payload is sealed to it (ECDH-ES-256-GCM), and a session with no key gets 409 | read the page's contents, which only that phone can decrypt | be read by anything in the middle, including the tunnel provider |
| `POST /m/statekey` | a paired phone | cookie, same Origin check, and a body that must be a point on P-256 | register the key the page is encrypted to | register a key for another session, approve anything, or read anything |
| `GET /m/app.js` | anyone | nothing, and nothing to protect: it is static script with no secret in it | load the page's script | nothing |
| `POST /m/note` | a paired phone | cookie, SameSite=Strict, and an Origin check that refuses a request naming another site | append one line (500 characters, cut not refused) to a note queue | start work, change a setting, approve anything |
| `POST /m/key` | a paired phone | cookie, same Origin check | register an ECDSA P-256 public key against that session; only `kty`, `crv`, `x`, `y` are kept | approve anything, or register a key for another session |
| `POST /m/approve/{id}` | a paired phone that registered a key | the cookie **and** a signature over `id.nonce.decision` made by that session's private key; the request must still be pending; the nonce must match | answer one request that already exists, approve or deny | create a request, change a switch, approve a request that is not waiting, or replay an old signature |
| `notes.read` (MCP tool) | any client the permission profile allows | the same tool authorization as every other tool; it is a read in the catalog | return at most 20 unread notes and mark them read | write anything but the read mark |

## The invariants behind the table

- **The admin token never reaches a phone.** `/admin/*` is not mounted on the tunnel origin at all, and
  nothing on this page carries or accepts that token.
- **The session token is not the session.** A request needs the token cookie *and* the device cookie minted
  at pairing; the token alone reads nothing. Sessions live 12 hours from last use, slide forward on every
  accepted request, and rotate their token there, so a copied cookie stops working as soon as the real phone
  polls again. 'Sign out every phone' in the dashboard revokes all of them at once.
- **A cookie is not an approval.** Approving needs a signature from a key whose private half was generated
  in the browser with `extractable: false`; the bridge holds only the public half. A stolen cookie, or a
  provider that reads every byte of the connection, cannot approve anything.
- **An approval is bound to one request.** The signed message is `id.nonce.decision`; the nonce is created
  with the request and never reused, so a signature captured from one answer is worthless on another.
- **A refusal reaches the caller.** Declined and expired requests are kept for 15 minutes and reported once
  to the session that asked - "the owner declined this call" / "the owner did not answer this call in time" -
  instead of being asked again with no explanation.
- **The tunnel hop shows less.** Reached through the tunnel origin, the page and its JSON show a waiting
  request's target as a file name only, replace remote addresses with a marker, and drop journal details,
  because the provider terminates TLS for the public side and reads that hop. On loopback the owner sees
  everything.
- **One redaction function.** `MobilePage.Redact` is applied by both the HTML and the JSON; a field hidden
  in one and printed in the other is the same leak with a different content type.

## What pins each of these

- `tests/Bridge.Tests/MobilePageTests.cs`: the page 404s while off; turning it on adds exactly one allow-list
  entry; the code works once; a wrong code does not burn it; a key lands only on its own session; a signature
  from another key is refused; the CSP and the absence of inline script; the JSON is redacted like the page.
- `tests/mobile_browser_test.mjs`, run by the `mobile` job in `windows-e2e`: Chromium pairs, generates the
  key, keeps it across a reload, approves a waiting write, and the same call then runs; a denied request is
  reported to the caller.
- The fixed WebCrypto vector in `MobilePageTests` keeps the browser and the bridge from drifting apart on
  the signature envelope without a test failing.

## Known exposure, stated rather than implied

The provider still sees that a request is waiting and which tool it is, the notes the owner types, and the
tool names in the session list. Narrowing that further means encrypting the state payload to the phone's key
(`MOBILE-MISSION-CONTROL.md`, 5e, option 2), which is a decision, not a task.
