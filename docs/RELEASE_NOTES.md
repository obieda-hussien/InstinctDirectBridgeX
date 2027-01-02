# Release notes - v1.21.38

Published 2027-01-02 as tag `v1.21.38`, cut from `main`. Supersedes v1.21.37, which stays published as it was.

## What this one is for

The end-to-end check has its own workflow, and it is the gate for the versions that touch the transport.

- **`omnilink e2e` is its own workflow**, on changes to `core/src/omnilink/**`, `tests/omnilink-harness/**`, the core's
  manifest and lock, on manual dispatch, and nightly at 03:00. It is not on every push: three to four minutes on top of
  the windows job's thirteen buys nothing on a commit that does not touch the transport, and a gate nobody waits for is
  a gate people learn to ignore.
- **The rule it carries**: no release that touches the transport ships without it green on its own commit. `release.py
  verify` now checks the commit's file list and refuses a transport-touching commit without a green `omnilink e2e` on
  that exact sha; versions that do not touch the transport are not gated by it. Each release's notes say which they are.
- **The harness now runs**: the run classpath needed `kotlin-stdlib`, which lives in the compiler's own directory and
  was not among the jars; without it the harness started and died with
  `NoClassDefFoundError kotlin/jvm/internal/markers/KMappedMarker`.

## Proven end-to-end?

This version does not touch the transport, so `omnilink e2e` is not a gate on it: ci and windows e2e are.
