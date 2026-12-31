# Release notes - v1.21.1

Published 2026-12-31 as tag `v1.21.1`, cut from `main`. Supersedes v1.21.0, which stays published as it was.

## What this one is for

Three agents were pointed at the bridge and all three failed to connect, and the reason was the same each time: the
document that exists to onboard an agent could not be read by an agent, and the flow inside it assumed the reader had a
shell.

- **A free tunnel answers a non-browser client with its own warning page** - HTTP 200, HTML, none of the setup text. So
  the one document whose whole job is onboarding was the least reliable route in. The paste-ready prompt now tells the
  agent to send `ngrok-skip-browser-warning: true` on the fetch and on every call after it, and what it means when HTML
  comes back instead; the dashboard's pairing hint says the same thing to the person when the prompt uses the tunnel
  address.
- **`GET /install.txt`**: the same public facts, shorter, as `text/plain` - the header line first, four capability
  questions, the decision keyed on them, the pairing call, and the one rule that matters. Same facts as the long
  document; nothing about the machine, no schema, no count, no path, no secret.
- **The document opens with a capability test, not a product name.** Can you make an HTTP request to a URL, send a
  custom header, keep a value between turns, act later without the person typing. All four yes: use the MCP route.
  HTTP without header control: say so and stop. HTTP without persistence: pair per session and say the session ends with
  the conversation. No HTTP: one sentence and point at a client on the machine. The per-client snippets are an appendix
  now, and the flow says the appendix changes none of the four answers.
- **The only proof of connection is a tool call that returned a result.** Said once before the flow, and repeated in the
  ordered steps: no 200, no successful pairing, no token counts as connected.
- **ChatGPT is plan limits, not "not usable"**: Developer mode, Settings > Apps > Advanced settings, Plugins, +, Add
  custom MCP server; full on Business/Enterprise/Edu, read-only on Pro, impossible on Plus/Free, and ask before walking
  someone through a menu that will refuse them.
- **`docs/INSTALL.md` documents the silent install**: `/S`, exit codes, `/D=` last and unquoted, no elevation, and the
  paragraph that says Inno Setup switches are ignored by this installer - which is why a scripted install with
  `/VERYSILENT` opens the welcome page instead.
- **The document's title was a leftover expression inside a raw string literal**, so it shipped as the literal text
  `# " + Bridge.Core.Runtime.BridgeIdentity.DisplayName + ...`. It is the product name now.

- **A silent install no longer leaves the machine with no bridge.** It stops a running bridge and dashboard to
  replace their files, and it now starts them again when it finishes, bridge first. An agent that updates the bridge
  over its own connection used to cut the only line it had and leave it cut until a person opened the app.
- **Coming back after a restart is a switch, off by default**: *Start with Windows* in the dashboard, or
  `InstinctBridgeX.exe --register-startup` (`--startup-status`, `--unregister-startup`). It starts the bridge at
  sign-in and nothing else; the tunnel keeps its own switch, so starting the bridge never exposes the machine.

- **A silent install no longer hangs on a file it cannot replace.** NSIS's "Error opening file for writing" dialog is
  modal, and in a silent run it has nowhere to draw: the install waits on it for ever, after it has already stopped the
  bridge. Every copy is `File /nonfatal` now, so a locked file fails quietly, the shipped-version check catches it, and
  the reason goes to `%TEMP%\InstinctDirectBridgeX-install.log`, the error file beside it, and a non-zero exit.
- **The installer keeps a log.** Every stage, silent included: version and mode, install directory, each process found
  and each taskkill exit code, "files copied", each verification, the browser-half registration, the relaunch.
- **The public address is only taken from a host ngrok publishes on.** The reader used to take the first `https://` URL
  on any announcement line, and ngrok prints `visit https://dashboard.ngrok.com/signup` in exactly that shape when it
  cannot open a session - so the signup page became the public address and the prompt copied it.
- **Reachable is earned.** The Internet Access tab has three states, not two: local only, reachable, and tunnel up but
  the address is not answering. The third says the address may not work and tells him not to hand it out, and the agent
  prompt copies the tunnel address only while the bridge's own probe says it answers.

## Also in this build

Carried from v1.21.0, which was published the same day: the phone page keeps its own status line across a redraw and
treats a 503 from the core as "starting up" rather than painting a failure over a working page; the browser host
registers under every Chromium channel and browser, reads every key back, writes a receipt, logs its own life to
`logs/native-host.log`, and the extension shows Chrome's own error in a toolbar popup instead of swallowing it;
`InstinctBridgeX.exe --browser-host-check` answers "why is the browser card grey" in one command.

## Measured

| | This build |
|---|---|
| Rust core, Linux release binary | see the run that built this installer |
| Core tests | 153 |
| Host tests | 741 |

## What is not done

Per-agent identity, scope and activity is next: a client record with a name, a kind, a scope profile and a revoke
button; tokens that resolve to a client so identity survives a reconnect; a read-only-and-ask profile for anything new;
a card that names the client on every open call instead of counting connections; and a long-lived local client that only
answers on loopback. The phone's remaining writes are still the host's, and the confirmation gate stays exactly as it is
until he decides whether to change it.
