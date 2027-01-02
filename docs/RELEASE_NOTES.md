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
