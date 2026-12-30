# Instinct Direct Bridge X - build plan and status

Product: a Windows bridge that lets an Instinct control the machine over MCP (Streamable HTTP, loopback, HTTPS),
with a WPF dashboard, a permission system, OAuth 2.1 PKCE, network diagnostics, and a durable task runtime.

Repo: `/workspace/bridge` (git). SDK: .NET 10.0.405 installed at `$HOME/.dotnet` (export DOTNET_ROOT/PATH).
Build: `dotnet build InstinctDirectBridgeX.slnx`. Tests: `dotnet test tests/Bridge.Tests`.
Live MCP test: `python3 tests/mcp_integration.py http://127.0.0.1:8799/mcp /tmp/bridge-mcp-work` against
`dotnet src/Bridge.TestHost/bin/Debug/net10.0/Bridge.TestHost.dll --data=/tmp/bt --port=8799`.

## Architecture

- `Bridge.Core` (net10.0): options, config loader, SQLite database + migrations, audit journal, file logging,
  device identity, TLS certificate store, admin DTOs.
- `Bridge.Engines` (net10.0): shell, filesystem, process, system engines + desktop contracts and key-chord parser.
- `Bridge.Mcp` (net10.0): `BridgeHost.Build` mounts MCP over Streamable HTTP, tool classes, tool catalog,
  tool audit middleware, local admin API.
- `Bridge.Desktop` (net10.0-windows): real desktop engine (screenshots, windows, UI Automation, input, clipboard)
  and applications engine.
- `Bridge.Server` (net10.0-windows): the shipping host, registers the Windows engines.
- `Bridge.TestHost` (net10.0): mounts the same host on Linux for integration tests.
- `Bridge.Dashboard` (WPF, net10.0-windows): dark dashboard reading the admin API only.
- `Bridge.Elevated` (net10.0-windows): UAC helper (manifest requireAdministrator).
- `Bridge.Tests`: xunit.

## Phase status

- P1 repo/schema/config/logging/WPF shell - DONE, 3 tests.
- P2 MCP over Streamable HTTP + bridge/system/shell/filesystem/process engines - DONE, 34 tools, 21/21 live MCP checks.
- P3 desktop + applications engines - DONE (compiled only), 55 tools, 24/24 live MCP checks.
- P4 permissions Standard/Elevated/OwnerFullTrust, UAC helper over ACL IPC, per-tool authorization - DONE (UAC paths need a real UAC prompt)
- P5 OAuth 2.1 PKCE authorization server + PRM + token validation + pairing fallback - DONE
- P6 network auto-diagnostics (adapters, gateway, public IP, CGNAT classification, UPnP, firewall, reachability) - DONE
- P7 durable task runtime (batch, checkpoints, leases, idempotency, recovery, UNKNOWN/RECOVERY_REQUIRED) - DONE
- P8 tests (unit, MCP integration, security, execution, network, installer), NSIS installer, SHA-256, docs, SBOM - DONE
- P9 optional outbound tunnel (dashboard toggle, exposure banner, kill switch, rate limits and lockouts,
  TLS by verification not by skipping, separate tunnel-origin port that cannot reach the admin API) -
  DONE in v0.2.4-pre. Tested on Linux for the process lifetime, the limits and the port separation; the
  Cloudflare handshake itself runs in the `tunnel` CI job and needs a real machine.

## Product pillars

The order the owner set on 30 December, strongest first. Each pillar is a release, not a branch.

1. **The bridge and its browser control** - one tool registry, four doors onto it (MCP, HTTP with OpenAI
   function-calling, CLI with a generated SKILL.md, and the phone page), and a browser the agent can actually
   drive. 1.16.0 shipped the extension, the native host, the `browser.*` tools behind the same gate and journal,
   and the installer that puts both in place. 1.17.0 shipped the other doors over the same `CallToolAsync`, the
   journal recording which door a call came through, the phone page's browser, guarded, grants and conversation
   cards, and chat with its store, tools, admin route and dashboard tab. The OpenAI door stays closed on the
   tunnel origin (`Security.PublishOpenAiDoor` false, with the allow-list and three config tests) until the
   owner says otherwise.
2. **The phone web view of the dashboard** (عبّودي's words, 30 December: "نسخة الويب اللي بشوف فيها الداشبورد
   من الموبايل"). Not a side page and not a companion app: the same product, opened from his phone, where he
   sees what the agent is doing, approves what is waiting, and sends a command. The base already exists and is
   in this repository rather than in an experiment: the LAN-served phone page, the command queue with one-claim
   semantics, approvals, three state-aware notifications, one-file uploads, `/install.md`, and the task progress
   view (`MOBILE-MISSION-CONTROL.md`, `MOBILE-NOTIFICATIONS.md`, `MOBILE-SURFACE-REVIEW.md`). What this pillar
   adds is the fold-in: the dashboard's own views on a phone-sized screen, the same authentication as the
   desktop, and a tunnel path that is the product's default rather than an optional extra.
   - Sequence: after the installer and 1.16.0, because it ships through the same installer and the same gate.
   - Needs from him: open the page once on the current build and confirm it fills in; press "Turn on
     notifications" and let a task finish; send a fresh 18-hex client code so the MCP pairing is proven with one
     tool call. None of it is build work, and all of it needs his laptop on.
3. **Wider permissions on demand** - a profile that grows by asking, not by editing a file.
4. **Security** - the review pass over everything above.
5. **Design, name, icon** - the surface that makes it feel like one product. Started in 1.18.0 with the
   launcher: the dashboard, opened while the bridge is not running, starts the host that shipped beside it
   instead of only saying it cannot reach it (`LAUNCHER.md`).

## Standing constraints from the user

- Real tests only; never present cross-compilation as proof something runs on Windows.
- Windows-only behaviour that cannot execute here gets a test marked SKIPPED-NEEDS-WINDOWS.
- Keep WPF building with EnableWindowsTargeting in the csproj.
- No feature dropped silently: if something cannot be built, say so explicitly.
- Installer + full source + SHA-256 + installation guide at the end.
- Workspace has a 1 GB budget: keep bin/obj cleaned, build artifacts in /tmp, only deliverables in the repo.
