# Instinct Direct Bridge X

A Windows bridge that lets an Instinct drive the machine over MCP: shell, filesystem, processes, the
desktop, installed applications, the network, and durable multi-step tasks. Loopback only, HTTPS,
OAuth 2.1 with PKCE, per-tool permissions, and an audit journal for everything.

**Status: 1.0.0 published; 1.1.0 prepared on the branch and not published.** Everything below has been run, not just compiled, with the gaps
named at the end.

- The shipping host and the dashboard have run on a Windows machine, in CI, on every push. 42 of the
  70 tools were called against the real host there; the evidence is committed in
  `tests/windows-verified.json` and `docs/evidence/dashboard/`.
- The installer has been run on Windows: silent install, files, shortcuts, registry, start, uninstall,
  reinstall, and an upgrade over the previous version.
- The three elevated tools (`shell.run_elevated`, `process.start_elevated`, `system.env_set_machine`)
  have **never** been through a UAC consent dialog, because a CI runner cannot click one.
  `docs/UAC-TEST-PROCEDURE.md` is the manual procedure that closes that gap.
- It has run on the user's own laptop, three builds in a row, and he captured what he saw:

  | Build | What happened on his machine |
  | --- | --- |
  | v0.2.0-pre | Dashboard rendered and the host ran, but every admin call returned 401: the window sat at BRIDGE OFFLINE with empty lists. He captured the host console showing the 401s. |
  | v0.2.2-pre | Dashboard came up BRIDGE ONLINE and read live data off his machine - endpoint, HTTPS, OAuth 2.1 PKCE, Standard profile, 70 tools, device and user identity - and the Permissions tab listed all 70 tools. Pairing still returned 401 and the network panel was empty. He captured both. |
  | v0.2.3-pre | Not installed by him. It is the build that fixes the pairing 401 and fills the network panel. |
  | v0.2.4-pre | Installed and running for hours: 70 tools, schema 5, elevated, paired clients working, the tunnel up. |
  | v0.7.0-pre | Upgraded in place over 0.2.4 with the data directory and the paired client preserved, the tunnel reconnected by itself on first start, `bridge.status` reporting 0.7.0 with 71 tools, and `/install.md` served on the public origin. A remote client then refreshed its own token from the internet and kept working. |

  That is a real test log from the machine that matters, and it found two defects CI had missed.

`docs/TOOL_MATRIX.md` says, per tool, which of those is true.

## What it is made of

| Project | Target | Role |
| --- | --- | --- |
| `Bridge.Core` | net10.0 | Config, SQLite schema and migrations, audit journal, task store, OAuth, TLS certificate, IPC protocol |
| `Bridge.Engines` | net10.0 | Shell, filesystem, process, system, network engines; desktop contracts and session policy |
| `Bridge.Mcp` | net10.0 | The MCP host over Streamable HTTP, 70 tools, authorization gate, admin API, OAuth endpoints |
| `Bridge.Desktop` | net10.0-windows | Screenshots, window control, UI Automation, input, clipboard, applications, session monitor, UAC client |
| `Bridge.Server` | net10.0-windows | The shipping host: mounts `Bridge.Mcp` with the Windows engines |
| `Bridge.TestHost` | net10.0 | The same host without Windows engines, so the MCP surface can be tested on Linux |
| `Bridge.Dashboard` | WPF, net10.0-windows | Status, device, connections, permissions, tasks, execution log, pairing and profile switching |
| `Bridge.Elevated` | net10.0-windows | The UAC helper: ACL-restricted named pipe, HMAC handshake, fixed operation set |

## Installing and upgrading

The installer is per-user: it needs no administrator rights and installs to
`%LOCALAPPDATA%\InstinctDirectBridgeX`. The elevated helper raises its own UAC prompt only when an
elevated tool is actually used.

### Windows will warn you, and that is expected

**The installer is not code-signed.** Signing it needs a certificate this project does not have yet, so
Windows shows one of these:

- **"Windows protected your PC"** (blue box, *More info* -> *Run anyway*), or
- **"The publisher could not be verified. Are you sure you want to run this software?"** (yellow box,
  *Run*).

That is SmartScreen saying it has no reputation for an unsigned binary from an unknown publisher. It is
not saying it found anything. There are three honest ways forward, and the third is the one to use if the
first two make you uneasy:

1. **Run it anyway**, after checking the download.
2. **Unblock the file first**, which is what the warning is really asking about when the file came from a
   browser:
   ```powershell
   Unblock-File .\InstinctDirectBridgeX-<version>-setup.exe
   ```
   then run it. Right-click -> Properties -> *Unblock* does the same thing.
3. **Check the file against the published hash before running it.** Every release publishes
   `SHA256SUMS.txt` next to the installer:
   ```powershell
   Get-FileHash .\InstinctDirectBridgeX-<version>-setup.exe -Algorithm SHA256
   ```
   Compare that against the hash in the release notes and in `docs/SHA256SUMS.txt` in the repository. If
   they match, the file is the one this repository built. If they do not, do not run it.

The same hash is recorded in the release notes for every version, so you can check a build you downloaded
weeks ago against the repository without trusting the download at all.

**What the warning does not mean:** it is not a malware report, and it does not distinguish this project
from any other unsigned program. Treat it as "nobody has vouched for this binary to Windows yet", which is
accurate, and use the hash when you want a real answer.

**Why not sign it:** the options that fit a project like this (Azure Trusted Signing, an OV or EV
certificate) cost money per month and, for an individual, need a verified identity and a jurisdiction the
provider accepts. Until that is settled, the hash is the verification path, and this README says so rather
than pretending the warning is not there.

**It upgrades in place.** If an earlier version is already installed, the installer reads its location
from `HKCU\Software\InstinctDirectBridgeX\InstallDir` and installs over that same directory. It does
not create a second copy, and it does not ask you to uninstall first.

Before it replaces any file it stops what is running - `InstinctBridgeX.exe`, `InstinctBridgeXDashboard.exe`
and `Bridge.Elevated.exe` are killed with `taskkill` - and then **checks that they actually stopped**. If one
of them survives the kill, the install stops before touching anything and names the process, because copying
over a running executable is how an install ends up half-updated. The uninstall entry and the install
location are rewritten in place, so you end up with one entry, not two.

After the copy it reads back the file version of all three binaries and refuses to finish if any of them is
not the version this installer ships. In a normal install that is a dialog naming the file; in a silent
install (`/S`) it writes `%TEMP%\InstinctDirectBridgeX-install-error.txt` and exits non-zero, because a
dialog would hang an unattended run. A silent installer that half-updates is worse than one that refuses.

### OmniLink, and what the listener is allowed to do

OmniLink lets a paired phone talk to this machine. It is **off by default and bound to loopback**: the
bridge starts a small sidecar that owns the transport, and that sidecar listens on `127.0.0.1` until you
deliberately open it.

The sidecar needs a Java runtime, and **the installer ships one**: `omni\omni-runtime` is a 27 MB image
built from the same JDK as the jar, so there is nothing for you to install and no Java update on your
machine can change what the bridge runs on. The bridge looks there first, then at `BRIDGE_OMNI_JAVA`, then
at `JAVA_HOME`.

**To let a phone reach this machine**, set the bind address to the private address of the adapter on your
network and restart the bridge:

```powershell
[Environment]::SetEnvironmentVariable("BRIDGE_OMNI_BIND", "192.168.1.20", "User")
```

Then in OmniDev on the phone, pair with `desktop_link`: the host is that address, port 49371, and the
fingerprint is the one shown on the Pairing & Access tab. Nothing answers before that pairing, and the
fingerprint is the thing to check if a pairing fails.

`BRIDGE_OMNI_BIND` is the only switch that opens it, and it is deliberately narrow:

- the address must be loopback or a private address on this machine (`10.0.0.0/8`, `172.16.0.0/12`,
  `192.168.0.0/16`, `169.254.0.0/16`, IPv6 link-local or unique-local);
- wildcards (`0.0.0.0`, `::`) are refused outright, and so is any public address - the bridge stops and
  says why rather than listening somewhere you did not choose;
- reachability is never authority: a device still has to pair with the pairing code and pin the
  fingerprint, and nothing is answered before that.

If OmniLink cannot start - no Java, no jar, a refused bind, a sidecar that dies - the bridge keeps running
and the dashboard says `unavailable` with the reason. OmniLink is never a reason for the bridge to fail.

**What the log records, and what it does not.** Every admission attempt is recorded with the peer id, the
fingerprint presented, the outcome and the time. The source IP address is not in that record: the
transport's admission callback carries the peer's identity but not its socket, so a source address would
need either a change in OmniLinkSDK's admission contract or a read of the OS socket table at accept time.
The socket-table read is the cheap version if it is ever needed (a `GetExtendedTcpTable` call matched on
the listening port, once per accepted connection, no SDK change), but it is a second source of truth that
can disagree with the peer identity, so the fingerprint is the field to trust when something goes wrong.

### If the dashboard is an older version than the bridge

You upgraded, the bridge reports the new version, and the dashboard still shows the old one. That is a
half-updated install: one of the executables was still running when the files were copied, so the new one
never replaced it.

**Fix: close the dashboard, close the bridge, and run the same installer again.** Do not uninstall first.
The install directory is rewritten in place and your pairing, tasks and audit log live outside it in
`%LOCALAPPDATA%\InstinctBridgeX`, which no install, upgrade or uninstall touches.

Check the three binaries rather than the registry:

```powershell
Get-Item "$env:LOCALAPPDATA\InstinctDirectBridgeX\*.exe" |
  ForEach-Object { "{0} {1}" -f $_.Name, $_.VersionInfo.FileVersion }
```

All three should report the same version. **The uninstall entry is not evidence**: its `DisplayVersion` is
written on every install, so after a half-update it reads the new version while the dashboard on disk is
the old one. The files are the only thing that tells the truth here.

If closing the dashboard normally does not work - it is running elevated, so a normal close or `taskkill` is
refused - run this from an elevated prompt and then the installer:

```powershell
taskkill /f /im InstinctBridgeXDashboard.exe
```

**Builds before this check shipped** (anything up to and including 0.7.0) cannot detect the problem
themselves: they kill the processes without checking the result and copy without verifying the versions. On
those builds the manual close-and-re-run above is the whole fix, and it is safe - it is exactly what the
installer now does for you.

The data directory, `%LOCALAPPDATA%\InstinctBridgeX`, is **never touched** by install, upgrade or
uninstall. That is where the config, the admin token, the pairing and OAuth state, the task history,
the audit journal and the certificate live. Uninstalling leaves it behind on purpose, and the
uninstaller tells you so; deleting it is a manual step.

## Startup order

The dashboard does not assume the bridge is up.

1. On open it probes `GET /health` on the loopback port.
2. If nothing answers, it starts `InstinctBridgeX.exe` from its own folder.
3. It waits up to 45 seconds for the host to answer.
4. Only then does it start polling the admin API.

If the host still has not answered, the window says which of the two things happened - started but not
answering, or not found next to the dashboard - instead of showing an empty dashboard that looks
broken. You can open the dashboard first, start the host later, and it recovers on its own without a
restart.

## Pairing a client

Pairing issues a bearer token without a browser flow. The dashboard's **Pairing & Access** tab calls
`POST /admin/pairing` and shows a one-time code with its expiry. Paste that code into the client once;
it is single use and short-lived, and it issues the same bearer token the OAuth browser flow would.

## Asking before a change, and the administrator switch

Both live on the dashboard's **Permissions** tab, and both are stored settings, so a restart does not
quietly turn either back on or off.

**Ask me before a delete, a file write or a settings change** is on by default. When a client asks for one,
the call is refused with an id and the request appears on that tab with its tool, its target, who asked
and when it expires. Press **Approve** and the client's retry of that same call runs; press **Decline** and
it does not. The approval covers that exact call - tool, target and arguments - and is spent once, so
approving one file never approves another. `SECURITY.md` lists what is covered, including `shell.run` when
the command line is a deletion and `tasks.start` when the task would run a covered tool. Driving the
desktop - click, type, launch - is not interrupted.

**Allow tools that need administrator rights** decides whether the bridge may ask Windows for elevation at
all. The tab shows the state, how many tools the switch governs and when one of them last ran, because a
switch with no evidence behind it is a promise rather than a control.

An agent that cannot speak MCP can still call tools over plain HTTP: `POST /tools/call` with
`{"tool": "filesystem.stat", "arguments": {"path": "C:\\Temp"}}` and the same bearer token. It is the
same path as `/mcp` - same token check, same profile, same switches, same journal - not a second door.

Every admin call - GET and POST alike - authenticates with the `X-Bridge-Admin-Token` header, read from
`dashboard.token` at the moment of the request rather than once at startup. That matters for the order
above: a dashboard opened before the host has ever run finds the token on its next poll instead of
being stuck unauthorized. A 401 triggers one retry with a freshly read token.

## Network panel

The host runs one network diagnosis about two seconds after it starts and stores the result, so the
dashboard's network section has the NAT classification, public address and gateway the first time you
open it. `network.diagnose` runs the same check on demand and returns the full report.

## Internet access (optional)

Off by default. The `Internet Access` tab in the dashboard switches an outbound tunnel on and off; the
bridge keeps listening on `127.0.0.1` and never opens an inbound port. While the tunnel is up a red
strip sits across the top of every tab saying the machine is reachable from the internet, with the
address that is reachable.

The tunnel client is ngrok. Its free plan gives the account one fixed dev domain
(`<name>.ngrok-free.dev`) that does not change when the agent restarts, and its edge passes
Server-Sent Events through, which the MCP transport needs. The agent is not bundled with the installer:
the tab has a `Get the ngrok agent` button that downloads it once from ngrok's own release, checks it
against the SHA-256 ngrok publishes for that version, and refuses anything that does not match. If the
download cannot happen, install ngrok yourself from ngrok.com/download; the bridge finds it on the PATH
or in `%LOCALAPPDATA%\ngrok`.

The authtoken is pasted into the tab once. It is stored encrypted in the bridge data directory (DPAPI,
bound to the Windows account), never shown again, never logged, never in the audit journal and never on
a command line. `Clear token` removes it, and with no token the tunnel cannot start at all.

`Disconnect` is a kill switch, not a status change: it kills the agent's process tree, waits for the
exit, and then requests the public address. If the address still answers it says so and tells you to
treat the machine as exposed, and to check for another ngrok session on the account - with a fixed
domain the hostname never disappears, so an answer means something is still serving it. The tunnel is
also stopped on host shutdown, on a crash (the agent runs in a Windows job object with
`KILL_ON_JOB_CLOSE`, so the kernel kills it), and by the uninstaller.

The tunnel points at a second loopback listener on port 8788 that serves only `/mcp`, `/pair`,
`/health` and `/oauth/token` - and on that port the token endpoint accepts the `refresh_token` grant
only, so a paired client renews itself while the authorization-code exchange and the consent page stay
loopback-only. `/admin/*` and the rest of the `/oauth/*` surface are not mounted there, so the dashboard
API and the browser flow keep their loopback-only assumption. The remote path is a pairing code issued from the dashboard. Every public endpoint is rate limited and the pairing and token routes lock a source out
after repeated failures. The hop from the agent to the bridge is verified: the agent is given
`--upstream-tls-verify` with the bridge certificate as its CA, so nothing is accepted blindly.
`docs/SECURITY-ENDPOINTS.md` lists each endpoint, what protects it, the exact limits and the TLS
arrangement.

**Maintenance note.** That allowlist is a hard-coded list of four paths in `BridgeHost.cs:156-161`.
Adding a public route anywhere else - a new endpoint, a new well-known document, a provider callback -
does nothing until the path is added there; until then the route works on the loopback port and answers
404 on the tunnel, which reads like a broken feature rather than a missing line. If a new route is
meant to be public, add it to the list in the same commit and cover it in `tests/rate_limit_e2e.py`,
which already asserts the 404 side of this for the admin and OAuth surfaces.

The provider is one interface (`ITunnelProvider`) with ngrok as the default and Tailscale Funnel behind
the same interface, selected by `Tunnel:Provider` in `bridge.config.json`. Nothing else in the product
knows which client is running.

## Requirements and tests

- .NET 10 SDK to build; Windows 11 x64 to run. Nothing else.
- `dotnet test tests/Bridge.Tests/Bridge.Tests.csproj` - 123 unit tests.
- `bash scripts/collect-evidence.sh` - drives a live host and regenerates `docs/TOOL_MATRIX.md`.
- `bash tests/reliability.sh` - concurrency, batch over the wire, hard-kill recovery.
- `python3 tests/mcp_integration.py` - the live MCP surface on Linux.
- `python3 tests/windows_smoke.py` - 42 tools against the real host on Windows, and the pairing route
  with and without the token.
- `python3 tests/dashboard_probe.py` - opens the dashboard, walks every tab, presses the pairing button
  and fails if the window reports an error.
- `python3 tests/dashboard_coldstart.py` - opens the dashboard first, starts the host afterwards, and
  fails unless the window comes up online by itself.
- `python3 tests/rate_limit_e2e.py <main-url> <origin-url> <token-file>` - the origin port refuses the
  admin API, and the pairing, registration and token routes refuse a flood with `Retry-After`.
- `python3 tests/remote_refresh_e2e.py <main-url> <origin-url> <token-file>` - a paired client renews
  itself over the tunnel origin, rotation, replay refusal, and the family dying with it.
- `python3 tests/tunnel_restart_e2e.py <host-dll> <data-dir> <port>` - three restarts with the tunnel
  enabled: it never starts itself, a stored token survives, no stray ngrok process.
- `python3 tests/kill_switch_probe.py <public-url>` - run it from outside while someone presses
  Disconnect; the verdict is a timeline, not an opinion.
- `.github/workflows/windows-e2e.yml` - the installer job: silent install, upgrade over the previous
  release, uninstall.

Two of those are gates on purpose: the pairing checks fail the build if the route does not issue a
code, and the upgrade step fails the build if an install over an existing one leaves two copies or
loses the data directory.

**What is evidence and what is not.** Everything listed above either runs and fails the build when it
fails. The one exception is the real-tunnel job in `.github/workflows/ci.yml`: obtaining a public
address needs an `NGROK_AUTHTOKEN` secret, and without one the job skips. Its name says
`(SKIPPED without NGROK_AUTHTOKEN)` and its skip branch raises an annotation, so a green tick on it is
never read as coverage. The evidence that replaces it is the first real Connect: the dashboard's
Internet Access tab before and after, and the public address answering `/health` while `/admin/status`
answers 404 through it.

## Security model in one paragraph

The bridge binds `127.0.0.1` only, generates its own loopback certificate, and stores its private key
`0600`. Every `/mcp` call needs a bearer token: issued by the OAuth 2.1 authorization-code flow with
S256 PKCE, or by a single-use pairing code. Tokens are opaque, stored as SHA-256 hashes, rotated on
refresh and revocable. Every tool call is authorized against the active profile (Standard, Elevated,
OwnerFullTrust), and both refusals and executions land in the audit journal. Two switches on the Permissions tab sit above the
profile: one allows or refuses administrator actions outright, and one makes a delete, a file write or a
persisting setting wait for the owner's click on this machine, bound to that exact call. Elevation goes
through a separate helper started with a UAC prompt, reachable only over a pipe locked to the current
user, Administrators and SYSTEM, and only after it verifies an HMAC over a fresh nonce.

Turning internet access on adds one path in and does not loosen anything above it: the tunnel client
makes an outbound connection, the tunnel origin is a separate loopback port that serves the client
surface only (the admin API answers 404 there), every public endpoint is rate limited per source, and
the client is killed when the host exits, crashes or is uninstalled. `docs/SECURITY-ENDPOINTS.md` has
the per-endpoint table.

## Build and test

```bash
# SDK: .NET 10 (dotnet-install.sh --channel LTS)
dotnet build InstinctDirectBridgeX.slnx
dotnet test tests/Bridge.Tests/Bridge.Tests.csproj

# live MCP checks against a running host
bash scripts/collect-evidence.sh          # regenerates docs/TOOL_MATRIX.md from real results
bash tests/reliability.sh                 # concurrency, batch, hard-kill recovery
bash scripts/measure-performance.sh       # memory and CPU numbers
```

Cross-compile and package:

```bash
dotnet publish src/Bridge.Server/Bridge.Server.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o /tmp/pub/server
dotnet publish src/Bridge.Dashboard/Bridge.Dashboard.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o /tmp/pub/dashboard
dotnet publish src/Bridge.Elevated/Bridge.Elevated.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o /tmp/pub/elevated
makensis installer/InstinctDirectBridgeX.nsi
```

WPF needs `EnableWindowsTargeting` on a non-Windows build box; it is already set in the project files so
nobody has to remember the flag.

## Documents

- `docs/INSTALL.md` - install and first run for a non-developer Windows 11 user
- `docs/TOOL_MATRIX.md` - every tool and what has actually been proven about it
- `docs/PERFORMANCE.md` - measured memory and CPU, and what is deliberately unmeasured
- `docs/PLAN.md` - phases, status and the standing constraints
- `docs/SBOM.json` - the dependency inventory from the real restore graph
- `docs/SECURITY-ENDPOINTS.md` - what protects each endpoint now that the tunnel can be on, the limits
  and their reasoning, and the TLS arrangement
- `docs/RELEASE_NOTES.md` - what this pre-release is and is not
