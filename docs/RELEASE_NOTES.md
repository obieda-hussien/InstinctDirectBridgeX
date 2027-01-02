# Release notes - v1.21.41

Published 2027-01-02 as tag `v1.21.41`, cut from `main`. Supersedes v1.21.40, which stays published as it was.

## What this one is for

The second of the three layers above the secure session, in the order asked for: multiplexing, then reliability, then
file transfer.

- **Retry with backoff and jitter.** `core/src/omnilink/reliable.rs` carries the same policy the SDK's client does:
  500 ms doubling to 30 s, 20 % jitter, clamped. Each attempt gets its own correlation id, because the id names the
  attempt and not the intention.
- **A circuit breaker.** Five consecutive failures open it for thirty seconds; a success closes it. Its job is not to
  protect the peer, it is to stop this side turning a dead link into a busy loop.
- **A heartbeat.** A ping every interval, and a session closed when a pong does not come back in time. A half-open
  socket never reports an error by itself - the machine slept, the network went away, writes buffer and reads block - so
  the ping is the only thing that notices.
- **A refusal is not retried.** An answer that came back saying no is a sentence the caller sees. Only a transport
  failure is retried; asking again would make the same no arrive later.
- **Off unless asked for.** The heartbeat is a config field (`heartbeat: {intervalMs, timeoutMs}`) and the proof's
  fixtures do not have it, so the listener behaves exactly as it did for the proof: no pings a client is not expecting.
- **No trust decisions.** Nothing in this layer reads or writes the trust surface. It decides how long to wait and when
  to stop, nothing about who may connect.

## Proven end-to-end?

This version touches the transport, so `omnilink e2e` is a gate on it, and it now runs a third harness: the SDK's own
`OmniReliableClient` connects, is answered, sees the core's heartbeat answered on an idle session, has its session
killed from the client side, backs off, reconnects on a new session, and gets an answer there. Five new unit tests cover
the delay curve, its clamps, the jitter bounds and the breaker's transitions.
# Release notes - v1.21.40

Published 2027-01-02 as tag `v1.21.40`, cut from `main`. Same code as v1.21.39, cut again for one reason: the tag has
to name the commit that was built and proven, and v1.21.39's did not.

## What this one is for

- **A tag that names the build.** v1.21.39's tag was created at main's head because the annotated tag object was
  refused a short sha and the release step let GitHub create the tag from the branch. Nothing in the repository tied
  that asset to a green run, which is the one thing the release path exists to prevent. This version is cut from a
  commit whose three runs are green and whose tag names it, and the release is created as a draft until the tag is
  proven to point there.
- **The gate that would have caught it.** `release.py verify` now refuses when main is not the commit whose runs are
  green, instead of resolving and carrying on. The single drift it accepts is CI's own bookkeeping commit, which the
  windows run writes after it goes green and which no gate can ever run on.
- **The multiplexer, unchanged from v1.21.39**: one reader on the session, responses matched to their caller by
  correlation id, requests to the application through a bounded queue, events to a listener, `_transport.ping`
  answered by the transport. No trust model, and no trust decisions.

## Proven end-to-end?

This version touches the transport, so `omnilink e2e` is a gate on it: the proof's own harness, and the second harness
that puts four requests in flight on one session while answering the core's own request and pinging the transport.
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
