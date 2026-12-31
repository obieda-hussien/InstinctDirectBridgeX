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
- **The MCP surface.** `POST /mcp` answers JSON-RPC: `initialize`, `tools/list` (with `inputSchema`, the same schema the
  host serves), `tools/call`, and `ping`, in the stateless revision of the protocol. Notifications are accepted with 202
  and no body. A call goes through the same gate, the same waiting list and the same journal as the HTTP door, because
  both doors call one dispatch function - a rule added there is a rule on both. A refusal comes back with `isError: true`:
  a tool that says "waiting for the owner" and is reported as a success is a call an agent believes it made.
- **Process.** `process.list`, `process.info` and `process.kill`, reading the platform's own table (/proc on Linux,
  `tasklist` on Windows) rather than keeping a copy. Killing is the destructive one, so the gate asks first; and the pids
  that would stop the machine - 0, 1, and this core's own - are refused before the owner is asked, because a question
  about something that cannot happen is noise.
- **Shell.** `shell.run`, with a deadline, a ceiling on what it may answer with, and the exit code and both streams.
  It does not judge the command; the gate has already done that.
- **The filesystem group, mostly.** `write_text`, `read_text` (with a byte limit and a truncated flag),
  `list_directory` (optional recursion, a cap), `create_directory`, and `delete` (file, empty folder, or a whole tree
  when asked). All of them inside one root: the core writes in `<data>/files` and has no way out of it. That is a
  narrower jail than the .NET host's, on purpose, until the core takes the host's place and the roots become the owner's
  policy rather than the core's.
- **The jail.** `bridge.status` - what this machine is, and whether the bridge is answering - is the first tool of the
  port. `filesystem.write_text` was the second, and the rule it set holds for the whole group: `..`, an absolute path, a
  drive letter or a symlink pointing outside all end at the same refusal, and a path that cannot be written is refused
  *before* the owner is asked about it.
- **The gate's decision.** `core/src/gate.rs` answers one question for a call - run it now, or refuse it once and ask
  the owner - from `core/registry/gate.json`, the file the .NET host is tested against too. Seven tests: a write asks,
  a read never does, a delete asks wherever it appears, a launcher is looked through to the verb behind it, and a line
  whose effect cannot be read asks.
- **The journal.** `core/src/journal.rs` writes one JSON line per call to `<data>/audit.jsonl`, each line carrying the
  hash of the line before it, so an edited or removed line breaks every line after it and the break names where. The
  hash is SHA-256 written in the crate (`core/src/sha256.rs`, checked against the published vectors), because a hash in
  an audit chain should be readable in the repository that relies on it. Nothing about the arguments is written: an
  audit line that quotes what an agent was doing becomes a copy of the owner's data in a second place.
- **The browser, through the native-host pipe that already exists.** `core/src/pipe.rs` is a Windows named pipe written
  against `CreateNamedPipeW` and four neighbours, because this crate carries no dependencies; `core/src/browser.rs` is
  the controller and the nine browser tools. The two names are the host's own - `instinct-bridge-browser` for what the
  extension says, `instinct-bridge-browser-commands` for what the bridge asks - so the protocol is the same one, byte
  for byte, and an agent cannot tell which core answered. The ACL is `D:(A;;GA;;;OW)`: the owner of the object and
  nobody else, which is the host's `CurrentUserOnly` by another name. `browser.click`, `browser.type` and
  `browser.download` ask the owner first, because they change something out there; the rest are reads. A selector that
  matched nothing is an error, not a quiet success.
- **The split, said out loud.** A tool this core does not carry answers `404 {"error":"not in this core","tool":...}`,
  and a tool registered but not implemented answers `501`. Neither is an empty success: a caller has to be able to tell
  where a call went, or the split is a rumour.

## The order of the port

1. `bridge.status` - done.
2. filesystem - done, twelve tools.
3. shell - done.
4. process - done, three tools.
5. browser, through the native-host pipe that already exists - done, nine tools.
6. chat - next.

Twenty-five tools are served by this core today. The browser was the slow one, as expected: the pipe protocol had to be
rebuilt without a package to carry it.

Everything not yet ported is served by the .NET host. Features keep shipping on the .NET side while the port is in
flight; nothing already ported gets a second implementation.

## The loop, end to end

A write asks, the owner answers, the same call runs, the journal says so - smoke-tested against the real binary:

```
POST /core/tools/call {"tool":"filesystem.write_text","path":"notes.txt","text":"hello"}
  -> 428 {"error":"waiting for the owner","id":"ask-0001","reason":"...","expires_in":300}
GET  /core/pending
  -> {"pending":[{"id":"ask-0001","tool":"filesystem.write_text","target":"notes.txt",...}]}
POST /core/pending/answer {"id":"ask-0001","allow":true}
  -> {"answer":"approved"}
POST /core/tools/call (the same body)
  -> 200 {"ok":true,"data":{"path":"notes.txt","bytes_written":5}}
POST /core/tools/call (a different path)
  -> 428 ... a new question, because the approval was spent on the first one
```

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

- **Nothing, yet, from the phone.** The owner answers on the machine through the door's own route
  (`POST /core/pending/answer`). Letting a phone answer a confirmation is one of the owner's open decisions, and it is
  not taken here.
- **MCP.** The host speaks it; this core speaks the HTTP door. The MCP surface comes with the gate, because a tool
  call that bypasses the gate is the one thing this product must never have.
- **A JSON dependency.** The parser here reads the fields a call carries and nothing else. When a tool needs to read
  arbitrary JSON, a real crate arrives in the same commit with the reason written down.
