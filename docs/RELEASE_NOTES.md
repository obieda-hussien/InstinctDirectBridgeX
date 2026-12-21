# Release notes - v0.1.0-pre

Pre-release. Not a finished product. Read the three sections: what works, what is only proven on Linux,
and what has never run on Windows.

Installer: `InstinctDirectBridgeX-0.1.0-pre-setup.exe`, 180,862,988 bytes, SHA-256
`be3da48b16f50097bd0d9e70643eb2a6ccabaf0faaad2860d34a66db0658d4e6`. Unsigned.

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

## Not verified - the honest list

- **Nothing in this build has run on Windows.** Every `.exe` here is cross-compiled on Linux. The
  desktop engine, applications engine, session monitor, UAC helper, service enumeration and Windows
  firewall check have never executed. They are compile-and-review only.
- **The dashboard has never been rendered.** XAML compiles; no one has seen the window.
- **The WPF dashboard's memory and CPU are unmeasured.** Only the bridge host has numbers.
- **Unsigned.** SmartScreen will warn on the installer and on every executable.
- **Inbound reachability is untested on his network.** The bridge is loopback-only by design; reaching
  it from outside needs a tunnel or a port mapping, and his router is suspected of CGNAT. The network
  tools will classify that once they run on the machine.
- **UPnP port mapping has never reached a real router** - the code path is exercised only against a
  simulated absence.

`docs/TOOL_MATRIX.md` carries this per tool, generated from the test results rather than written by hand.
