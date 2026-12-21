# Instinct Direct Bridge X

A Windows bridge that lets an Instinct drive the machine over MCP: shell, filesystem, processes, the
desktop, installed applications, the network, and durable multi-step tasks. Loopback only, HTTPS,
OAuth 2.1 with PKCE, per-tool permissions, and an audit journal for everything.

**Status: pre-release, v0.1.0-pre.** The server side is exercised for real on Linux, and 42 of the 70
tools have now been called for real against the shipping host on a Windows machine by the CI job in
`.github/workflows/ci.yml`; the evidence is committed in `tests/windows-verified.json`. The elevated
paths, the installer and the dashboard window have still never run. See `docs/INSTALL.md` and
`docs/TOOL_MATRIX.md` for exactly what that means per tool.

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

## Security model in one paragraph

The bridge binds `127.0.0.1` only, generates its own loopback certificate, and stores its private key
`0600`. Every `/mcp` call needs a bearer token: issued by the OAuth 2.1 authorization-code flow with
S256 PKCE, or by a single-use pairing code. Tokens are opaque, stored as SHA-256 hashes, rotated on
refresh and revocable. Every tool call is authorized against the active profile (Standard, Elevated,
OwnerFullTrust), and both refusals and executions land in the audit journal. Elevation goes through a
separate helper started with a UAC prompt, reachable only over a pipe locked to the current user,
Administrators and SYSTEM, and only after it verifies an HMAC over a fresh nonce.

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
- `docs/RELEASE_NOTES.md` - what this pre-release is and is not
