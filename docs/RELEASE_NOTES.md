# Release notes - v1.21.39

Published 2027-01-02 as tag `v1.21.39`, cut from `main`. Supersedes v1.21.38, which stays published as it was.

## What this one is for

More than one thing at a time over one session - the first of the three layers above the secure session, in the order
asked for: multiplexing, then reliability, then file transfer.

- **One reader, many callers.** `core/src/omnilink/multiplex.rs`: responses are matched to the request waiting for them
  by correlation id, incoming requests go to the application through a bounded queue, events and stream chunks go to a
  listener, and `_transport.ping` is answered by the transport itself.
- **The session splits into a reader half and a writer half.** `SecureSession::into_halves` clones the socket and gives
  each direction its own key, nonce prefix and sequence, so a write never waits behind a read. That is what makes
  concurrent requests possible at all.
- **Two rules from the SDK, kept deliberately**: a response nobody is waiting for is an event rather than an error, and
  an incoming request that finds the queue full closes the connection rather than blocking the reader - a reader stuck
  on a slow consumer also stops delivering responses and pings, which turns one slow handler into a dead session.
- **No trust decisions.** The trust surface is untouched: the multiplexer carries what the session has already
  authorised in both directions and asks it for nothing else.
- **A second harness proves it with the SDK's own client.** `tests/omnilink-harness/MultiplexHarness.kt` opens an
  `OmniMultiplexedConnection`, puts four requests in flight on one session, answers the core's own request while those
  are still waiting, and pings the transport. The proof's original harness is untouched.

## Proven end-to-end?

This version touches the transport, so `omnilink e2e` is a gate on it and both harnesses run there.
