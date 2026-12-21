# Release notes - v0.2.3-pre

Pre-release. Not a finished product. Read the sections that follow: what works, what is proven on
Windows, and what has never run at all.

This build adds two things he asked for: the installer now upgrades an existing install in place,
and the dashboard waits for the bridge host before it asks it anything.

It also fixes the second half of that defect: the call that issues a pairing code is a POST, and the
previous build's per-request token was only attached to GETs, so pairing returned 401 on a machine
where everything else looked healthy. Every admin call now goes through one path that attaches the
token, and two tests cover it: one asserts the route answers with a code and refuses without the
token, the other drives the Pairing & Access tab in the real window and fails if it reports an error.

The build before that fixed the defect that made v0.2.0-pre and v0.2.1-pre unusable on a real machine: if the
dashboard was opened before the bridge host had ever run, it never picked up the admin token, so every
request came back 401 and the window sat at BRIDGE OFFLINE with empty lists. The dashboard now reads
the token on every request and retries once on a 401, and there is a CI test that opens the dashboard
first and starts the host afterwards to prove it recovers on its own.

Installer: `InstinctDirectBridgeX-0.2.3-pre-setup.exe`, 191,771,370 bytes, SHA-256
`cce94b3066d490319ffbcfdd35c9958c7451935c5fac76be532542358c90d362`. Unsigned.

## Implemented

- MCP server over Streamable HTTP on `127.0.0.1:8787`, HTTPS with a self-generated loopback certificate
  that is pinned by thumbprint.
- 70 tools: `bridge.*` (5), `system.*` (8), `shell.*` (2), `filesystem.*` (13), `process.*` (6),
  `desktop.*` (19), `applications.*` (3), `network.*` (6), `tasks.*` (8).
- Engines: shell (bounded output, hard timeout, tree kill), filesystem (root allow-list, hash, tail,
  glob search), process (list/details/start/kill/wait), system (info, drives, adapters, env, services,
  clock), network (adapters, gateway, public IP probes, UPnP IGD discovery and port mapping, firewall,
  CGNAT and double-NAT classification), desktop (screenshots, window control, UI Automation, input,
  clipboard), applications (registry inventory, Start Menu, launch).
- Desktop session lifecycle: WTS-based session detection, lock detection via the Winlogon desktop,
  logon/logoff/lock events, session-0 refusal, and a clear refusal reason instead of a black screenshot.
- Permissions: Standard, Elevated, OwnerFullTrust, per-tool rows in SQLite, elevated tools refused under
  Standard, profile switching from the dashboard, every decision audited.
- UAC helper: separate process, ACL-restricted named pipe, HMAC-SHA256 handshake over a fresh nonce,
  fixed operation set, one-shot secret passed in a user-only file.
- OAuth 2.1 PKCE: authorization-server and protected-resource metadata, dynamic client registration,
  S256-only code flow, consent page, refresh rotation, revocation, and a single-use pairing code.
- Durable tasks: rows written before execution, leases, checkpoint before every side effect, batch with
  one child task per step, idempotency keys, and recovery that turns an interrupted mutating task into
  `Unknown` rather than replaying it. `tasks.resolve` is the only way an uncertain task runs again.
- Dashboard (WPF): status, device, network, connections, permissions, tasks, execution log, pairing code
  and profile switching, reading a token-gated local admin API.
- Audit journal, rolling file log, and an admin API that refuses requests without the dashboard token.

## Proven by execution (on Linux, against a real running host)

- 88 unit tests pass: schema and migrations, config defaults, device identity, key-chord parsing,
  authorization across all three profiles, OAuth (PKCE, replay, rotation, revocation, pairing), the
  elevated IPC protocol over a real named pipe, session policy, and the task state machine.
- Live MCP runs: 28 checks, including shell stdout/stderr separation, a 2-second timeout killing a
  sleeping process, filesystem round-trips with SHA-256, error envelopes, network diagnosis with real
  addresses, and desktop tools degrading cleanly on a host without them.
- OAuth end to end: 10 checks from discovery through registration, authorize, token, replay refusal,
  401 without a token, 200 with one, refresh rotation, and revocation.
- Reliability: five concurrent calls from separate sessions all return in about 0.2 s each; a batch
  records two child tasks; a task killed mid-flight by `kill -9` comes back as `Unknown` after restart
  with an explanation, and is not replayed.
- Performance: bridge host idles at about 96 MB resident and 0.1% CPU; 60 sequential calls at about
  100 calls/second peak near 105 MB and 58% of one vCPU.

## Verified on Windows

A GitHub Actions `windows-latest` runner now builds this code, runs the same 88 unit tests, starts the
shipping host (`InstinctBridgeX`) with its default configuration, and calls 42 of the 70 tools against
it for real. All 42 answered. The evidence file is committed at `tests/windows-verified.json` and the
run is linked from it. What that run actually did:

- a real screenshot: a 1024x768 PNG, 89 KB, with its SHA-256
- `desktop.session_state` reporting an interactive desktop in session 2, unlocked, automation allowed
- three top-level windows enumerated with handles, class names, process names and bounds
- the clipboard written and read back
- a key chord sent (`ctrl+shift+t`), and text typed
- 300 installed applications read from the registry
- `shell.run` through `cmd.exe`, exit code 0, stdout captured
- a durable task started, polled to completion, its result read back

That run also found and confirmed a real defect, which is why it mattered: the host could not serve
TLS on Windows at all, because the certificate's private key was loaded as ephemeral and SChannel
refuses to hand a server certificate a key it cannot reach. Fixed in the same commit series; the fix
is what the 42-tool run is standing on.

## Not verified - the honest list

- **The elevated paths have never run.** `shell.run_elevated`, `process.start_elevated` and
  `system.env_set_machine` need a UAC consent dialog, and a CI runner cannot click one. The transport
  underneath them is unit tested; the consent flow is not.
- **The installer has now passed its install / uninstall / upgrade test on Windows.** A
  `windows-latest` runner built the installer from this code, ran it silently, checked the five files,
  the desktop shortcut, the start-menu folder and the registry entry, started the installed host and
  dashboard, uninstalled, confirmed the install directory was gone and the data directory survived,
  then reinstalled over the same version and uninstalled again. That is not a pristine VM image, and
  the installer it tested was built on the runner, so its bytes differ from this asset - the same
  sources, a different NSIS. One real defect was found on the way: the uninstaller showed a modal
  message box, which would hang any silent uninstall, and that is fixed here.
- **The dashboard renders and works, and the pictures are in the repository.** It has been launched on
  a Windows runner next to a live bridge, found by its window title, screenshotted on all six tabs and
  driven through its Refresh button. The captures are committed under `docs/evidence/dashboard/`. Its
  layout has only ever been seen at 1030x781 on a runner; nobody has looked at it on his screen.
- **The WPF dashboard's memory and CPU are unmeasured.** Only the bridge host has numbers.
- **Unsigned.** SmartScreen will warn on the installer and on every executable.
- **Inbound reachability is untested on his network.** The bridge is loopback-only by design; reaching
  it from outside needs a tunnel or a port mapping, and his router is suspected of CGNAT. The network
  tools will classify that once they run on the machine.
- **UPnP port mapping has never reached a real router** - the code path is exercised only against a
  simulated absence.

`docs/TOOL_MATRIX.md` carries this per tool, generated from the test results rather than written by hand.
