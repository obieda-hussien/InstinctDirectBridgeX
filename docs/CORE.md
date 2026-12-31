# The Rust core

The bridge is being moved, core first, from .NET to Rust. This is the state of that move, written so the next person
can tell what is ported from what is planned without reading a diff.

## What exists today

`core/` is a crate with no dependencies:

- **The door.** An HTTP/1.1 listener on loopback, with the token in `BRIDGE_CORE_TOKEN` and the port in
  `BRIDGE_CORE_PORT`. It refuses to start without a token, and every route but nothing answers 401 without it.
  Routes: `GET /core/health`, `GET /core/tools`, `POST /core/tools/call`.
- **The registry.** `core/registry/tools.json` is the source of truth for a ported tool: name, summary, input schema,
  and the list of keys it returns. The Rust core reads it at compile time and serves it; the .NET host is checked
  against it. A tool cannot exist in two shapes.
- **One tool.** `bridge.status` - what this machine is, and whether the bridge is answering. It is first because it is
  the one every other check needs.
- **The gate's decision.** `core/src/gate.rs` answers one question for a call - run it now, or refuse it once and ask
  the owner - from `core/registry/gate.json`, the file the .NET host is tested against too. Seven tests: a write asks,
  a read never does, a delete asks wherever it appears, a launcher is looked through to the verb behind it, and a line
  whose effect cannot be read asks.
- **The journal.** `core/src/journal.rs` writes one JSON line per call to `<data>/audit.jsonl`, each line carrying the
  hash of the line before it, so an edited or removed line breaks every line after it and the break names where. The
  hash is SHA-256 written in the crate (`core/src/sha256.rs`, checked against the published vectors), because a hash in
  an audit chain should be readable in the repository that relies on it. Nothing about the arguments is written: an
  audit line that quotes what an agent was doing becomes a copy of the owner's data in a second place.
- **The split, said out loud.** A tool this core does not carry answers `404 {"error":"not in this core","tool":...}`,
  and a tool registered but not implemented answers `501`. Neither is an empty success: a caller has to be able to tell
  where a call went, or the split is a rumour.

## The order of the port

1. `bridge.status` - done.
2. filesystem
3. shell
4. process
5. browser, through the native-host pipe that already exists
6. chat

Everything not yet ported is served by the .NET host. Features keep shipping on the .NET side while the port is in
flight; nothing already ported gets a second implementation.

## The shape rule

A tool's answer carries every key the registry says it returns, from either core. Each side tests itself against the
registry file, so a port that changes a key fails on the side that changed it rather than in an agent's hands.

## The numbers

Measured, not estimated. Linux, release build, on a 4-core runner:

| | Rust core | .NET host |
| --- | --- | --- |
| Binary | 345,112 bytes (337 KB) | 166,400 bytes (162 KB) |
| Idle memory (RSS) | 1,908 KB (1.9 MB) | measured in CI, Windows (tasklist, not Git Bash's /proc) |
| Time to listening | 15 ms (Linux CI: 6 ms) | 88 ms (Windows CI) |

The .NET host is a `net10.0-windows` build and does not run on Linux, so its three numbers are taken on the Windows
runner by the `core` job and by the release job, and quoted side by side in every release note from 1.20.0 on. A number
that has not been measured on the platform it ships to is not a number this document gives.

## What this crate deliberately does not have yet

- **The pending request and the approval.** The gate decides and the journal remembers, but nothing yet stores a
  waiting request or binds an approval to the exact call. That is the next slice, and it is the one that makes the core
  able to refuse a write on its own.
- **MCP.** The host speaks it; this core speaks the HTTP door. The MCP surface comes with the gate, because a tool
  call that bypasses the gate is the one thing this product must never have.
- **A JSON dependency.** The parser here reads the fields a call carries and nothing else. When a tool needs to read
  arbitrary JSON, a real crate arrives in the same commit with the reason written down.
