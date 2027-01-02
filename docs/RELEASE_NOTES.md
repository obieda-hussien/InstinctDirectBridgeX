# Release notes - v1.21.33

Published 2027-01-02 as tag `v1.21.33`, cut from `main`. Supersedes v1.21.32, which stays published as it was.

## What this one is for

The transport was proven against the SDK's vectors, and the vectors were proven on Windows. What had never happened is
the core's own listener talking to the SDK's own client on Windows. This version is that conversation.

- **A job that has one conversation.** `omnilink-e2e` on the Windows runner: it builds the core, compiles the SDK's
  transport from OmniLinkSDK at `0a0607a0`, compiles the proof's harness, generates throwaway fixtures, then runs the
  SDK's unmodified `OmniTcpClient` against `core/target/release/bridge-core.exe` listening on loopback. It requires the
  handshake, a request in each direction, and the two ends agreeing on the session id.
- **The listener learned the proof's shape.** `bridge-core omnilink-serve --config <path>` loads the identity and the
  trusted peers from the proof's own config file and speaks the same stdout the harness waits for. `serve` is accepted
  as a spelling too, because that is what the harness was written against and a harness edited to run is a slightly
  smaller proof. The application exchange above the session - answer one request, ask one - is the proof's shape,
  ported as it was, so the harness's expectations are not being rewritten for the core.
- **Still off everywhere else.** Nothing in the product passes those arguments; the runtime listener still needs
  `BRIDGE_OMNILINK_ENABLED` and a key file, and the port is still loopback.

## Measured

- The job's own log, in the report that carries this version: the handshake line with both session ids, the two frames
  in each direction, and the harness's `E2E CHECKS complete, failures=0`.
