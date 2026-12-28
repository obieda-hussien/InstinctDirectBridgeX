# One prompt: how far it actually gets

Status: designed and implemented against `c6c4dc2`, proved on a local build. Not on the live origin.
See "Evidence" for exactly which claim rests on which run.

The goal was one sentence of the user's: the bridge should stop being Instinct-only, and any ordinary
MCP agent should be able to connect to it from nothing but a prompt he pastes, the way Pachat's
`install.md` works. This document is the design, the prompt, and an honest answer about the part a
prompt cannot do.

## What the bridge now serves

`GET /install.md` on the bridge's own origin, in `src/Bridge.Mcp/Public/InstallDocument.cs`.

- It is written at request time from the bridge's own configuration, so the origin in it is correct for
  whatever domain a given user's tunnel publishes. Nothing about it is specific to one machine.
- Origin resolution, in order (`InstallDocument.cs:38`): the address the running tunnel actually
  published (`TunnelState.PublicUrl`), then the reserved hostname from config
  (`Tunnel:PublicHostname`), then the request's own `Host` header but only when the request arrived on
  the tunnel-origin port, then `http://127.0.0.1:<port>` with the document saying out loud that nothing
  outside can reach it yet. A reserved hostname is the normal case: a free ngrok account's dev domain
  is fixed, which is what makes a stable origin possible at all.
- It carries no secret and no reconnaissance. The same comment that governs `/health` says a machine
  name, a schema version and a tool count are free intelligence for anyone who finds the address, so
  `/install.md` has none of them. The pairing code is never in the document: it arrives in the prompt,
  because a code in a URL lands in the tunnel provider's request log.
- It is served on the tunnel origin only after being added to the path allowlist
  (`src/Bridge.Mcp/BridgeHost.cs:165`). That allowlist is the deliberate boundary between what the
  internet may reach and what stays loopback-only, and serving a document from the same origin as the
  token endpoint is a surface decision, not a detail: anyone who can reach the tunnel can now read the
  setup instructions. What they learn is how to ask for a code, not how to get one.
- The document states the flow (pair, configure, verify), the exact syntax for Claude Code, Codex CLI,
  Gemini CLI, Cline and VS Code Copilot, the honest answer for Cursor and Windsurf (their docs now
  redirect to successor products), the honest answer for ChatGPT (not possible outside a Business or
  Enterprise workspace), and a failure table with the real error strings this bridge returns.

## The paste-ready prompt

This is the whole thing a person pastes. The dashboard is where the origin and the code come from, so
the prompt is composed there: a "copy agent prompt" button that fills the two blanks. Until that button
exists, the text below is what to paste, with the two values typed in.

```
Connect to my machine through Instinct Direct Bridge X.

Fetch https://<your-tunnel-host>/install.md and follow it exactly. It states the origin, how to pair,
the config for the client you are running, and what to do if something fails.

My one-time pairing code: <CODE>

Rules: pair first, then configure yourself, then prove it by calling one tool and showing me the
result. Do not print the code or any token in your output. If the document says your client cannot do
this, tell me that instead of inventing a workaround.

The queue: I type instructions on my phone and they wait here. If you have no always-on connection
or push to this bridge, call commands.list every 5 minutes and answer what is waiting with
commands.claim and then commands.complete. If you do have one, no polling is needed.
```

The code is 18 lowercase hex characters (9 random bytes, `OAuthService.CreatePairing`), single use,
valid for 5 minutes
(`Bridge.Core/Security/OAuthService.cs:225`), so the button has to mint a fresh one at click time
rather than hand out a stale one.

## The cold start, honestly

A prompt cannot reach a machine that is not running the bridge. That is not a gap in this design, it is
the security model: if a public URL were enough to pair, any agent that found the URL could take the
machine. So the honest answer is that three things must happen before any prompt works, and a prompt
can do none of them:

| Step | Why a prompt cannot do it | Who does it |
|---|---|---|
| Install the bridge once | it is a Windows desktop app with an installer; there is no bridge yet to read a prompt from | the machine's owner, once |
| Start it and turn the tunnel on | the tunnel is off by default and the dashboard is the only place to turn it on (`TunnelOptions.Enabled` defaults to false) | the owner, each time the machine reboots, unless auto-start is added |
| Hand over a pairing code | the code exists only in the dashboard, by design: a person on the machine has to be in the loop | the owner, per client |

After those three, everything else is the prompt. That is a real product, it is just not "zero setup".
Pachat's `install.md` has the same shape: a URL you can fetch once something is already serving it.

### What would close the gap, and what each one costs

- **Unattended install** (`msiexec /qn` or a winget package). Removes clicks, not the requirement for
  someone with admin rights on that machine to run it. Costs: a signed installer, a winget submission,
  and an unattended config path so the ngrok authtoken and the reserved hostname are already in place.
  Also raises the stakes of the security model: a machine that can be exposed without anyone clicking
  anything is a machine that can be exposed by accident.
- **Headless mode** (`--headless --port N --tunnel`). Removes the GUI requirement so the bridge can run
  on a server or in CI, and it is the cheapest of the three: the host is already a console app with the
  dashboard as a separate project, so this is a mode flag plus a way to print or write the pairing code.
  Costs: the code has to go somewhere a person can read it, and "somewhere" is either stdout or a file,
  both of which are logs; it must stay short-lived and single-use, and the dashboard's revoke surface
  has to exist as a CLI command too, or a headless bridge cannot be un-paired.
- **A machine-readable pairing endpoint.** `POST /pair` already is one. What is missing is discovering
  the origin, and that cannot be solved by an endpoint on the origin. This does not close the gap; it
  only removes ambiguity once you have the URL.
- **A hosted relay that agents could discover.** Rejected: it makes a third party a dependency, and the
  user's constraint is free tier only, no relay, no hosted service.

Verdict: install once by a human, prompt for everything after. If the product wants to be closer to
"nothing at all", headless mode is the cheapest real step and unattended install is the one that
actually removes the human. Neither is in this patch.

## Evidence

Local, this build (`c6c4dc2` + this patch), .NET 10.0.405, `Bridge.TestHost` on Linux:

- Before the patch: `GET /install.md` returned 404 on both listeners, and the tunnel-origin port
  returned 404 for anything outside the allowlist. Reproduced on the unpatched tree first, so the
  before state is not an assumption.
- After the patch, `tests/install_md_e2e.py`: 14/14 passed. It asserts 200 and `text/markdown` on the
  tunnel origin, `Cache-Control: no-store`, the origin stated and used in the endpoint lines, no
  dashboard token and no bearer value in the document, the admin API still 404 on the origin, then
  follows the document itself: mint a code, `POST /pair` on the origin, `initialize`, `tools/list`
  (70 tools), and a 401 without a token.
- Everything above ran on Linux, against `Bridge.TestHost`. Nothing in this patch has run on Windows:
  the document endpoint is plain ASP.NET routing and static text, so the Windows path is the same code
  path, but "the e2e passed" here means the Linux host and must not be read as Windows coverage.
- Both origin branches were exercised: with `--public-hostname=bridge.example.test` the document states
  `https://bridge.example.test`; with no hostname, a request to the origin port with
  `Host: random-name.ngrok-free.app` states that host, and a loopback request states
  `http://127.0.0.1:8799`.

Live, tonight, against the owner's own tunnel (`https://<your-static-domain>.ngrok-free.dev`; the real
address is replaced with a placeholder here) (the installed build, before this
patch exists in any release): `GET /install.md` returns **404**, which is the expected result and also
the reason nothing here is claimed as live. `GET /health` returns `{"status":"ok"}` and `POST /pair`
with a wrong code returns `400 {"error":"invalid_pairing_code"}`, both at 01:26 EET, so the tunnel and
the pairing path are real. One live behaviour worth knowing: ngrok answers a browser-like user agent
with a 200 `text/html` interstitial, so an agent using a browser-shaped HTTP client gets an HTML page
instead of JSON unless it sends `ngrok-skip-browser-warning: 1`. That is in the document's failure
table because it was observed, not because it was remembered.

## Files in this change

- `src/Bridge.Mcp/Public/InstallDocument.cs` (new): the document and its origin resolution.
- `src/Bridge.Mcp/BridgeHost.cs`: allowlist entry (`:165`), the mount (`:212`), and the comment that
  says what the public origin serves.
- `src/Bridge.TestHost/Program.cs`: optional `--public-hostname=` so the harness can exercise both
  origin branches without changing what other tests see.
- `tests/install_md_e2e.py` (new): the end-to-end check described above.
- `docs/AGENT-COMPATIBILITY.md` (new): the per-client matrix with the documentation URL behind each row.
- `docs/ONE-PROMPT-INSTALL.md` (this file).

## Deliberately not done

- No release, no tag, no publish. Nothing was pushed; this is a patch against `c6c4dc2`.
- No dashboard button for the prompt text. It belongs in `src/Bridge.Dashboard`, which another agent
  owns this cycle, and it needs the code lifetime to match the click, which is a decision for whoever
  owns that surface.
- No headless mode and no unattended install. Both are argued above with their costs; neither is
  something to add without the owner of the security block agreeing on where a pairing code may be
  written down.
- No second tunnel, no relay, no hosted service, no new dependency.
- Not verified on Windows, and not verified through a real tunnel: the patch has only run on the Linux
  test host.
