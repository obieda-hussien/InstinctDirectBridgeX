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

## Standing constraints from the user

- Real tests only; never present cross-compilation as proof something runs on Windows.
- Windows-only behaviour that cannot execute here gets a test marked SKIPPED-NEEDS-WINDOWS.
- Keep WPF building with EnableWindowsTargeting in the csproj.
- No feature dropped silently: if something cannot be built, say so explicitly.
- Installer + full source + SHA-256 + installation guide at the end.
- Workspace has a 1 GB budget: keep bin/obj cleaned, build artifacts in /tmp, only deliverables in the repo.
