# The OmniLink SDK's own client, driving the core's listener

`OmniLinkHarness.kt` is the harness from the transport proof, kept here so the end-to-end check can run in CI against
**the core's own listener** rather than against a copy of the crate.

- It is the proof's file, unmodified. The only thing that differs is which binary it is handed: the proof passed it the
  standalone `omnilink-server-rs`, and the windows e2e job passes it `core/target/release/bridge-core.exe`, which accepts
  the same `serve --config <path>` spelling and speaks the same stdout shape (`IDENTITY_SHA256`, `LISTENING <port>`,
  `HANDSHAKE ok ...`) so the harness needs no edit to talk to it.
- `e2e` uses the SDK's public `OmniTcpClient` exactly as any consumer would: connect, handshake, one request in each
  direction, session ids compared. `-Xfriend-paths` is only needed to compile the harness, because its `vectors` mode
  reaches the SDK's internal crypto and codec.
- The identities it uses are generated per run by its own `genfixtures` mode. They are throwaway, they are written into
  the runner's temp directory, and nothing in the product can load them.

Provenance: OmniLinkSDK `0a0607a0`, Kotlin compiler 2.4.10, kotlinx-serialization 1.11.0, kotlinx-coroutines 1.11.0,
Temurin JDK 17 - the same set the proof recorded in its README-BUILD.
